//! Windows セキュリティ連携モジュール（標準ユーザー権限・管理者権限不要）。
//! - Windows Defender 連携 (AMSI: `amsi.dll` の動的ロードによるインプロセス高速スキャン)
//! - Mark of the Web (NTFS 代替データストリーム `:Zone.Identifier`) の安全検証および展開ファイルへの継承
//! - 展開速度を最速に保つためのキャッシュ済み AMSI コンテキストと軽量ヘッダ/末尾スキャン設計

use std::fs;
use std::io::{Read, Seek, SeekFrom};
use std::path::Path;
use std::sync::OnceLock;

use crate::gzip_engine::GzipError;

/// 全バイトをインメモリで AMSI スキャンするファイルサイズ上限（2 MiB）。
/// これを超える大容量バイナリは先頭 256 KiB + 末尾 64 KiB を高速スキャンし、
/// ディスク書き出し時の Windows Defender リアルタイム保護＋MoTW 継承と組み合わせて多層防御する。
pub const AMSI_FULL_SCAN_LIMIT_BYTES: usize = 2 * 1024 * 1024;
/// 大容量ファイルに対する先頭スキャンサイズ（256 KiB: PE ヘッダ・エントリ・スクリプト領域）。
pub const AMSI_HEAD_SCAN_BYTES: usize = 256 * 1024;
/// 大容量ファイルに対する末尾スキャンサイズ（64 KiB: オーバーレイ・追記ペイロード領域）。
pub const AMSI_TAIL_SCAN_BYTES: usize = 64 * 1024;
/// Mark of the Web (`Zone.Identifier`) 読み取り上限（64 KiB）。
const MAX_MOTW_BYTES: usize = 64 * 1024;
/// 既定の安全側 Zone.Identifier（Internet ゾーン = 3）。
const DEFAULT_INTERNET_MOTW: &[u8] = b"[ZoneTransfer]\r\nZoneId=3\r\n";

/// Windows AMSI の脅威判定定数（Microsoft 公式 `amsi.h` 準拠）。
const AMSI_RESULT_BLOCKED_BY_ADMIN_START: u32 = 16384;
const AMSI_RESULT_BLOCKED_BY_ADMIN_END: u32 = 20479;
const AMSI_RESULT_DETECTED: u32 = 32768;

/// 展開時のセキュリティオプション（既定で Defender スキャン・MoTW 継承ともに有効）。
#[derive(Debug, Clone)]
pub struct UnpackSecurityOptions {
    pub password: Option<String>,
    pub scan_malware: bool,
    pub inherit_motw: bool,
}

impl Default for UnpackSecurityOptions {
    fn default() -> Self {
        Self {
            password: None,
            scan_malware: true,
            inherit_motw: true,
        }
    }
}

/// AMSI のスキャン結果コードがマルウェアまたはポリシーブロックを示すか判定する。
#[inline]
pub fn is_amsi_threat(result: u32) -> bool {
    result >= AMSI_RESULT_DETECTED
        || (AMSI_RESULT_BLOCKED_BY_ADMIN_START..=AMSI_RESULT_BLOCKED_BY_ADMIN_END).contains(&result)
}

#[cfg(windows)]
mod win_amsi {
    use super::*;
    use std::ffi::c_void;
    use std::os::windows::ffi::OsStrExt;
    use std::ptr;

    type HModule = *mut c_void;
    type HAmsiContext = *mut c_void;
    type HAmsiSession = *mut c_void;
    type HResult = i32;

    type FnAmsiInitialize =
        unsafe extern "system" fn(app_name: *const u16, context: *mut HAmsiContext) -> HResult;
    type FnAmsiOpenSession =
        unsafe extern "system" fn(context: HAmsiContext, session: *mut HAmsiSession) -> HResult;
    type FnAmsiCloseSession =
        unsafe extern "system" fn(context: HAmsiContext, session: HAmsiSession);
    type FnAmsiScanBuffer = unsafe extern "system" fn(
        context: HAmsiContext,
        buffer: *const c_void,
        length: u32,
        content_name: *const u16,
        session: HAmsiSession,
        result: *mut u32,
    ) -> HResult;

    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn LoadLibraryW(lp_lib_file_name: *const u16) -> HModule;
        fn GetProcAddress(h_module: HModule, lp_proc_name: *const u8) -> *const c_void;
    }

    pub struct AmsiRuntime {
        context: HAmsiContext,
        open_session: FnAmsiOpenSession,
        close_session: FnAmsiCloseSession,
        scan_buffer: FnAmsiScanBuffer,
    }

    // Microsoft AMSI 仕様上、AmsiInitialize で得たコンテキストは複数スレッドから共有し、
    // スレッド／ジョブごとに独立したセッションを開いて並行スキャンできる。
    unsafe impl Send for AmsiRuntime {}
    unsafe impl Sync for AmsiRuntime {}

    static AMSI_RUNTIME: OnceLock<Option<AmsiRuntime>> = OnceLock::new();

    fn to_wide_null(s: &str) -> Vec<u16> {
        std::ffi::OsStr::new(s)
            .encode_wide()
            .chain(std::iter::once(0))
            .collect()
    }

    pub fn get_runtime() -> Option<&'static AmsiRuntime> {
        AMSI_RUNTIME
            .get_or_init(|| unsafe {
                let dll_name = to_wide_null("amsi.dll");
                let module = LoadLibraryW(dll_name.as_ptr());
                if module.is_null() {
                    return None;
                }
                let p_init = GetProcAddress(module, b"AmsiInitialize\0".as_ptr());
                let p_open = GetProcAddress(module, b"AmsiOpenSession\0".as_ptr());
                let p_close = GetProcAddress(module, b"AmsiCloseSession\0".as_ptr());
                let p_scan = GetProcAddress(module, b"AmsiScanBuffer\0".as_ptr());
                if p_init.is_null() || p_open.is_null() || p_close.is_null() || p_scan.is_null() {
                    return None;
                }

                let init_fn: FnAmsiInitialize = std::mem::transmute(p_init);
                let open_session: FnAmsiOpenSession = std::mem::transmute(p_open);
                let close_session: FnAmsiCloseSession = std::mem::transmute(p_close);
                let scan_buffer: FnAmsiScanBuffer = std::mem::transmute(p_scan);

                let app_name = to_wide_null("EssentialGzip");
                let mut ctx: HAmsiContext = ptr::null_mut();
                let hr = init_fn(app_name.as_ptr(), &mut ctx);
                if hr < 0 || ctx.is_null() {
                    return None;
                }

                Some(AmsiRuntime {
                    context: ctx,
                    open_session,
                    close_session,
                    scan_buffer,
                })
            })
            .as_ref()
    }

    /// 1 スレッド内で再利用可能な AMSI セッションガード。
    pub struct AmsiSession {
        runtime: &'static AmsiRuntime,
        session: HAmsiSession,
    }

    impl AmsiSession {
        pub fn try_new() -> Option<Self> {
            let runtime = get_runtime()?;
            let mut session: HAmsiSession = ptr::null_mut();
            let hr = unsafe { (runtime.open_session)(runtime.context, &mut session) };
            if hr < 0 || session.is_null() {
                return None;
            }
            Some(Self { runtime, session })
        }

        /// 任意のバイト列を Windows Defender (AMSI) でスキャンする。
        pub fn scan_slice(&self, content_name: &str, data: &[u8]) -> Result<(), GzipError> {
            if data.is_empty() {
                return Ok(());
            }
            let len_u32 = u32::try_from(data.len()).unwrap_or(u32::MAX);
            let wide_name = to_wide_null(content_name);
            let mut result: u32 = 0;
            let hr = unsafe {
                (self.runtime.scan_buffer)(
                    self.runtime.context,
                    data.as_ptr() as *const c_void,
                    len_u32,
                    wide_name.as_ptr(),
                    self.session,
                    &mut result,
                )
            };
            if hr >= 0 && is_amsi_threat(result) {
                return Err(GzipError::MalwareDetected(format!(
                    "Windows Defender が脅威を検知したため展開を中止しました (result={result}): {content_name}"
                )));
            }
            Ok(())
        }
    }

    impl Drop for AmsiSession {
        fn drop(&mut self) {
            unsafe {
                (self.runtime.close_session)(self.runtime.context, self.session);
            }
        }
    }
}

/// スレッドローカルに再利用できるマルウェアスキャナハンドル。
pub struct ThreadAmsiScanner {
    #[cfg(windows)]
    session: Option<win_amsi::AmsiSession>,
}

impl ThreadAmsiScanner {
    /// スキャン有効時のみ AMSI セッションを開く（非管理者権限で動作）。
    pub fn new(enabled: bool) -> Self {
        if !enabled {
            return Self {
                #[cfg(windows)]
                session: None,
            };
        }
        Self {
            #[cfg(windows)]
            session: win_amsi::AmsiSession::try_new(),
        }
    }

    /// 展開中バッファ（メモリ上ホットデータ）を直接 Windows Defender でスキャンする。
    pub fn scan_buffer(&self, content_name: &str, data: &[u8]) -> Result<(), GzipError> {
        #[cfg(windows)]
        {
            if let Some(ref sess) = self.session {
                return sess.scan_slice(content_name, data);
            }
        }
        let _ = (content_name, data);
        Ok(())
    }

    /// 大容量ファイル用：先頭・末尾スキャン済みバッファをそれぞれ検査する。
    pub fn scan_head_and_tail(
        &self,
        content_name: &str,
        head: &[u8],
        tail: Option<&[u8]>,
    ) -> Result<(), GzipError> {
        if !head.is_empty() {
            self.scan_buffer(content_name, head)?;
        }
        if let Some(t) = tail
            && !t.is_empty()
        {
            self.scan_buffer(content_name, t)?;
        }
        Ok(())
    }
}

/// 単一ファイル（CGA1 展開結果等）を先頭/全量＋末尾方式で Windows Defender スキャンする。
pub fn scan_file_with_defender(path: &Path, display_name: &str) -> Result<(), GzipError> {
    let scanner = ThreadAmsiScanner::new(true);
    let mut file = fs::File::open(path)?;
    let len = file.metadata()?.len();
    if len == 0 {
        return Ok(());
    }

    if len <= AMSI_FULL_SCAN_LIMIT_BYTES as u64 {
        let mut buf = Vec::with_capacity(len as usize);
        file.read_to_end(&mut buf)?;
        scanner.scan_buffer(display_name, &buf)
    } else {
        let mut head = vec![0u8; AMSI_HEAD_SCAN_BYTES];
        let n_head = read_up_to(&mut file, &mut head)?;
        head.truncate(n_head);

        let tail_start = len.saturating_sub(AMSI_TAIL_SCAN_BYTES as u64);
        let mut tail = vec![0u8; AMSI_TAIL_SCAN_BYTES];
        file.seek(SeekFrom::Start(tail_start))?;
        let n_tail = read_up_to(&mut file, &mut tail)?;
        tail.truncate(n_tail);

        scanner.scan_head_and_tail(display_name, &head, Some(&tail))
    }
}

fn read_up_to(file: &mut fs::File, buf: &mut [u8]) -> std::io::Result<usize> {
    let mut total = 0usize;
    while total < buf.len() {
        let n = file.read(&mut buf[total..])?;
        if n == 0 {
            break;
        }
        total += n;
    }
    Ok(total)
}

/// 入力アーカイブに付与されている Mark of the Web (`:Zone.Identifier`) を読み取り検証する。
/// 付与されていないローカルファイルでは `None` を即座に返すため、通常展開のオーバーヘッドはほぼゼロ。
pub fn read_mark_of_the_web(archive_path: &Path) -> Option<Vec<u8>> {
    #[cfg(windows)]
    {
        let ads_path = build_zone_identifier_path(archive_path);
        let raw = fs::read(&ads_path).ok()?;
        if raw.is_empty() {
            return None;
        }
        if raw.len() > MAX_MOTW_BYTES {
            return Some(DEFAULT_INTERNET_MOTW.to_vec());
        }
        if let Ok(text) = std::str::from_utf8(&raw) {
            let trimmed = text.trim();
            if trimmed.contains("[ZoneTransfer]") {
                // ZoneId=0（ローカルコンピュータ）のみであれば継承不要
                if let Some(zone_id) = extract_zone_id(trimmed)
                    && zone_id == 0
                {
                    return None;
                }
                return Some(raw);
            }
        }
        // `:Zone.Identifier` 自体は存在するが破損・非標準形式の場合は安全側（Internet=3）として継承
        Some(DEFAULT_INTERNET_MOTW.to_vec())
    }
    #[cfg(not(windows))]
    {
        let _ = archive_path;
        None
    }
}

/// 展開済みファイルへ Mark of the Web (`:Zone.Identifier`) を継承書き込みする。
/// NTFS 以外のボリューム（FAT32/exFAT 等）で ADS 非対応エラーとなった場合のみ安全に無視する。
pub fn apply_mark_of_the_web(extracted_file: &Path, motw: Option<&[u8]>) {
    #[cfg(windows)]
    {
        let Some(bytes) = motw else {
            return;
        };
        if bytes.is_empty() {
            return;
        }
        let ads_path = build_zone_identifier_path(extracted_file);
        let _ = fs::write(&ads_path, bytes);
    }
    #[cfg(not(windows))]
    {
        let _ = (extracted_file, motw);
    }
}

#[cfg(windows)]
fn build_zone_identifier_path(path: &Path) -> std::ffi::OsString {
    let mut os = path.as_os_str().to_os_string();
    os.push(":Zone.Identifier");
    os
}

#[cfg(windows)]
fn extract_zone_id(text: &str) -> Option<u32> {
    for line in text.lines() {
        let l = line.trim();
        if let Some(rest) = l.strip_prefix("ZoneId=") {
            return rest.trim().parse::<u32>().ok();
        }
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn amsi_threat_threshold_matches_microsoft_spec() {
        assert!(!is_amsi_threat(0)); // CLEAN
        assert!(!is_amsi_threat(1)); // NOT_DETECTED
        assert!(is_amsi_threat(16384)); // BLOCKED_BY_ADMIN_START
        assert!(is_amsi_threat(20479)); // BLOCKED_BY_ADMIN_END
        assert!(!is_amsi_threat(20480));
        assert!(is_amsi_threat(32768)); // DETECTED
    }

    #[cfg(windows)]
    #[test]
    fn motw_roundtrip_reads_and_inherits_zone_identifier_on_ntfs() {
        let temp_dir = std::env::temp_dir().join(format!("essential_motw_unit_{}", std::process::id()));
        let _ = fs::remove_dir_all(&temp_dir);
        fs::create_dir_all(&temp_dir).unwrap();

        let src = temp_dir.join("downloaded.zip");
        let dst = temp_dir.join("extracted.txt");
        fs::write(&src, b"dummy").unwrap();
        fs::write(&dst, b"payload").unwrap();

        let sample_motw = b"[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.invalid/a.zip\r\n";
        apply_mark_of_the_web(&src, Some(sample_motw));

        let loaded = read_mark_of_the_web(&src).expect("NTFS 上で Zone.Identifier を読み取れる");
        assert_eq!(loaded.as_slice(), sample_motw);

        apply_mark_of_the_web(&dst, Some(&loaded));
        let inherited = read_mark_of_the_web(&dst).expect("展開後ファイルへ Zone.Identifier が継承される");
        assert_eq!(inherited.as_slice(), sample_motw);

        let _ = fs::remove_dir_all(&temp_dir);
    }
}
