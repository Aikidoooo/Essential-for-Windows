//! Essential オリジナル超高速圧縮・展開エンジン (CoZip 設計参考 / CGA1 + ZIP + wgpu GPU協調)。
//!
//! 公開ライブラリ API:
//! - `encode(input, output, options)`
//! - `decode(input, output, backend, limits)`
//! - `inspect(input, limits)`
//! - `verify(input, backend, limits)`
//! - `pack_path` / `unpack_path` / `inspect_path` / `verify_path`（一時出力＋検査後公開）
//! - `benchmark_sample`（CPU vs GPU 実測比較）

pub mod cga1;
pub mod gpu;
pub mod scheduler;
pub mod security;
pub mod zip_archive;
pub mod zip_crypto;

use std::fs::{self, File, OpenOptions};
use std::io::{BufReader, BufWriter, Read, Seek, SeekFrom, Write};
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};

use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};

pub use cga1::{CgaError, CgaInspectSummary, CgaLimits, DEFAULT_NOMINAL_CHUNK_LEN};
pub use gpu::{GpuProbeInfo, probe_gpu_info};
pub use security::UnpackSecurityOptions;
pub use zip_archive::ZipInspectSummary;

static TMP_NONCE: AtomicU64 = AtomicU64::new(1);

/// 圧縮・展開に用いるバックエンド指定。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum BackendMode {
    Auto,
    Cpu,
    Gpu,
}

impl BackendMode {
    pub fn as_str(self) -> &'static str {
        match self {
            Self::Auto => "auto",
            Self::Cpu => "cpu",
            Self::Gpu => "gpu",
        }
    }

    pub fn parse(raw: &str) -> Result<Self, GzipError> {
        match raw.trim().to_ascii_lowercase().as_str() {
            "auto" | "" => Ok(Self::Auto),
            "cpu" => Ok(Self::Cpu),
            "gpu" => Ok(Self::Gpu),
            other => Err(GzipError::InvalidArgument(format!(
                "不明なバックエンド指定です: {other}"
            ))),
        }
    }
}

/// 出力フォーマット指定。
#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum ArchiveFormat {
    Cga,
    Zip,
}

impl ArchiveFormat {
    pub fn parse(raw: &str) -> Result<Self, GzipError> {
        match raw.trim().to_ascii_lowercase().as_str() {
            "cga" | "cga1" | "" => Ok(Self::Cga),
            "zip" => Ok(Self::Zip),
            other => Err(GzipError::InvalidArgument(format!(
                "未対応のフォーマットです: {other}"
            ))),
        }
    }
}

/// 入力・出力の上限値設定。
#[derive(Debug, Clone, Copy)]
pub struct GzipLimits {
    pub max_total_uncompressed: u64,
    pub max_cga_frames: u64,
    pub max_zip_entries: usize,
}

impl Default for GzipLimits {
    fn default() -> Self {
        Self {
            max_total_uncompressed: 16 * 1024 * 1024 * 1024,
            max_cga_frames: 1_000_000,
            max_zip_entries: 100_000,
        }
    }
}

impl From<GzipLimits> for CgaLimits {
    fn from(value: GzipLimits) -> Self {
        Self {
            max_total_uncompressed: value.max_total_uncompressed,
            max_frames: value.max_cga_frames,
        }
    }
}

/// エンコードオプション。
#[derive(Debug, Clone)]
pub struct EncodeOptions {
    pub backend: BackendMode,
    pub nominal_chunk_len: u32,
    pub gpu_chunk_threshold: Option<usize>,
    pub total_bytes_hint: Option<u64>,
    pub password: Option<String>,
}

impl Default for EncodeOptions {
    fn default() -> Self {
        Self {
            backend: BackendMode::Auto,
            nominal_chunk_len: DEFAULT_NOMINAL_CHUNK_LEN,
            gpu_chunk_threshold: None,
            total_bytes_hint: None,
            password: None,
        }
    }
}

/// 進捗通知情報。読み込み済みバイト数と出力確定済みバイト数、全体予定バイト数を区別する。
#[derive(Debug, Clone, Copy)]
pub struct ProgressEvent {
    pub read_bytes: u64,
    pub committed_bytes: u64,
    pub total_bytes: u64,
    pub phase: &'static str,
}

/// 圧縮・展開・検証の処理結果と計測統計。
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct ProcessStats {
    pub format: String,
    pub backend_requested: String,
    pub backend_used: String,
    pub adapter_name: String,
    pub adapter_backend: String,
    pub input_bytes: u64,
    pub output_bytes: u64,
    pub compression_ratio_percent: f64,
    pub chunk_count: u64,
    pub codec0_chunks: u64,
    pub codec1_chunks: u64,
    pub cpu_chunks: u64,
    pub gpu_chunks: u64,
    pub gpu_fallbacks: u64,
    pub elapsed_ms: f64,
    pub throughput_mib_per_sec: f64,
    pub crc32: u32,
    pub read_ms: f64,
    pub compute_ms: f64,
    pub gpu_upload_ms: f64,
    pub gpu_kernel_ms: f64,
    pub gpu_readback_ms: f64,
    pub write_ms: f64,
}

/// CPU vs GPU ベンチマーク比較結果。
#[derive(Debug, Clone, Serialize, Deserialize)]
pub struct BenchmarkComparison {
    pub sample_bytes: u64,
    pub sha256_matched: bool,
    pub gpu_available: bool,
    pub adapter_name: String,
    pub cpu_encode_mib_s: f64,
    pub cpu_decode_mib_s: f64,
    pub gpu_encode_mib_s: f64,
    pub gpu_decode_mib_s: f64,
    pub compressed_bytes: u64,
    pub compression_ratio_percent: f64,
}

/// `inspect` コマンド統一結果。
#[derive(Debug, Clone, Serialize, Deserialize)]
#[serde(tag = "kind")]
pub enum InspectReport {
    Cga(CgaInspectSummary),
    Zip(ZipInspectSummary),
}

/// 明確に分類されたエラー型。
#[derive(Debug, Clone)]
pub enum GzipError {
    UnsupportedFormat(String),
    Corrupted(String),
    LimitExceeded(String),
    Io(String),
    GpuUnavailable(String),
    Cancelled,
    OutputExists(String),
    InvalidArgument(String),
    MalwareDetected(String),
    PasswordRequired(String),
    InvalidPassword(String),
}

impl std::fmt::Display for GzipError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::UnsupportedFormat(m) => write!(f, "未対応形式: {m}"),
            Self::Corrupted(m) => write!(f, "データ破損: {m}"),
            Self::LimitExceeded(m) => write!(f, "上限超過: {m}"),
            Self::Io(m) => write!(f, "I/Oエラー: {m}"),
            Self::GpuUnavailable(m) => write!(f, "GPU利用不可: {m}"),
            Self::Cancelled => write!(f, "処理がキャンセルされました"),
            Self::OutputExists(m) => write!(f, "出力先が既に存在します: {m}"),
            Self::InvalidArgument(m) => write!(f, "引数エラー: {m}"),
            Self::MalwareDetected(m) => write!(f, "マルウェア検知: {m}"),
            Self::PasswordRequired(m) => write!(f, "パスワードが必要です: {m}"),
            Self::InvalidPassword(m) => write!(f, "パスワード不一致: {m}"),
        }
    }
}

impl std::error::Error for GzipError {}

impl From<CgaError> for GzipError {
    fn from(value: CgaError) -> Self {
        match value {
            CgaError::UnsupportedFormat(m) => Self::UnsupportedFormat(m),
            CgaError::Corrupted(m) => Self::Corrupted(m),
            CgaError::LimitExceeded(m) => Self::LimitExceeded(m),
            CgaError::Io(m) => Self::Io(m),
        }
    }
}

impl From<std::io::Error> for GzipError {
    fn from(value: std::io::Error) -> Self {
        Self::Io(value.to_string())
    }
}

/// 障害またはキャンセル時に一時ファイルを確実に削除する RAII ガード。
struct TempFileGuard {
    path: PathBuf,
    armed: bool,
}

impl TempFileGuard {
    fn new(parent_dir: &Path, prefix: &str) -> Result<Self, GzipError> {
        let nonce = TMP_NONCE.fetch_add(1, Ordering::Relaxed);
        let pid = std::process::id();
        let file_name = format!(".{prefix}_{pid}_{nonce}.tmp");
        let path = parent_dir.join(file_name);
        // create_new で既存競合を防ぎつつ一時ファイルを作成する
        let _ = OpenOptions::new().write(true).create_new(true).open(&path)?;
        Ok(Self { path, armed: true })
    }

    fn disarm(&mut self) {
        self.armed = false;
    }
}

impl Drop for TempFileGuard {
    fn drop(&mut self) {
        if self.armed {
            let _ = fs::remove_file(&self.path);
        }
    }
}

/// 障害時に一時ディレクトリを削除する RAII ガード。
struct TempDirGuard {
    path: PathBuf,
    armed: bool,
}

impl TempDirGuard {
    fn new(parent_dir: &Path, prefix: &str) -> Result<Self, GzipError> {
        let nonce = TMP_NONCE.fetch_add(1, Ordering::Relaxed);
        let pid = std::process::id();
        let path = parent_dir.join(format!(".{prefix}_{pid}_{nonce}_dir"));
        fs::create_dir_all(&path)?;
        Ok(Self { path, armed: true })
    }

    fn disarm(&mut self) {
        self.armed = false;
    }
}

impl Drop for TempDirGuard {
    fn drop(&mut self) {
        if self.armed {
            let _ = fs::remove_dir_all(&self.path);
        }
    }
}

/// 出力先が未存在であることを検査した上で、一時ファイルから非上書きで公開する。
fn publish_temp_file_no_overwrite(temp_path: &Path, final_path: &Path) -> Result<(), GzipError> {
    if final_path.exists() {
        return Err(GzipError::OutputExists(final_path.display().to_string()));
    }
    // hard_link はターゲットが既存の場合に必ず失敗するため原子的な非上書き公開となる
    match fs::hard_link(temp_path, final_path) {
        Ok(()) => {
            let _ = fs::remove_file(temp_path);
            Ok(())
        }
        Err(e) if e.kind() == std::io::ErrorKind::AlreadyExists => {
            Err(GzipError::OutputExists(final_path.display().to_string()))
        }
        Err(_) => {
            // 別ファイルシステム等で hard_link 不可の場合も未存在確認済みで rename
            if final_path.exists() {
                return Err(GzipError::OutputExists(final_path.display().to_string()));
            }
            fs::rename(temp_path, final_path)?;
            Ok(())
        }
    }
}

/// 基本ライブラリ API: ストリームを CGA1 で圧縮する。
pub fn encode(
    input: impl Read,
    output: impl Write,
    options: &EncodeOptions,
) -> Result<ProcessStats, GzipError> {
    scheduler::encode_cga_stream(input, output, options, None, |_| {})
}

/// 基本ライブラリ API: CGA1 ストリームを展開する。
pub fn decode(
    input: impl Read,
    mut output: impl Write,
    backend: BackendMode,
    limits: GzipLimits,
) -> Result<ProcessStats, GzipError> {
    scheduler::decode_cga_stream(input, Some(&mut output), backend, limits.into(), None, None, |_| {})
}

/// 基本ライブラリ API: CGA1 ストリーム構造を検査する。
pub fn inspect(mut input: impl Read, limits: GzipLimits) -> Result<CgaInspectSummary, GzipError> {
    cga1::inspect_stream(&mut input, limits.into()).map_err(GzipError::from)
}

/// 基本ライブラリ API: CGA1 ストリームの実データ（サイズ・CRC・終端）を書き出し無しで検証する。
pub fn verify(
    input: impl Read,
    backend: BackendMode,
    limits: GzipLimits,
) -> Result<ProcessStats, GzipError> {
    scheduler::decode_cga_stream(input, None, backend, limits.into(), None, None, |_| {})
}

/// 単一または複数パス指定による圧縮（CGA1 または 1つの標準 ZIP）。既存出力があれば失敗し、一時出力検査後に公開する。
pub fn pack_paths(
    input_paths: &[PathBuf],
    output_path: &Path,
    format: ArchiveFormat,
    options: &EncodeOptions,
    cancel: Option<&AtomicBool>,
    mut on_progress: impl FnMut(ProgressEvent),
) -> Result<ProcessStats, GzipError> {
    if output_path.exists() {
        return Err(GzipError::OutputExists(output_path.display().to_string()));
    }
    if input_paths.is_empty() {
        return Err(GzipError::InvalidArgument("入力が指定されていません".into()));
    }
    for input_path in input_paths {
        if !input_path.exists() {
            return Err(GzipError::Io(format!(
                "入力が存在しません: {}",
                input_path.display()
            )));
        }
    }

    let parent_dir = output_path
        .parent()
        .filter(|p| !p.as_os_str().is_empty())
        .unwrap_or_else(|| Path::new("."));
    fs::create_dir_all(parent_dir)?;

    let mut temp_guard = TempFileGuard::new(parent_dir, "essential_pack")?;

    let stats = match format {
        ArchiveFormat::Cga => {
            if options.password.as_deref().is_some_and(|p| !p.is_empty()) {
                return Err(GzipError::InvalidArgument(
                    "AES-256 パスワード暗号化は標準 ZIP 形式でご利用ください".into(),
                ));
            }
            if input_paths.len() != 1 || !input_paths[0].is_file() {
                return Err(GzipError::InvalidArgument(
                    "CGA1 形式は単一ファイルの入力に対応しています（複数ファイルやフォルダは ZIP 形式を使用してください）".into(),
                ));
            }
            let input_path = &input_paths[0];
            let file_len = fs::metadata(input_path)?.len();
            let mut opts_with_hint = options.clone();
            opts_with_hint.total_bytes_hint = opts_with_hint.total_bytes_hint.or(Some(file_len));

            let src = BufReader::new(File::open(input_path)?);
            let mut dst = BufWriter::new(File::create(&temp_guard.path)?);
            let res = scheduler::encode_cga_stream(src, &mut dst, &opts_with_hint, cancel, &mut on_progress)?;
            dst.flush()?;
            let verify_file = BufReader::new(File::open(&temp_guard.path)?);
            cga1::inspect_stream(&mut { verify_file }, CgaLimits::default())?;
            res
        }
        ArchiveFormat::Zip => zip_archive::pack_zip_paths_with_password(
            input_paths,
            &temp_guard.path,
            options.backend,
            options.password.as_deref().filter(|p| !p.is_empty()),
            cancel,
            on_progress,
        )?,
    };

    publish_temp_file_no_overwrite(&temp_guard.path, output_path)?;
    temp_guard.disarm();
    Ok(stats)
}

/// パス指定による圧縮（CGA1 または ZIP）。
pub fn pack_path(
    input_path: &Path,
    output_path: &Path,
    format: ArchiveFormat,
    options: &EncodeOptions,
    cancel: Option<&AtomicBool>,
    on_progress: impl FnMut(ProgressEvent),
) -> Result<ProcessStats, GzipError> {
    pack_paths(&[input_path.to_path_buf()], output_path, format, options, cancel, on_progress)
}

/// マジックおよび構造認識でファイル種別（CGA1 / ZIP）を判別する。
pub fn detect_archive_format(path: &Path) -> Result<ArchiveFormat, GzipError> {
    let mut file = File::open(path)?;
    let mut magic = [0u8; 4];
    let n = file.read(&mut magic)?;
    if n == 4 && magic == cga1::CGA1_MAGIC {
        return Ok(ArchiveFormat::Cga);
    }
    file.seek(SeekFrom::Start(0))?;
    if zip::ZipArchive::new(BufReader::new(file)).is_ok() {
        return Ok(ArchiveFormat::Zip);
    }
    Err(GzipError::UnsupportedFormat(format!(
        "CGA1 または標準 ZIP 形式として認識できません: {}",
        path.display()
    )))
}

/// 単一または複数アーカイブを 1 つの出力先へ展開する（既定で Windows Defender スキャン＋MoTW 継承有効）。
pub fn unpack_paths(
    input_paths: &[PathBuf],
    output_path: &Path,
    backend: BackendMode,
    limits: GzipLimits,
    cancel: Option<&AtomicBool>,
    on_progress: impl FnMut(ProgressEvent),
) -> Result<ProcessStats, GzipError> {
    unpack_paths_with_options(
        input_paths,
        output_path,
        backend,
        limits,
        &UnpackSecurityOptions::default(),
        cancel,
        on_progress,
    )
}

/// セキュリティオプション（パスワード・Defender AMSI スキャン・MoTW 継承）指定で展開する。
pub fn unpack_paths_with_options(
    input_paths: &[PathBuf],
    output_path: &Path,
    backend: BackendMode,
    limits: GzipLimits,
    security: &UnpackSecurityOptions,
    cancel: Option<&AtomicBool>,
    mut on_progress: impl FnMut(ProgressEvent),
) -> Result<ProcessStats, GzipError> {
    if output_path.exists() {
        return Err(GzipError::OutputExists(output_path.display().to_string()));
    }
    if input_paths.is_empty() {
        return Err(GzipError::InvalidArgument("展開対象が指定されていません".into()));
    }

    let parent_dir = output_path
        .parent()
        .filter(|p| !p.as_os_str().is_empty())
        .unwrap_or_else(|| Path::new("."));
    fs::create_dir_all(parent_dir)?;

    // 単一 CGA1 ファイルはファイルとして展開する
    if input_paths.len() == 1 && detect_archive_format(&input_paths[0])? == ArchiveFormat::Cga {
        let input_path = &input_paths[0];
        let in_len = fs::metadata(input_path)?.len();
        let motw = if security.inherit_motw {
            security::read_mark_of_the_web(input_path)
        } else {
            None
        };
        let mut temp_guard = TempFileGuard::new(parent_dir, "essential_unpack")?;
        let src = BufReader::new(File::open(input_path)?);
        let mut dst = BufWriter::new(File::create(&temp_guard.path)?);
        let stats = scheduler::decode_cga_stream(
            src,
            Some(&mut dst),
            backend,
            limits.into(),
            Some(in_len),
            cancel,
            &mut on_progress,
        )?;
        dst.flush()?;
        drop(dst);

        if security.scan_malware {
            let label = output_path
                .file_name()
                .and_then(|s| s.to_str())
                .unwrap_or("unpacked.bin");
            security::scan_file_with_defender(&temp_guard.path, label)?;
        }
        if let Some(ref m) = motw {
            security::apply_mark_of_the_web(&temp_guard.path, Some(m));
        }

        publish_temp_file_no_overwrite(&temp_guard.path, output_path)?;
        temp_guard.disarm();
        return Ok(stats);
    }

    // 単一 ZIP または複数アーカイブを 1 つのまとめ先ディレクトリへ展開する
    let mut temp_root = TempDirGuard::new(parent_dir, "essential_unpack_bundle")?;
    let mut agg_input_bytes = 0u64;
    let mut agg_output_bytes = 0u64;
    let mut agg_chunks = 0u64;
    let mut agg_cpu = 0u64;
    let mut agg_gpu = 0u64;
    let mut agg_elapsed = 0.0f64;
    let mut last_crc = 0u32;
    let mut adapter_name = String::from("CPU");
    let mut adapter_backend = String::from("Cpu");
    let mut last_format = String::from("ZIP");

    let target_dir_name = output_path
        .file_name()
        .and_then(|s| s.to_str())
        .unwrap_or("");

    let total_input_all: u64 = input_paths
        .iter()
        .filter_map(|p| fs::metadata(p).ok().map(|m| m.len()))
        .sum();
    let mut done_input_bytes = 0u64;

    for (idx, archive_path) in input_paths.iter().enumerate() {
        if cancel.is_some_and(|c| c.load(Ordering::Relaxed)) {
            return Err(GzipError::Cancelled);
        }
        let fmt = detect_archive_format(archive_path)?;
        let this_in_len = fs::metadata(archive_path)?.len();
        let motw = if security.inherit_motw {
            security::read_mark_of_the_web(archive_path)
        } else {
            None
        };

        match fmt {
            ArchiveFormat::Cga => {
                let raw_name = derive_cga_restored_filename(archive_path);
                let dst_file = unique_path_in_dir(&temp_root.path, &raw_name);
                let src = BufReader::new(File::open(archive_path)?);
                let mut dst = BufWriter::new(File::create(&dst_file)?);
                let st = scheduler::decode_cga_stream(
                    src,
                    Some(&mut dst),
                    backend,
                    limits.into(),
                    Some(this_in_len),
                    cancel,
                    |ev| {
                        on_progress(ProgressEvent {
                            read_bytes: done_input_bytes + ev.read_bytes.min(this_in_len),
                            committed_bytes: agg_output_bytes + ev.committed_bytes,
                            total_bytes: total_input_all.max(1),
                            phase: ev.phase,
                        });
                    },
                )?;
                dst.flush()?;
                drop(dst);
                if security.scan_malware {
                    security::scan_file_with_defender(&dst_file, &raw_name)?;
                }
                if let Some(ref m) = motw {
                    security::apply_mark_of_the_web(&dst_file, Some(m));
                }
                agg_input_bytes += st.input_bytes;
                agg_output_bytes += st.output_bytes;
                agg_chunks += st.chunk_count;
                agg_cpu += st.cpu_chunks;
                agg_gpu += st.gpu_chunks;
                agg_elapsed += st.elapsed_ms;
                last_crc = st.crc32;
                adapter_name = st.adapter_name;
                adapter_backend = st.adapter_backend;
                last_format = "CGA1".into();
            }
            ArchiveFormat::Zip => {
                let mut sub_stage = TempDirGuard::new(parent_dir, &format!("essential_zip_sub_{idx}"))?;
                let st = zip_archive::unpack_zip_to_dir_secure(
                    archive_path,
                    &sub_stage.path,
                    limits,
                    security,
                    motw.as_deref(),
                    cancel,
                    |ev| {
                        let ratio = if ev.total_bytes > 0 {
                            (ev.read_bytes as f64 / ev.total_bytes as f64).clamp(0.0, 1.0)
                        } else {
                            0.5
                        };
                        let approx = done_input_bytes + (this_in_len as f64 * ratio) as u64;
                        on_progress(ProgressEvent {
                            read_bytes: approx,
                            committed_bytes: agg_output_bytes + ev.committed_bytes,
                            total_bytes: total_input_all.max(1),
                            phase: ev.phase,
                        });
                    },
                )?;

                // 二重フォルダ防止: トップレベルが 1 つのラッパーフォルダのみなら中身を引き上げる
                let archive_stem = archive_path
                    .file_stem()
                    .and_then(|s| s.to_str())
                    .unwrap_or("");
                unwrap_redundant_single_root(&sub_stage.path, target_dir_name, archive_stem)?;

                // 一時展開物をまとめ先フォルダへ衝突安全に移動する
                merge_dir_contents(&sub_stage.path, &temp_root.path)?;
                let _ = fs::remove_dir_all(&sub_stage.path);
                sub_stage.disarm();

                agg_input_bytes += st.input_bytes;
                agg_output_bytes += st.output_bytes;
                agg_chunks += st.chunk_count;
                agg_cpu += st.cpu_chunks;
                agg_gpu += st.gpu_chunks;
                agg_elapsed += st.elapsed_ms;
                last_crc = st.crc32;
                last_format = if input_paths.len() > 1 { "MULTI".into() } else { "ZIP".into() };
            }
        }
        done_input_bytes += this_in_len;
    }

    // 全展開結果が1フォルダのみ（まとめ先のフォルダ名と同名）になっていればもう一段整理
    unwrap_redundant_single_root(&temp_root.path, target_dir_name, target_dir_name)?;

    if output_path.exists() {
        return Err(GzipError::OutputExists(output_path.display().to_string()));
    }
    fs::rename(&temp_root.path, output_path)?;
    temp_root.disarm();

    let throughput = if agg_elapsed > 0.001 {
        (agg_output_bytes as f64 / (1024.0 * 1024.0)) / (agg_elapsed / 1000.0)
    } else {
        0.0
    };

    Ok(ProcessStats {
        format: last_format,
        backend_requested: backend.as_str().into(),
        backend_used: if agg_gpu > 0 && agg_cpu > 0 {
            "hybrid(cpu+gpu)".into()
        } else if agg_gpu > 0 {
            "gpu".into()
        } else {
            "cpu".into()
        },
        adapter_name,
        adapter_backend,
        input_bytes: agg_input_bytes,
        output_bytes: agg_output_bytes,
        compression_ratio_percent: if agg_output_bytes > 0 {
            (agg_input_bytes as f64 / agg_output_bytes as f64) * 100.0
        } else {
            100.0
        },
        chunk_count: agg_chunks,
        codec0_chunks: 0,
        codec1_chunks: 0,
        cpu_chunks: agg_cpu,
        gpu_chunks: agg_gpu,
        gpu_fallbacks: 0,
        elapsed_ms: agg_elapsed,
        throughput_mib_per_sec: throughput,
        crc32: last_crc,
        read_ms: 0.0,
        compute_ms: agg_elapsed,
        gpu_upload_ms: 0.0,
        gpu_kernel_ms: 0.0,
        gpu_readback_ms: 0.0,
        write_ms: 0.0,
    })
}

/// パス指定による展開（CGA1 / ZIP 自動判別）。既存出力があれば失敗し、一時出力検証後に公開する。
pub fn unpack_path(
    input_path: &Path,
    output_path: &Path,
    backend: BackendMode,
    limits: GzipLimits,
    cancel: Option<&AtomicBool>,
    on_progress: impl FnMut(ProgressEvent),
) -> Result<ProcessStats, GzipError> {
    unpack_paths(&[input_path.to_path_buf()], output_path, backend, limits, cancel, on_progress)
}

fn derive_cga_restored_filename(cga_path: &Path) -> String {
    let name = cga_path.file_name().and_then(|s| s.to_str()).unwrap_or("restored");
    if let Some(stripped) = name.strip_suffix(".cga").or_else(|| name.strip_suffix(".CGA"))
        && !stripped.is_empty()
    {
        return stripped.to_string();
    }
    format!("{name}_restored")
}

fn unique_path_in_dir(dir: &Path, raw_name: &str) -> PathBuf {
    let candidate = dir.join(raw_name);
    if !candidate.exists() {
        return candidate;
    }
    let path = Path::new(raw_name);
    let stem = path.file_stem().and_then(|s| s.to_str()).unwrap_or("item");
    let ext = path.extension().and_then(|s| s.to_str());
    for i in 1..10000 {
        let name = match ext {
            Some(e) if !e.is_empty() => format!("{stem} ({i}).{e}"),
            _ => format!("{stem} ({i})"),
        };
        let next = dir.join(name);
        if !next.exists() {
            return next;
        }
    }
    candidate
}

/// 展開直下ディレクトリ内に「唯一の非空ディレクトリ（フォルダ→フォルダ→中身の重複要因）」があれば引き上げてフラット化する。
fn unwrap_redundant_single_root(
    stage_dir: &Path,
    target_dir_name: &str,
    archive_stem: &str,
) -> Result<(), GzipError> {
    // 初回1段の非空単一フォルダ、および同一名が連続する二重ラッパーを最大4段まで整理する
    for depth in 0..4 {
        let entries: Vec<PathBuf> = fs::read_dir(stage_dir)?
            .filter_map(|e| e.ok().map(|x| x.path()))
            .collect();
        if entries.len() != 1 || !entries[0].is_dir() {
            break;
        }
        let only_dir = &entries[0];
        let dir_name = only_dir.file_name().and_then(|s| s.to_str()).unwrap_or("");
        let inner_count = fs::read_dir(only_dir)?.count();
        if inner_count == 0 {
            // 空ディレクトリ1個だけが目的だった場合は消さずに維持する
            break;
        }

        let same_name = (!target_dir_name.is_empty() && dir_name.eq_ignore_ascii_case(target_dir_name))
            || (!archive_stem.is_empty() && dir_name.eq_ignore_ascii_case(archive_stem));

        // 0段目は常に単一非空ラッパーを1段外し、2段目以降は同じ名前（または同名ネスト）が続く場合のみ外す
        if depth > 0 && !same_name {
            break;
        }

        let tmp_holder = stage_dir.join(format!(".__essential_unwrap_{depth}"));
        fs::rename(only_dir, &tmp_holder)?;
        for child_res in fs::read_dir(&tmp_holder)? {
            let child = child_res?.path();
            if let Some(name) = child.file_name() {
                let dst = stage_dir.join(name);
                if dst.exists() {
                    let unique = unique_path_in_dir(stage_dir, &name.to_string_lossy());
                    fs::rename(&child, unique)?;
                } else {
                    fs::rename(&child, dst)?;
                }
            }
        }
        let _ = fs::remove_dir_all(&tmp_holder);
    }
    Ok(())
}

fn merge_dir_contents(src_dir: &Path, dst_dir: &Path) -> Result<(), GzipError> {
    for entry_res in fs::read_dir(src_dir)? {
        let entry = entry_res?;
        let src_path = entry.path();
        let Some(name_os) = src_path.file_name() else {
            continue;
        };
        let dst_path = dst_dir.join(name_os);
        if !dst_path.exists() {
            fs::rename(&src_path, &dst_path)?;
        } else if src_path.is_dir() && dst_path.is_dir() {
            merge_dir_contents(&src_path, &dst_path)?;
            let _ = fs::remove_dir_all(&src_path);
        } else {
            let unique = unique_path_in_dir(dst_dir, &name_os.to_string_lossy());
            fs::rename(&src_path, unique)?;
        }
    }
    Ok(())
}

/// パス指定によるアーカイブ構造検査 (`inspect`)。
pub fn inspect_path(input_path: &Path, limits: GzipLimits) -> Result<InspectReport, GzipError> {
    match detect_archive_format(input_path)? {
        ArchiveFormat::Cga => {
            let mut src = BufReader::new(File::open(input_path)?);
            let summary = cga1::inspect_stream(&mut src, limits.into())?;
            Ok(InspectReport::Cga(summary))
        }
        ArchiveFormat::Zip => {
            let summary = zip_archive::inspect_zip_path(input_path, limits)?;
            Ok(InspectReport::Zip(summary))
        }
    }
}

/// パス指定による実データ完全性検証 (`verify`)。
pub fn verify_path(
    input_path: &Path,
    backend: BackendMode,
    limits: GzipLimits,
) -> Result<ProcessStats, GzipError> {
    verify_path_with_password(input_path, backend, limits, None)
}

/// パスワード指定可能な実データ完全性検証 (`verify`)。
pub fn verify_path_with_password(
    input_path: &Path,
    backend: BackendMode,
    limits: GzipLimits,
    password: Option<&str>,
) -> Result<ProcessStats, GzipError> {
    match detect_archive_format(input_path)? {
        ArchiveFormat::Cga => {
            let src = BufReader::new(File::open(input_path)?);
            verify(src, backend, limits)
        }
        ArchiveFormat::Zip => zip_archive::verify_zip_path_with_password(
            input_path,
            limits,
            password.filter(|p| !p.is_empty()),
        ),
    }
}

/// GPU 協調 (wgpu) と CPU 並列 (rayon) の圧縮・展開速度と SHA-256 一致をベンチマーク測定する。
pub fn benchmark_sample(sample_mib: usize) -> Result<BenchmarkComparison, GzipError> {
    let clamped_mib = sample_mib.clamp(1, 32);
    let total_bytes = clamped_mib * 1024 * 1024;
    // テキスト＋反復構造パターン（PDeflate 共有辞書の特性が出る実用的ワークロード）
    let pattern = b"Essential GPU CoZip Benchmark Line 2026: CPU & wgpu WGSL parallel dictionary compression!\n";
    let mut raw = Vec::with_capacity(total_bytes);
    while raw.len() < total_bytes {
        let take = (total_bytes - raw.len()).min(pattern.len());
        raw.extend_from_slice(&pattern[..take]);
    }

    let orig_sha = Sha256::digest(&raw);
    let chunk_len = 1 * 1024 * 1024; // 1 MiB チャンクで複数並列・バッチ測定

    // CPU ウォーム＆計測
    let mut cpu_enc = Vec::new();
    let cpu_opts = EncodeOptions {
        backend: BackendMode::Cpu,
        nominal_chunk_len: chunk_len,
        ..Default::default()
    };
    let cpu_enc_stats = encode(&raw[..], &mut cpu_enc, &cpu_opts)?;
    let mut cpu_dec = Vec::with_capacity(total_bytes);
    let cpu_dec_stats = decode(&cpu_enc[..], &mut cpu_dec, BackendMode::Cpu, GzipLimits::default())?;

    let probe = probe_gpu_info();
    let mut gpu_encode_mib_s = 0.0;
    let mut gpu_decode_mib_s = 0.0;
    let mut sha_matched = Sha256::digest(&cpu_dec) == orig_sha;

    if probe.available {
        let mut gpu_enc = Vec::new();
        let gpu_opts = EncodeOptions {
            backend: BackendMode::Gpu,
            nominal_chunk_len: chunk_len,
            gpu_chunk_threshold: Some(1),
            ..Default::default()
        };
        let ge_stats = encode(&raw[..], &mut gpu_enc, &gpu_opts)?;
        gpu_encode_mib_s = ge_stats.throughput_mib_per_sec;

        let mut gpu_dec = Vec::with_capacity(total_bytes);
        let gd_stats = decode(&gpu_enc[..], &mut gpu_dec, BackendMode::Gpu, GzipLimits::default())?;
        gpu_decode_mib_s = gd_stats.throughput_mib_per_sec;

        if Sha256::digest(&gpu_dec) != orig_sha {
            sha_matched = false;
        }
    }

    Ok(BenchmarkComparison {
        sample_bytes: total_bytes as u64,
        sha256_matched: sha_matched,
        gpu_available: probe.available,
        adapter_name: probe.adapter_name,
        cpu_encode_mib_s: cpu_enc_stats.throughput_mib_per_sec,
        cpu_decode_mib_s: cpu_dec_stats.throughput_mib_per_sec,
        gpu_encode_mib_s,
        gpu_decode_mib_s,
        compressed_bytes: cpu_enc.len() as u64,
        compression_ratio_percent: cpu_enc_stats.compression_ratio_percent,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn sha256_hex(data: &[u8]) -> String {
        let hash = Sha256::digest(data);
        hash.iter().map(|b| format!("{b:02x}")).collect()
    }

    fn temp_test_dir(tag: &str) -> PathBuf {
        let nonce = TMP_NONCE.fetch_add(1, Ordering::Relaxed);
        let dir = std::env::temp_dir().join(format!("essential_gzip_test_{tag}_{nonce}"));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).unwrap();
        dir
    }

    #[test]
    fn crc32_matches_iso_hdlc_golden_vector() {
        assert_eq!(cga1::crc32_iso_hdlc(b"123456789"), 0xCBF43926);
    }

    #[test]
    fn dict_repeat_golden_example_abcd() {
        let dicts = vec![b"ABCD".to_vec()];
        // 命令: 0x01, dict_id=0 (00 00), len=9 (09 00) -> "ABCDABCDA"
        let cmds = [0x01u8, 0x00, 0x00, 0x09, 0x00];
        let mut out = vec![0u8; 9];
        cga1::decode_section_cpu(&cmds, &dicts, &mut out).unwrap();
        assert_eq!(&out, b"ABCDABCDA");
    }

    #[test]
    fn cga1_cpu_roundtrip_edge_cases_and_sha256() {
        let opts = EncodeOptions {
            backend: BackendMode::Cpu,
            nominal_chunk_len: 1 * 1024 * 1024,
            ..Default::default()
        };

        // 1. 空入力
        let empty = Vec::<u8>::new();
        let mut enc_empty = Vec::new();
        encode(&empty[..], &mut enc_empty, &opts).unwrap();
        assert_eq!(enc_empty.len(), 16 + 24);
        let mut dec_empty = Vec::new();
        decode(&enc_empty[..], &mut dec_empty, BackendMode::Cpu, GzipLimits::default()).unwrap();
        assert!(dec_empty.is_empty());

        // 2. 1バイト
        let one = [0x5Au8];
        let mut enc_one = Vec::new();
        encode(&one[..], &mut enc_one, &opts).unwrap();
        let mut dec_one = Vec::new();
        decode(&enc_one[..], &mut dec_one, BackendMode::Cpu, GzipLimits::default()).unwrap();
        assert_eq!(dec_one, one);

        // 3. 反復パターン + チャンク境界前後 (1MiB - 1, 1MiB, 1MiB + 123)
        for &size in &[1024 * 1024 - 1, 1024 * 1024, 1024 * 1024 + 123] {
            let mut src = Vec::with_capacity(size);
            let pat = b"0123456789ABCDEFessential_chunk_boundary_repeat!";
            while src.len() < size {
                let take = (size - src.len()).min(pat.len());
                src.extend_from_slice(&pat[..take]);
            }
            let mut encoded = Vec::new();
            let stats = encode(&src[..], &mut encoded, &opts).unwrap();
            assert!(stats.codec1_chunks >= 1);
            assert!(encoded.len() < src.len());

            let inspected = inspect(&encoded[..], GzipLimits::default()).unwrap();
            assert_eq!(inspected.declared_uncompressed_bytes, size as u64);

            let verified = verify(&encoded[..], BackendMode::Cpu, GzipLimits::default()).unwrap();
            assert_eq!(verified.output_bytes, size as u64);

            let mut decoded = Vec::new();
            decode(&encoded[..], &mut decoded, BackendMode::Cpu, GzipLimits::default()).unwrap();
            assert_eq!(sha256_hex(&decoded), sha256_hex(&src));
        }

        // 4. 圧縮効果が無い擬似乱数入力は Codec 0 が選ばれ展開一致すること
        let mut rnd = vec![0u8; 200_000];
        let mut x = 0x123456789ABCDEF0u64;
        for b in &mut rnd {
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            *b = (x & 0xFF) as u8;
        }
        let mut enc_rnd = Vec::new();
        let st_rnd = encode(&rnd[..], &mut enc_rnd, &opts).unwrap();
        assert_eq!(st_rnd.codec0_chunks, 1);
        let mut dec_rnd = Vec::new();
        decode(&enc_rnd[..], &mut dec_rnd, BackendMode::Cpu, GzipLimits::default()).unwrap();
        assert_eq!(dec_rnd, rnd);
    }

    #[test]
    fn cga1_rejects_corrupted_truncated_and_extra_data() {
        let opts = EncodeOptions {
            backend: BackendMode::Cpu,
            nominal_chunk_len: 1 * 1024 * 1024,
            ..Default::default()
        };
        let input = b"CGA1_ERROR_DETECTION_TEST_PATTERN".repeat(4000);
        let mut valid = Vec::new();
        encode(&input[..], &mut valid, &opts).unwrap();

        // マジック改ざん
        let mut bad_magic = valid.clone();
        bad_magic[0] = b'X';
        assert!(matches!(
            verify(&bad_magic[..], BackendMode::Cpu, GzipLimits::default()),
            Err(GzipError::UnsupportedFormat(_))
        ));

        // 途中切断
        let truncated = &valid[..valid.len() - 5];
        assert!(matches!(
            verify(truncated, BackendMode::Cpu, GzipLimits::default()),
            Err(GzipError::Corrupted(_))
        ));

        // 終端後の余分バイト
        let mut trailing = valid.clone();
        trailing.push(0x99);
        assert!(matches!(
            verify(&trailing[..], BackendMode::Cpu, GzipLimits::default()),
            Err(GzipError::Corrupted(_))
        ));

        // 上限超過
        let strict_limits = GzipLimits {
            max_total_uncompressed: 1024,
            max_cga_frames: 1000,
            max_zip_entries: 100,
        };
        assert!(matches!(
            verify(&valid[..], BackendMode::Cpu, strict_limits),
            Err(GzipError::LimitExceeded(_))
        ));
    }

    #[test]
    fn cpu_and_gpu_cross_decode_roundtrip_if_gpu_present() {
        let probe = probe_gpu_info();
        if !probe.available {
            // GPU が存在しない CI/ヘッドレス環境では Gpu 指定時に明確な GpuUnavailable を返すことを検証
            let err = encode(
                &b"hello"[..],
                &mut Vec::new(),
                &EncodeOptions {
                    backend: BackendMode::Gpu,
                    ..Default::default()
                },
            );
            assert!(matches!(err, Err(GzipError::GpuUnavailable(_))));
            return;
        }

        // 2 MiB + α (2チャンク超) の実データを GPU と CPU の全 4 組み合わせで相互復元
        let size = 2 * 1024 * 1024 + 777;
        let mut src = Vec::with_capacity(size);
        let unit = b"CoZip_WGPU_WGSL_Parallel_Section_Dictionary_Line_0123456789ABCDEF!\n";
        while src.len() < size {
            let take = (size - src.len()).min(unit.len());
            src.extend_from_slice(&unit[..take]);
        }
        let expected_hash = sha256_hex(&src);

        let cpu_opts = EncodeOptions {
            backend: BackendMode::Cpu,
            nominal_chunk_len: 1 * 1024 * 1024,
            ..Default::default()
        };
        let gpu_opts = EncodeOptions {
            backend: BackendMode::Gpu,
            nominal_chunk_len: 1 * 1024 * 1024,
            gpu_chunk_threshold: Some(1),
            ..Default::default()
        };

        let mut cpu_compressed = Vec::new();
        encode(&src[..], &mut cpu_compressed, &cpu_opts).unwrap();

        let mut gpu_compressed = Vec::new();
        let gpu_enc_stats = encode(&src[..], &mut gpu_compressed, &gpu_opts).unwrap();
        assert!(gpu_enc_stats.gpu_chunks >= 1);

        // CPU -> CPU, CPU -> GPU, GPU -> CPU, GPU -> GPU
        for (enc_bytes, dec_backend) in [
            (&cpu_compressed, BackendMode::Cpu),
            (&cpu_compressed, BackendMode::Gpu),
            (&gpu_compressed, BackendMode::Cpu),
            (&gpu_compressed, BackendMode::Gpu),
        ] {
            let mut decoded = Vec::new();
            let dec_stats = decode(&enc_bytes[..], &mut decoded, dec_backend, GzipLimits::default()).unwrap();
            if dec_backend == BackendMode::Gpu {
                assert!(dec_stats.gpu_chunks >= 1);
            }
            assert_eq!(sha256_hex(&decoded), expected_hash);
        }
    }

    #[test]
    fn zip_directory_unicode_empty_dir_and_zip_slip_protection() {
        let dir = temp_test_dir("zip");
        let src_dir = dir.join("src");
        let sub_unicode = src_dir.join("日本語フォルダ");
        let empty_sub = src_dir.join("empty_dir");
        fs::create_dir_all(&sub_unicode).unwrap();
        fs::create_dir_all(&empty_sub).unwrap();
        fs::write(sub_unicode.join("テスト文書.txt"), "Essential ZIP 日本語テストデータ".repeat(20)).unwrap();

        let zip_out = dir.join("archive.zip");
        pack_path(
            &src_dir,
            &zip_out,
            ArchiveFormat::Zip,
            &EncodeOptions::default(),
            None,
            |_| {},
        )
        .unwrap();

        // 既存ファイルへの上書きは必ず失敗する
        let dup = pack_path(
            &src_dir,
            &zip_out,
            ArchiveFormat::Zip,
            &EncodeOptions::default(),
            None,
            |_| {},
        );
        assert!(matches!(dup, Err(GzipError::OutputExists(_))));

        // inspect と verify
        let rep = inspect_path(&zip_out, GzipLimits::default()).unwrap();
        assert!(matches!(rep, InspectReport::Zip(_)));
        verify_path(&zip_out, BackendMode::Cpu, GzipLimits::default()).unwrap();

        // unpack と復元確認
        let unpack_dir = dir.join("out");
        unpack_path(
            &zip_out,
            &unpack_dir,
            BackendMode::Cpu,
            GzipLimits::default(),
            None,
            |_| {},
        )
        .unwrap();
        assert!(unpack_dir.join("empty_dir").is_dir());
        assert_eq!(
            fs::read_to_string(unpack_dir.join("日本語フォルダ").join("テスト文書.txt")).unwrap(),
            "Essential ZIP 日本語テストデータ".repeat(20)
        );

        // 危険パスの拒否
        assert!(zip_archive::validate_safe_zip_relative_path("../evil.txt").is_err());
        assert!(zip_archive::validate_safe_zip_relative_path("C:\\evil.txt").is_err());
        assert!(zip_archive::validate_safe_zip_relative_path("\\\\server\\share\\x").is_err());
        assert!(zip_archive::validate_safe_zip_relative_path("dir/CON.txt").is_err());
        assert!(zip_archive::validate_safe_zip_relative_path("a\0b.txt").is_err());

        let _ = fs::remove_dir_all(&dir);
    }

    #[test]
    fn multi_files_pack_single_zip_and_smart_flatten_unpack_avoids_double_nesting() {
        let dir = temp_test_dir("multi_flatten");
        let f1 = dir.join("doc1.txt");
        let f2 = dir.join("doc2.txt");
        let sub_dir = dir.join("ExtraFolder");
        fs::create_dir_all(&sub_dir).unwrap();
        fs::write(&f1, "Doc1 Content").unwrap();
        fs::write(&f2, "Doc2 Content").unwrap();
        fs::write(sub_dir.join("inner.txt"), "Inner Content").unwrap();

        // 1. 複数ファイル・フォルダを 1 つの ZIP にまとめる
        let bundle_zip = dir.join("bundle.zip");
        pack_paths(
            &[f1.clone(), f2.clone(), sub_dir.clone()],
            &bundle_zip,
            ArchiveFormat::Zip,
            &EncodeOptions::default(),
            None,
            |_| {},
        )
        .unwrap();
        assert!(bundle_zip.exists());

        // 2. 二重フォルダ構造 (Wrapper/Wrapper/payload.txt) の ZIP を展開しても二重にならず payload.txt が直下に出る
        let nested_zip = dir.join("Wrapper.zip");
        {
            let file = File::create(&nested_zip).unwrap();
            let mut zw = zip::ZipWriter::new(file);
            let opts = zip::write::SimpleFileOptions::default();
            zw.start_file("Wrapper/Wrapper/payload.txt", opts).unwrap();
            zw.write_all(b"no double nesting!").unwrap();
            zw.finish().unwrap();
        }
        let flat_out = dir.join("Wrapper");
        unpack_path(
            &nested_zip,
            &flat_out,
            BackendMode::Cpu,
            GzipLimits::default(),
            None,
            |_| {},
        )
        .unwrap();
        assert!(flat_out.join("payload.txt").is_file());
        assert!(!flat_out.join("Wrapper").exists());

        // 3. 複数アーカイブを一つのフォルダへまとめて展開
        let combined_out = dir.join("combined");
        unpack_paths(
            &[bundle_zip, nested_zip],
            &combined_out,
            BackendMode::Cpu,
            GzipLimits::default(),
            None,
            |_| {},
        )
        .unwrap();
        assert!(combined_out.join("doc1.txt").is_file());
        assert!(combined_out.join("doc2.txt").is_file());
        assert!(combined_out.join("ExtraFolder").join("inner.txt").is_file());
        assert!(combined_out.join("payload.txt").is_file());

        let _ = fs::remove_dir_all(&dir);
    }
}
