use hub::core::*;
use sha2::{Digest, Sha256};
use std::{
    fs,
    io::Read,
    os::windows::process::CommandExt,
    path::{Path, PathBuf},
    process::{Child, Command, Stdio},
    time::Duration,
};
const MAX: u64 = 32 * 1024 * 1024;
include!(concat!(env!("OUT_DIR"), "/embedded_catalog.rs"));

pub fn built_in(id: &str) -> bool {
    embedded(id).is_some()
}
pub fn size(id: &str) -> String {
    let bytes = include_str!(env!("STOOLS_PACKAGE_SIZES"))
        .lines()
        .filter_map(|line| line.split_once(' '))
        .find(|x| x.0 == id)
        .and_then(|(_, n)| n.parse::<u64>().ok())
        .unwrap_or_default();
    let bytes = bytes + crate::storage::extra_size(id);
    compact_size(bytes)
}

fn compact_size(bytes: u64) -> String {
    const MIB: u64 = 1 << 20;
    if bytes < MIB {
        format!("{} КиБ", bytes.div_ceil(1024))
    } else {
        let mib = bytes as f64 / MIB as f64;
        let digits = if mib >= 100.0 {
            0
        } else if mib >= 10.0 {
            1
        } else {
            2
        };
        format!("{mib:.digits$} МиБ").replace('.', ",")
    }
}

#[test]
fn catalog_sizes_fit_four_columns() {
    assert_eq!(compact_size(54_989_293), "52,4 МиБ");
    assert_eq!(compact_size(121_361_804), "116 МиБ");
    for id in CATALOG {
        let label = size(id.0);
        assert!(label.chars().count() <= 8, "{label}");
        assert!(!label.starts_with("0 "));
    }
}
fn decompress(packed: &[u8]) -> Result<Vec<u8>, String> {
    let mut bytes = Vec::new();
    flate2::read::GzDecoder::new(packed)
        .take(MAX + 1)
        .read_to_end(&mut bytes)
        .map_err(|_| "Повреждён сжатый модуль".to_owned())?;
    if bytes.len() as u64 > MAX {
        return Err("Превышен размер пакета".into());
    }
    Ok(bytes)
}
fn read_archive(path: &Path) -> Result<Vec<u8>, String> {
    let mut packed = Vec::new();
    fs::File::open(path)
        .map_err(|e| e.to_string())?
        .take(MAX + 1)
        .read_to_end(&mut packed)
        .map_err(|e| e.to_string())?;
    if packed.len() as u64 > MAX {
        return Err("Превышен размер архива".into());
    }
    Ok(packed)
}

const MANIFEST: &str = include_str!(env!("STOOLS_PACKAGE_HASHES"));
pub fn root() -> PathBuf {
    PathBuf::from(std::env::var_os("LOCALAPPDATA").expect("LOCALAPPDATA")).join("sTools")
}
pub fn prepare_root() -> std::io::Result<()> {
    let dir = root();
    let old = dir.with_file_name("OrbitHub");
    if !dir.try_exists()? && old.is_dir() {
        fs::rename(old, &dir)?;
    }
    fs::create_dir_all(&dir)?;
    let legacy = dir.join("orbit-v2.db");
    if legacy.is_file() && !dir.join("sTools.db").try_exists()? {
        fs::rename(legacy, dir.join("sTools.db"))?;
    }
    Ok(())
}
pub fn module(id: &str) -> PathBuf {
    root()
        .join(concat!("v", env!("CARGO_PKG_VERSION")))
        .join(format!("{id}.exe"))
}
pub fn expected(id: &str) -> Option<&'static str> {
    if !available(id) {
        return None;
    }
    MANIFEST.lines().find_map(|s| {
        let (digest, name) = s.split_once("  ")?;
        (name == format!("{id}.exe")).then_some(digest)
    })
}
fn verify(path: &Path, id: &str) -> Result<(), String> {
    let hash = expected(id).ok_or("Модуль недоступен")?;
    let data = fs::read(path).map_err(|e| e.to_string())?;
    if format!("{:x}", Sha256::digest(data)) != hash {
        return Err(format!("Не совпадает SHA-256 · {id}"));
    }
    Ok(())
}
pub fn installed(id: &str) -> bool {
    expected(id).is_some()
        && (built_in(id) || module(id).is_file() && crate::storage::ready(id))
}
pub fn install(id: &str) -> Result<(), String> {
    expected(id).ok_or("Нет пакета")?;
    let dest = module(id);
    if verify(&dest, id).is_ok() {
        return Ok(());
    }
    fs::create_dir_all(dest.parent().unwrap()).map_err(|e| e.to_string())?;
    let tmp = dest.with_extension(format!("{}.part", std::process::id()));
    let archive = tmp.with_extension("gz");
    let result = (|| {
        let file = format!("{id}.exe.gz");
        let bundled = std::env::current_exe()
            .map_err(|e| e.to_string())?
            .with_file_name("catalog-packages")
            .join(&file);
        let packed = if let Some(bytes) = embedded(id) {
            bytes.to_vec()
        } else if bundled.try_exists().map_err(|e| e.to_string())? {
            read_archive(&bundled)?
        } else {
            // A staged package set has its own hashes and must never fall
            // through to the published branch for the same app version.
            if option_env!("STOOLS_CATALOG_MANIFEST_DIR").is_some() {
                return Err(format!(
                    "Нет {file}. Распакуйте папку catalog-packages из архива этой сборки."
                ));
            }
            let curl = PathBuf::from(std::env::var_os("SystemRoot").ok_or("Нет Windows")?)
                .join("System32/curl.exe");
            let url = format!(
                "https://raw.githubusercontent.com/vnenapravo7-source/Orbit/packages-{}/{file}",
                env!("CARGO_PKG_VERSION")
            );
            if !Command::new(curl)
                .creation_flags(0x08000000)
                .args([
                    "-q",
                    "--proto",
                    "=https",
                    "--proto-redir",
                    "=https",
                    "-fsSL",
                    "--retry",
                    "2",
                    "--retry-max-time",
                    "35",
                    "--connect-timeout",
                    "10",
                    "--max-time",
                    "40",
                    "--max-filesize",
                    "33554432",
                    &url,
                    "-o",
                ])
                .arg(&archive)
                .status()
                .map_err(|e| e.to_string())?
                .success()
            {
                return Err(format!("Нет доступа к {file} на GitHub. Проверьте сеть."));
            }
            read_archive(&archive)?
        };
        let raw = decompress(&packed)?;
        if format!("{:x}", Sha256::digest(&raw)) != expected(id).unwrap() {
            return Err(format!("Не совпадает SHA-256 · {id}"));
        }
        fs::write(&tmp, raw).map_err(|e| e.to_string())?;
        verify(&tmp, id)?;
        fs::rename(&tmp, &dest).map_err(|e| e.to_string())
    })();
    if archive.exists() {
        let _ = fs::remove_file(archive);
    }
    if result.is_err() && tmp.exists() {
        let _ = fs::remove_file(tmp);
    }
    result
}
/// Download catalog adapters and any assets required at installation.
pub fn install_from_catalog(id: &str) -> Result<(), String> {
    if built_in(id) {
        return prepare_embedded(id);
    }
    let was_installed = module(id).is_file();
    install(id)?;
    if let Err(e) = preload(id) {
        // A launcher without its requested payload is not a successful first
        // install. Keep pre-existing launchers and all user configuration.
        if !was_installed && verify(&module(id), id).is_ok() {
            if let Err(why) = fs::remove_file(module(id)) {
                return Err(format!("{e}. Не удалось удалить неполный пакет: {why}"));
            }
        }
        return Err(e);
    }
    Ok(())
}
fn prepare_embedded(id: &str) -> Result<(), String> {
    install(id)?;
    materialize_assets(id)
}

fn materialize_assets(id: &str) -> Result<(), String> {
    for &(_, name, hash, bytes) in EMBEDDED_ASSETS.iter().filter(|entry| entry.0 == id) {
        crate::storage::materialize(name, hash, bytes)?;
    }
    Ok(())
}
fn preload(id: &str) -> Result<(), String> {
    if id == "camera" || crate::storage::bundled_program(id) {
        let result = command(id)?
            .arg(std::process::id().to_string())
            .arg("--download")
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::piped())
            .output()
            .map_err(|e| e.to_string())?;
        if !result.status.success() {
            let detail = String::from_utf8_lossy(&result.stderr)
                .trim()
                .chars()
                .take(200)
                .collect::<String>();
            return Err(if detail.is_empty() {
                format!("Не удалось получить файлы {id}")
            } else {
                detail
            });
        }
    }
    Ok(())
}
pub fn command(id: &str) -> Result<Command, String> {
    let path = module(id);
    match verify(&path, id) {
        Err(_) if built_in(id) => install(id)?,
        result => result?,
    }
    materialize_assets(id)?;
    let mut cmd = Command::new(path);
    cmd.creation_flags(0x08000000).current_dir(root());
    Ok(cmd)
}
pub fn accepts_actions(id: &str) -> bool {
    matches!(
        id,
        "capture" | "studio" | "clicker" | "voice" | "timer" | "home"
    )
}
// The first byte carries live theme flags. The rest holds the immutable
// fonts already bundled in the main EXE, shared with managed modules.
const MODULE_FONTS: &[&[u8]] = &[
    include_bytes!("../assets/fonts/sToolsRoboto-Regular.ttf"),
    include_bytes!("../assets/fonts/sToolsMatrix-Medium.ttf"),
];
struct ThemeMap {
    name: String,
    _handle: std::os::windows::io::OwnedHandle,
    view: windows::Win32::System::Memory::MEMORY_MAPPED_VIEW_ADDRESS,
}

impl ThemeMap {
    fn new() -> windows::core::Result<Self> {
        use std::os::windows::io::{FromRawHandle, OwnedHandle};
        use windows::{
            core::HSTRING,
            Win32::{
                Foundation::INVALID_HANDLE_VALUE,
                System::{
                    Com::CoCreateGuid,
                    Memory::{CreateFileMappingW, MapViewOfFile, FILE_MAP_WRITE, PAGE_READWRITE},
                },
            },
        };
        let name = format!(
            r"Local\sTools.theme.{:032x}",
            unsafe { CoCreateGuid()? }.to_u128()
        );
        let size = 1 + MODULE_FONTS.iter().map(|font| font.len()).sum::<usize>();
        let handle = unsafe {
            CreateFileMappingW(
                INVALID_HANDLE_VALUE,
                None,
                PAGE_READWRITE,
                0,
                size as u32,
                &HSTRING::from(name.as_str()),
            )?
        };
        let owner = unsafe { OwnedHandle::from_raw_handle(handle.0) };
        let view = unsafe { MapViewOfFile(handle, FILE_MAP_WRITE, 0, 0, size) };
        if view.Value.is_null() {
            return Err(windows::core::Error::from_win32());
        }
        let mut offset = 1;
        for font in MODULE_FONTS {
            unsafe {
                std::ptr::copy_nonoverlapping(
                    font.as_ptr(),
                    view.Value.cast::<u8>().add(offset),
                    font.len(),
                );
            }
            offset += font.len();
        }
        Ok(Self {
            name,
            _handle: owner,
            view,
        })
    }
}
impl Drop for ThemeMap {
    fn drop(&mut self) {
        unsafe {
            let _ = windows::Win32::System::Memory::UnmapViewOfFile(self.view);
        }
    }
}

pub struct LiveTheme {
    map: Option<ThemeMap>,
    value: std::cell::Cell<u8>,
}
impl LiveTheme {
    pub fn new() -> Self {
        let map = ThemeMap::new()
            .map_err(|e| eprintln!("Синхронизация оформления: {e}"))
            .ok();
        Self {
            map,
            value: std::cell::Cell::new(0),
        }
    }
    pub fn publish(&self, dark: bool, mint: bool, matrix: bool) {
        let value = 0xa0 | dark as u8 | ((mint as u8) << 1) | ((matrix as u8) << 2);
        self.value.set(value);
        if let Some(map) = &self.map {
            unsafe {
                map.view.Value.cast::<u8>().write_volatile(value);
            }
        }
    }
}

#[test]
fn live_theme_flags() {
    let theme = LiveTheme::new();
    for bits in 0..8 {
        theme.publish(bits & 1 != 0, bits & 2 != 0, bits & 4 != 0);
        let view = theme.map.as_ref().unwrap().view;
        assert_eq!(
            unsafe { view.Value.cast::<u8>().read_volatile() },
            0xa0 | bits
        );
    }
}

pub fn start(
    id: &str,
    theme: &LiveTheme,
    limit: i32,
    audio: bool,
    keys: &str,
    replace_shell: bool,
) -> Result<Child, String> {
    let mut cmd = command(id)?;
    let bits = theme.value.get();
    let dark = bits & 1 != 0;
    let mint = bits & 2 != 0;
    cmd.env_remove("STOOLS_THEME_MAP");
    if id != "audio" {
        if let Some(map) = &theme.map {
            cmd.env("STOOLS_THEME_MAP", &map.name);
        }
        cmd.env(
            "STOOLS_FONT",
            if bits & 4 != 0 { "matrix" } else { "roboto" },
        );
    }
    cmd.env("STOOLS_KEYS", keys);
    cmd.env("STOOLS_STYLE", if mint { "mint" } else { "classic" });
    cmd.env_remove("STOOLS_QUICK")
        .env_remove("STOOLS_HOME_QUICK")
        .env_remove("STOOLS_CAMERA_QUICK");
    if id == "camera" {
        cmd.env("STOOLS_CAMERA_QUICK", "1")
            .stdin(Stdio::piped())
            .stdout(Stdio::piped());
    } else if accepts_actions(id) {
        cmd.env("STOOLS_QUICK", "1").stdin(Stdio::piped());
        if id == "home" {
            cmd.env("STOOLS_HOME_QUICK", "1").stdout(Stdio::piped());
        }
    }
    if matches!(id, "radial" | "history" | "voice" | "clicker" | "weather") { cmd.stdout(Stdio::piped()); }
    if id == "desktop" {
        cmd.env(
            "STOOLS_SMOOTH_MODE",
            if replace_shell { "full" } else { "try" },
        );
    }
    if id == "audio" {
        cmd.arg(
            serde_json::to_string(&Request {
                action: "guard".into(),
                key: String::new(),
                value: limit,
            })
            .unwrap(),
        )
        .stdin(Stdio::piped());
    } else {
        let error = fs::File::create(startup_error_path(id)).map_err(|e| e.to_string())?;
        cmd.stderr(error);
        cmd.env_remove("ORBIT_AUDIO")
            .env_remove("ORBIT_AUDIO_SHA256");
        if id == "voice" && audio {
            cmd.env("ORBIT_AUDIO", module("audio")).env(
                "ORBIT_AUDIO_SHA256",
                expected("audio").ok_or("Нет модуля звука")?,
            );
        }
        cmd.arg(std::process::id().to_string())
            .arg(if dark { "dark" } else { "light" });
    }
    cmd.spawn().map_err(|e| e.to_string())
}
fn startup_error_path(id: &str) -> PathBuf {
    module(id).with_extension("startup.txt")
}
pub fn exit_reason(id: &str, status: std::process::ExitStatus) -> String {
    let details = fs::File::open(startup_error_path(id)).ok().and_then(|f| {
        let mut bytes = vec![];
        f.take(4096).read_to_end(&mut bytes).ok()?;
        String::from_utf8_lossy(&bytes)
            .lines()
            .find(|line| !line.trim().is_empty())
            .map(|line| line.chars().take(240).collect::<String>())
    });
    if status.success() {
        let name = CATALOG.iter().find(|m| m.0 == id).map_or(id, |m| m.1);
        return format!("{name} · выключено");
    }
    let code = status.code().unwrap_or(-1) as u32;
    if let Some(details) = details {
        return format!("{id} · {details}");
    }
    match code {
        0x80131700 | 0x80008096 | 0xc0000135 => {
            format!("{id} · Windows не загрузила среду выполнения (0x{code:08X}).")
        }
        _ => format!("{id} · процесс завершился с кодом 0x{code:08X}."),
    }
}
pub fn update_camera_keys(pid: u32, keys: &str) -> Result<(), String> {
    use std::io::Write;
    let path = module("camera").with_extension(format!("{pid}.keys"));
    let tmp = path.with_extension(format!("{}.keys-new", std::process::id()));
    let mut out = fs::OpenOptions::new()
        .create_new(true)
        .write(true)
        .open(&tmp)
        .map_err(|e| e.to_string())?;
    let result = (|| -> std::io::Result<()> {
        out.write_all(keys.as_bytes())?;
        drop(out);
        fs::rename(&tmp, path)
    })();
    if let Err(e) = result {
        let _ = fs::remove_file(tmp);
        return Err(e.to_string());
    }
    signal(pid, "keys")
}
pub fn show(pid: u32) -> Result<(), String> {
    signal(pid, "open")
}
pub(super) fn pass_activation(pid: u32) {
    use windows::Win32::UI::WindowsAndMessaging::AllowSetForegroundWindow;
    if let Err(e) = unsafe { AllowSetForegroundWindow(pid) } {
        eprintln!("Windows не передала фокус окну модуля · {e}");
    }
}
// A card click belongs to the hub. Its worker receives a kernel event,
// which by itself conveys no permission to activate a window on Windows.
// Never pass ASFW_ANY or grant focus on a background notification.
fn interactive_target(pid: u32, kind: &str) -> bool {
    pid != 0 && pid != u32::MAX && matches!(kind, "open" | "folder" | "full")
}
#[test]
fn only_user_window_requests_can_pass_activation() {
    for kind in ["open", "folder", "full"] {
        assert!(interactive_target(42, kind));
        assert!(!interactive_target(0, kind));
        assert!(!interactive_target(u32::MAX, kind));
    }
    for kind in ["keys", "stop", "preview", "install", "", "Open"] {
        assert!(!interactive_target(42, kind));
    }
}
pub fn signal(pid: u32, kind: &str) -> Result<(), String> {
    use windows::{
        core::HSTRING,
        Win32::{Foundation::CloseHandle, System::Threading::*},
    };
    let name = HSTRING::from(format!(r"Local\Orbit03-{kind}-{pid}"));
    unsafe {
        let event = OpenEventW(EVENT_MODIFY_STATE, false, &name).map_err(|e| e.to_string())?;
        if interactive_target(pid, kind) {
            // Grant before waking the worker. If the user already switched
            // apps, Windows may deny focus. Still deliver the open request.
            pass_activation(pid);
        }
        let result = SetEvent(event).map_err(|e| e.to_string());
        let _ = CloseHandle(event);
        result
    }
}
pub fn stop(mut c: Child) {
    let mut needs_event = c.stdin.take().is_none();
    for attempt in 0..500 {
        if let Ok(Some(_)) = c.try_wait() {
            return;
        }
        if needs_event && attempt % 5 == 0 {
            use windows::{
                core::HSTRING,
                Win32::{Foundation::CloseHandle, System::Threading::*},
            };
            let name = HSTRING::from(format!(r"Local\Orbit03-stop-{}", c.id()));
            unsafe {
                if let Ok(event) = OpenEventW(EVENT_MODIFY_STATE, false, &name) {
                    needs_event = SetEvent(event).is_err();
                    let _ = CloseHandle(event);
                }
            }
        }
        std::thread::sleep(Duration::from_millis(10));
    }
    let _ = c.kill();
    let _ = c.wait();
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn pins() {
        for m in CATALOG {
            if available(m.0) {
                assert_eq!(expected(m.0).unwrap().len(), 64)
            }
        }
        assert!(expected("../foo").is_none());
    }
    #[test]
    fn rejects_tamper() {
        let p = std::env::temp_dir().join("orbit-invalid-package.test");
        fs::write(&p, b"bad").unwrap();
        assert!(verify(&p, "audio").is_err());
        fs::remove_file(p).unwrap();
    }
}

#[test]
fn corrupt_gzip() {
    assert!(decompress(b"not gzip").is_err());
}
