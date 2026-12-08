//! Essential Gzip Windows 11 エクスプローラー モダンコンテキストメニュー拡張 DLL。
//! `IExplorerCommand` / `IEnumExplorerCommand` COM サーバーを実装し、
//! Windows 11 右クリックメニュー第1階層（Sparse Package `desktop4:FileExplorerContextMenus`）に表示する。

use std::ffi::c_void;
use std::fs;
use std::path::{Path, PathBuf};
use std::sync::atomic::{AtomicIsize, AtomicU32, Ordering};

use windows::Win32::Foundation::{
    BOOL, CLASS_E_CLASSNOTAVAILABLE, E_INVALIDARG, E_NOINTERFACE, E_POINTER, HINSTANCE, HMODULE,
    MAX_PATH, S_FALSE, S_OK,
};
use windows::Win32::System::Com::{
    CoTaskMemAlloc, IBindCtx, IClassFactory, IClassFactory_Impl,
};
use windows::Win32::System::LibraryLoader::GetModuleFileNameW;
use windows::Win32::System::Threading::{
    CREATE_NO_WINDOW, CreateProcessW, PROCESS_INFORMATION, STARTUPINFOW,
};
use windows::Win32::UI::Shell::{
    ECF_DEFAULT, ECF_HASSUBCOMMANDS, ECS_DISABLED, ECS_ENABLED, ECS_HIDDEN, IEnumExplorerCommand,
    IEnumExplorerCommand_Impl, IExplorerCommand, IExplorerCommand_Impl, IShellItemArray,
    SIGDN_FILESYSPATH,
};
use windows::core::{GUID, HRESULT, Interface, PWSTR, implement};

const DLL_PROCESS_ATTACH: u32 = 1;

/// メインシェルコマンド CLSID: {E55E1701-6F8A-4D2B-9A3C-8D4F12A0C701}
pub const CLSID_ESSENTIAL_GZIP: GUID = GUID::from_u128(0xE55E1701_6F8A_4D2B_9A3C_8D4F12A0C701);

const GUID_PACK_CGA: GUID = GUID::from_u128(0xE55E1702_6F8A_4D2B_9A3C_8D4F12A0C701);
const GUID_PACK_ZIP: GUID = GUID::from_u128(0xE55E1703_6F8A_4D2B_9A3C_8D4F12A0C701);
const GUID_UNPACK: GUID = GUID::from_u128(0xE55E1704_6F8A_4D2B_9A3C_8D4F12A0C701);
const GUID_OPEN_APP: GUID = GUID::from_u128(0xE55E1705_6F8A_4D2B_9A3C_8D4F12A0C701);

static DLL_HMODULE: AtomicIsize = AtomicIsize::new(0);
static ACTIVE_OBJECTS: AtomicU32 = AtomicU32::new(0);
static JOB_NONCE: AtomicU32 = AtomicU32::new(1);

fn write_shell_job_file(
    action: &str,
    backend: &str,
    output_path: &Path,
    inputs: &[PathBuf],
) -> Option<PathBuf> {
    let temp = std::env::temp_dir();
    let nonce = JOB_NONCE.fetch_add(1, Ordering::Relaxed);
    let pid = std::process::id();
    let job_path = temp.join(format!("essential_gzip_job_{pid}_{nonce}.txt"));
    let mut lines = Vec::with_capacity(3 + inputs.len());
    lines.push(action.to_string());
    lines.push(backend.to_string());
    lines.push(output_path.to_string_lossy().into_owned());
    for p in inputs {
        lines.push(p.to_string_lossy().into_owned());
    }
    fs::write(&job_path, lines.join("\n")).ok()?;
    Some(job_path)
}

fn suggest_zip_output_path(paths: &[PathBuf]) -> PathBuf {
    let first = &paths[0];
    let parent = first.parent().unwrap_or_else(|| Path::new("."));
    let stem = if paths.len() == 1 {
        if first.is_dir() {
            first.file_name().and_then(|s| s.to_str()).unwrap_or("archive")
        } else {
            first.file_stem().and_then(|s| s.to_str()).unwrap_or("archive")
        }
    } else {
        parent.file_name().and_then(|s| s.to_str()).filter(|s| !s.is_empty()).unwrap_or("archive")
    };
    let candidate = parent.join(format!("{stem}.zip"));
    make_unique_path(&candidate, None)
}

fn suggest_unpack_output_path(paths: &[PathBuf]) -> PathBuf {
    let first = &paths[0];
    let parent = first.parent().unwrap_or_else(|| Path::new("."));
    if paths.len() == 1 {
        let is_cga = first
            .extension()
            .and_then(|e| e.to_str())
            .map(|e| e.eq_ignore_ascii_case("cga"))
            .unwrap_or(false);
        let raw_name = first.file_name().and_then(|s| s.to_str()).unwrap_or("restored");
        if is_cga {
            let stripped = raw_name
                .strip_suffix(".cga")
                .or_else(|| raw_name.strip_suffix(".CGA"))
                .filter(|s| !s.is_empty())
                .unwrap_or("restored");
            return make_unique_path(&parent.join(stripped), None);
        }
        let stem = first.file_stem().and_then(|s| s.to_str()).filter(|s| !s.is_empty()).unwrap_or("restored");
        return make_unique_path(&parent.join(stem), None);
    }

    let dir_stem = parent
        .file_name()
        .and_then(|s| s.to_str())
        .filter(|s| !s.is_empty())
        .map(|s| format!("{s}_展開"))
        .unwrap_or_else(|| "まとめ展開".into());
    make_unique_path(&parent.join(dir_stem), None)
}

#[derive(Clone, Copy)]
enum SubAction {
    PackCga,
    PackZip,
    Unpack,
    OpenApp,
}

fn to_co_task_pwstr(text: &str) -> windows::core::Result<PWSTR> {
    let mut wide: Vec<u16> = text.encode_utf16().collect();
    wide.push(0);
    let bytes = wide.len() * std::mem::size_of::<u16>();
    let ptr = unsafe { CoTaskMemAlloc(bytes) as *mut u16 };
    if ptr.is_null() {
        return Err(windows::core::Error::from_hresult(E_POINTER));
    }
    unsafe {
        std::ptr::copy_nonoverlapping(wide.as_ptr(), ptr, wide.len());
    }
    Ok(PWSTR(ptr))
}

fn get_module_dir() -> Option<PathBuf> {
    let raw = DLL_HMODULE.load(Ordering::Relaxed);
    if raw == 0 {
        return None;
    }
    let hmod = HMODULE(raw as *mut c_void);
    let mut buf = vec![0u16; MAX_PATH as usize * 4];
    let len = unsafe { GetModuleFileNameW(hmod, &mut buf) } as usize;
    if len == 0 {
        return None;
    }
    let path_str = String::from_utf16_lossy(&buf[..len]);
    PathBuf::from(path_str).parent().map(|p| p.to_path_buf())
}

/// %LocalAppData%\Essential\prefs\appearance.json からオリジナル Gzip の ON/OFF 設定を読む。
fn is_original_gzip_enabled() -> bool {
    let Ok(local_app) = std::env::var("LOCALAPPDATA") else {
        return true;
    };
    let pref = PathBuf::from(local_app)
        .join("Essential")
        .join("prefs")
        .join("appearance.json");
    let Ok(content) = fs::read_to_string(pref) else {
        return true;
    };
    // JSON の "original_gzip_enabled": false を軽量検査（既定 true）
    if let Some(idx) = content.find("\"original_gzip_enabled\"") {
        let rest = &content[idx..];
        if let Some(colon) = rest.find(':') {
            let after = rest[colon + 1..].trim_start();
            if after.starts_with("false") {
                return false;
            }
        }
    }
    true
}

fn resolve_icon_location() -> Option<String> {
    let dir = get_module_dir()?;
    let ico = dir.join("Assets").join("icons").join("essential.ico");
    if ico.exists() {
        return Some(format!("{},0", ico.display()));
    }
    let exe = dir.join("Essential.exe");
    if exe.exists() {
        return Some(format!("{},0", exe.display()));
    }
    None
}

fn collect_shell_paths(items_opt: Option<&IShellItemArray>) -> Vec<PathBuf> {
    let Some(items) = items_opt else {
        return Vec::new();
    };
    let Ok(count) = (unsafe { items.GetCount() }) else {
        return Vec::new();
    };
    let mut paths = Vec::with_capacity(count as usize);
    for i in 0..count {
        let Ok(item) = (unsafe { items.GetItemAt(i) }) else {
            continue;
        };
        let Ok(pw) = (unsafe { item.GetDisplayName(SIGDN_FILESYSPATH) }) else {
            continue;
        };
        if !pw.is_null() {
            let s = unsafe { pw.to_string() }.unwrap_or_default();
            unsafe { windows::Win32::System::Com::CoTaskMemFree(Some(pw.as_ptr() as *const c_void)) };
            if !s.is_empty() {
                paths.push(PathBuf::from(s));
            }
        }
    }
    paths
}

fn is_archive_path(path: &Path) -> bool {
    path.extension()
        .and_then(|e| e.to_str())
        .map(|ext| ext.eq_ignore_ascii_case("cga") || ext.eq_ignore_ascii_case("zip"))
        .unwrap_or(false)
}

fn make_unique_path(base: &Path, add_ext: Option<&str>) -> PathBuf {
    let candidate = if let Some(ext) = add_ext {
        let mut os = base.as_os_str().to_os_string();
        os.push(ext);
        PathBuf::from(os)
    } else {
        base.to_path_buf()
    };
    if !candidate.exists() {
        return candidate;
    }
    let parent = candidate.parent().unwrap_or_else(|| Path::new("."));
    let stem = candidate.file_stem().and_then(|s| s.to_str()).unwrap_or("output");
    let ext = candidate.extension().and_then(|s| s.to_str());
    for i in 1..1000 {
        let name = if let Some(e) = ext {
            format!("{stem} ({i}).{e}")
        } else {
            format!("{stem} ({i})")
        };
        let next = parent.join(name);
        if !next.exists() {
            return next;
        }
    }
    candidate
}

fn spawn_detached(exe: &Path, args: &[String], hide_window: bool) {
    let mut cmdline = format!("\"{}\"", exe.display());
    for arg in args {
        cmdline.push(' ');
        if arg.contains(' ') || arg.contains('\t') {
            cmdline.push('"');
            cmdline.push_str(&arg.replace('"', "\\\""));
            cmdline.push('"');
        } else {
            cmdline.push_str(arg);
        }
    }
    let mut wide: Vec<u16> = cmdline.encode_utf16().collect();
    wide.push(0);

    let mut si = STARTUPINFOW::default();
    si.cb = std::mem::size_of::<STARTUPINFOW>() as u32;
    let mut pi = PROCESS_INFORMATION::default();
    let flags = if hide_window { CREATE_NO_WINDOW } else { Default::default() };

    let ok = unsafe {
        CreateProcessW(
            None,
            PWSTR(wide.as_mut_ptr()),
            None,
            None,
            false,
            flags,
            None,
            None,
            &si,
            &mut pi,
        )
    };
    if ok.is_ok() {
        unsafe {
            let _ = windows::Win32::Foundation::CloseHandle(pi.hProcess);
            let _ = windows::Win32::Foundation::CloseHandle(pi.hThread);
        }
    }
}

#[implement(IExplorerCommand)]
struct EssentialGzipRootCommand;

impl EssentialGzipRootCommand {
    fn new() -> Self {
        ACTIVE_OBJECTS.fetch_add(1, Ordering::Relaxed);
        Self
    }
}

impl Drop for EssentialGzipRootCommand {
    fn drop(&mut self) {
        ACTIVE_OBJECTS.fetch_sub(1, Ordering::Relaxed);
    }
}

impl IExplorerCommand_Impl for EssentialGzipRootCommand_Impl {
    fn GetTitle(&self, _psiitemarray: Option<&IShellItemArray>) -> windows::core::Result<PWSTR> {
        to_co_task_pwstr("Essential Gzip")
    }

    fn GetIcon(&self, _psiitemarray: Option<&IShellItemArray>) -> windows::core::Result<PWSTR> {
        match resolve_icon_location() {
            Some(loc) => to_co_task_pwstr(&loc),
            None => Err(windows::core::Error::from_hresult(E_NOINTERFACE)),
        }
    }

    fn GetToolTip(&self, _psiitemarray: Option<&IShellItemArray>) -> windows::core::Result<PWSTR> {
        to_co_task_pwstr("GPU協調による超高速圧縮・展開 (CGA1 / ZIP)")
    }

    fn GetCanonicalName(&self) -> windows::core::Result<GUID> {
        Ok(CLSID_ESSENTIAL_GZIP)
    }

    fn GetState(
        &self,
        psiitemarray: Option<&IShellItemArray>,
        _foktobeslow: BOOL,
    ) -> windows::core::Result<u32> {
        let paths = collect_shell_paths(psiitemarray);
        if paths.is_empty() {
            Ok(ECS_HIDDEN.0 as u32)
        } else {
            Ok(ECS_ENABLED.0 as u32)
        }
    }

    fn Invoke(
        &self,
        _psiitemarray: Option<&IShellItemArray>,
        _pbc: Option<&IBindCtx>,
    ) -> windows::core::Result<()> {
        Ok(())
    }

    fn GetFlags(&self) -> windows::core::Result<u32> {
        Ok(ECF_HASSUBCOMMANDS.0 as u32)
    }

    fn EnumSubCommands(&self) -> windows::core::Result<IEnumExplorerCommand> {
        let cmds: Vec<IExplorerCommand> = vec![
            EssentialGzipSubCommand::new(SubAction::PackCga).into(),
            EssentialGzipSubCommand::new(SubAction::PackZip).into(),
            EssentialGzipSubCommand::new(SubAction::Unpack).into(),
            EssentialGzipSubCommand::new(SubAction::OpenApp).into(),
        ];
        Ok(SubCommandEnum::new(cmds).into())
    }
}

#[implement(IExplorerCommand)]
struct EssentialGzipSubCommand {
    action: SubAction,
}

impl EssentialGzipSubCommand {
    fn new(action: SubAction) -> Self {
        ACTIVE_OBJECTS.fetch_add(1, Ordering::Relaxed);
        Self { action }
    }
}

impl Drop for EssentialGzipSubCommand {
    fn drop(&mut self) {
        ACTIVE_OBJECTS.fetch_sub(1, Ordering::Relaxed);
    }
}

impl IExplorerCommand_Impl for EssentialGzipSubCommand_Impl {
    fn GetTitle(&self, _psiitemarray: Option<&IShellItemArray>) -> windows::core::Result<PWSTR> {
        let gpu_on = is_original_gzip_enabled();
        let label = match self.action {
            SubAction::PackCga => {
                if gpu_on {
                    "超高速圧縮 (.cga · GPU協調)"
                } else {
                    "圧縮 (.cga · CPUモード)"
                }
            }
            SubAction::PackZip => "1つの ZIP に圧縮 (.zip)",
            SubAction::Unpack => "まとめて展開 / 復元",
            SubAction::OpenApp => "Essential Gzip で開く",
        };
        to_co_task_pwstr(label)
    }

    fn GetIcon(&self, _psiitemarray: Option<&IShellItemArray>) -> windows::core::Result<PWSTR> {
        match resolve_icon_location() {
            Some(loc) => to_co_task_pwstr(&loc),
            None => Err(windows::core::Error::from_hresult(E_NOINTERFACE)),
        }
    }

    fn GetToolTip(&self, _psiitemarray: Option<&IShellItemArray>) -> windows::core::Result<PWSTR> {
        let tip = match self.action {
            SubAction::PackCga => "CGA1 独自形式へ圧縮します",
            SubAction::PackZip => "標準 ZIP (Deflate / ZIP64) へ圧縮します",
            SubAction::Unpack => "CGA1 / ZIP アーカイブを安全に展開します",
            SubAction::OpenApp => "Essential の Gzip スタジオで開きます",
        };
        to_co_task_pwstr(tip)
    }

    fn GetCanonicalName(&self) -> windows::core::Result<GUID> {
        Ok(match self.action {
            SubAction::PackCga => GUID_PACK_CGA,
            SubAction::PackZip => GUID_PACK_ZIP,
            SubAction::Unpack => GUID_UNPACK,
            SubAction::OpenApp => GUID_OPEN_APP,
        })
    }

    fn GetState(
        &self,
        psiitemarray: Option<&IShellItemArray>,
        _foktobeslow: BOOL,
    ) -> windows::core::Result<u32> {
        let paths = collect_shell_paths(psiitemarray);
        if paths.is_empty() {
            return Ok(ECS_DISABLED.0 as u32);
        }
        let state = match self.action {
            SubAction::PackCga => {
                if paths.iter().all(|p| p.is_file()) {
                    ECS_ENABLED.0 as u32
                } else {
                    ECS_DISABLED.0 as u32
                }
            }
            SubAction::PackZip | SubAction::OpenApp => ECS_ENABLED.0 as u32,
            SubAction::Unpack => {
                if paths.iter().any(|p| p.is_file() && is_archive_path(p)) {
                    ECS_ENABLED.0 as u32
                } else {
                    ECS_HIDDEN.0 as u32
                }
            }
        };
        Ok(state)
    }

    fn Invoke(
        &self,
        psiitemarray: Option<&IShellItemArray>,
        _pbc: Option<&IBindCtx>,
    ) -> windows::core::Result<()> {
        let paths = collect_shell_paths(psiitemarray);
        if paths.is_empty() {
            return Ok(());
        }
        let Some(dir) = get_module_dir() else {
            return Ok(());
        };
        let app = dir.join("Essential.exe");
        if !app.exists() {
            return Ok(());
        }
        let backend = if is_original_gzip_enabled() { "auto" } else { "cpu" };

        match self.action {
            SubAction::PackCga => {
                let files: Vec<PathBuf> = paths.into_iter().filter(|x| x.is_file()).collect();
                if files.is_empty() {
                    return Ok(());
                }
                let out = make_unique_path(&files[0], Some(".cga"));
                if let Some(job) = write_shell_job_file("pack-cga", backend, &out, &files) {
                    spawn_detached(&app, &["--gzip-job".into(), job.to_string_lossy().into_owned()], false);
                }
            }
            SubAction::PackZip => {
                let out = suggest_zip_output_path(&paths);
                if let Some(job) = write_shell_job_file("pack-zip", backend, &out, &paths) {
                    spawn_detached(&app, &["--gzip-job".into(), job.to_string_lossy().into_owned()], false);
                }
            }
            SubAction::Unpack => {
                let archives: Vec<PathBuf> = paths
                    .into_iter()
                    .filter(|x| x.is_file() && is_archive_path(x))
                    .collect();
                if archives.is_empty() {
                    return Ok(());
                }
                let out = suggest_unpack_output_path(&archives);
                if let Some(job) = write_shell_job_file("unpack", backend, &out, &archives) {
                    spawn_detached(&app, &["--gzip-job".into(), job.to_string_lossy().into_owned()], false);
                }
            }
            SubAction::OpenApp => {
                if let Some(job) = write_shell_job_file("open", backend, Path::new(""), &paths) {
                    spawn_detached(&app, &["--gzip-job".into(), job.to_string_lossy().into_owned()], false);
                }
            }
        }
        Ok(())
    }

    fn GetFlags(&self) -> windows::core::Result<u32> {
        Ok(ECF_DEFAULT.0 as u32)
    }

    fn EnumSubCommands(&self) -> windows::core::Result<IEnumExplorerCommand> {
        Err(windows::core::Error::from_hresult(E_NOINTERFACE))
    }
}

#[implement(IEnumExplorerCommand)]
struct SubCommandEnum {
    commands: Vec<IExplorerCommand>,
    cursor: AtomicU32,
}

impl SubCommandEnum {
    fn new(commands: Vec<IExplorerCommand>) -> Self {
        ACTIVE_OBJECTS.fetch_add(1, Ordering::Relaxed);
        Self {
            commands,
            cursor: AtomicU32::new(0),
        }
    }
}

impl Drop for SubCommandEnum {
    fn drop(&mut self) {
        ACTIVE_OBJECTS.fetch_sub(1, Ordering::Relaxed);
    }
}

impl IEnumExplorerCommand_Impl for SubCommandEnum_Impl {
    fn Next(
        &self,
        celt: u32,
        puco: *mut Option<IExplorerCommand>,
        pceltfetched: *mut u32,
    ) -> HRESULT {
        if puco.is_null() {
            return E_POINTER;
        }
        let mut fetched = 0u32;
        let cur = self.cursor.load(Ordering::Relaxed) as usize;
        let len = self.commands.len();
        let take = (celt as usize).min(len.saturating_sub(cur));

        for i in 0..take {
            unsafe {
                std::ptr::write(puco.add(i), Some(self.commands[cur + i].clone()));
            }
            fetched += 1;
        }
        self.cursor.store((cur + take) as u32, Ordering::Relaxed);
        if !pceltfetched.is_null() {
            unsafe {
                *pceltfetched = fetched;
            }
        }
        if fetched == celt { S_OK } else { S_FALSE }
    }

    fn Skip(&self, celt: u32) -> windows::core::Result<()> {
        let cur = self.cursor.load(Ordering::Relaxed) as usize;
        let next = (cur + celt as usize).min(self.commands.len());
        self.cursor.store(next as u32, Ordering::Relaxed);
        if cur + celt as usize <= self.commands.len() {
            Ok(())
        } else {
            Err(windows::core::Error::from_hresult(S_FALSE))
        }
    }

    fn Reset(&self) -> windows::core::Result<()> {
        self.cursor.store(0, Ordering::Relaxed);
        Ok(())
    }

    fn Clone(&self) -> windows::core::Result<IEnumExplorerCommand> {
        let cloned = SubCommandEnum {
            commands: self.commands.clone(),
            cursor: AtomicU32::new(self.cursor.load(Ordering::Relaxed)),
        };
        ACTIVE_OBJECTS.fetch_add(1, Ordering::Relaxed);
        Ok(cloned.into())
    }
}

#[implement(IClassFactory)]
struct EssentialGzipClassFactory;

impl EssentialGzipClassFactory {
    fn new() -> Self {
        ACTIVE_OBJECTS.fetch_add(1, Ordering::Relaxed);
        Self
    }
}

impl Drop for EssentialGzipClassFactory {
    fn drop(&mut self) {
        ACTIVE_OBJECTS.fetch_sub(1, Ordering::Relaxed);
    }
}

impl IClassFactory_Impl for EssentialGzipClassFactory_Impl {
    fn CreateInstance(
        &self,
        punkouter: Option<&windows::core::IUnknown>,
        riid: *const GUID,
        ppvobject: *mut *mut c_void,
    ) -> windows::core::Result<()> {
        if punkouter.is_some() {
            return Err(windows::core::Error::from_hresult(windows::Win32::Foundation::CLASS_E_NOAGGREGATION));
        }
        if riid.is_null() || ppvobject.is_null() {
            return Err(windows::core::Error::from_hresult(E_POINTER));
        }
        let cmd: IExplorerCommand = EssentialGzipRootCommand::new().into();
        let hr = unsafe { cmd.query(&*riid, ppvobject) };
        if hr.is_ok() {
            Ok(())
        } else {
            Err(windows::core::Error::from_hresult(hr))
        }
    }

    fn LockServer(&self, flock: BOOL) -> windows::core::Result<()> {
        if flock.as_bool() {
            ACTIVE_OBJECTS.fetch_add(1, Ordering::Relaxed);
        } else {
            ACTIVE_OBJECTS.fetch_sub(1, Ordering::Relaxed);
        }
        Ok(())
    }
}

#[unsafe(no_mangle)]
pub extern "system" fn DllMain(
    hinst_dll: HINSTANCE,
    fdw_reason: u32,
    _lpv_reserved: *const c_void,
) -> BOOL {
    if fdw_reason == DLL_PROCESS_ATTACH {
        DLL_HMODULE.store(hinst_dll.0 as isize, Ordering::Relaxed);
    }
    BOOL(1)
}

#[unsafe(no_mangle)]
pub extern "system" fn DllGetClassObject(
    rclsid: *const GUID,
    riid: *const GUID,
    ppv: *mut *mut c_void,
) -> HRESULT {
    if rclsid.is_null() || riid.is_null() || ppv.is_null() {
        return E_INVALIDARG;
    }
    unsafe {
        if *rclsid != CLSID_ESSENTIAL_GZIP {
            return CLASS_E_CLASSNOTAVAILABLE;
        }
        let factory: IClassFactory = EssentialGzipClassFactory::new().into();
        factory.query(&*riid, ppv)
    }
}

#[unsafe(no_mangle)]
pub extern "system" fn DllCanUnloadNow() -> HRESULT {
    if ACTIVE_OBJECTS.load(Ordering::Relaxed) == 0 {
        S_OK
    } else {
        S_FALSE
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use windows::Win32::System::Com::CoTaskMemFree;

    #[test]
    fn com_factory_creates_root_explorer_command_with_four_subcommands() {
        let mut factory_ptr: *mut c_void = std::ptr::null_mut();
        let hr = DllGetClassObject(&CLSID_ESSENTIAL_GZIP, &IClassFactory::IID, &mut factory_ptr);
        assert_eq!(hr, S_OK);
        let factory = unsafe { IClassFactory::from_raw(factory_ptr) };

        let root_cmd: IExplorerCommand = unsafe { factory.CreateInstance(None) }.unwrap();
        let title_pw = unsafe { root_cmd.GetTitle(None) }.unwrap();
        let title = unsafe { title_pw.to_string() }.unwrap();
        unsafe { CoTaskMemFree(Some(title_pw.as_ptr() as *const c_void)) };
        assert_eq!(title, "Essential Gzip");

        let flags = unsafe { root_cmd.GetFlags() }.unwrap();
        assert_eq!(flags, ECF_HASSUBCOMMANDS.0 as u32);

        let enum_cmds = unsafe { root_cmd.EnumSubCommands() }.unwrap();
        let mut fetched = 0u32;
        let mut slots: [Option<IExplorerCommand>; 4] = [None, None, None, None];
        let next_hr = unsafe { enum_cmds.Next(&mut slots, Some(&mut fetched)) };
        assert_eq!(next_hr, S_OK);
        assert_eq!(fetched, 4);

        let sub_titles: Vec<String> = slots
            .iter()
            .map(|c| {
                let cmd = c.as_ref().unwrap();
                let pw = unsafe { cmd.GetTitle(None) }.unwrap();
                let s = unsafe { pw.to_string() }.unwrap();
                unsafe { CoTaskMemFree(Some(pw.as_ptr() as *const c_void)) };
                s
            })
            .collect();
        assert!(sub_titles[0].contains(".cga"));
        assert!(sub_titles[1].contains(".zip"));
        assert!(sub_titles[2].contains("展開"));
        assert!(sub_titles[3].contains("開く"));
    }
}
