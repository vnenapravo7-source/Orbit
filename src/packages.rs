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
include!(concat!(env!("OUT_DIR"), "/embedded.rs"));
const MAX: u64 = 32 * 1024 * 1024;
pub fn size(id: &str) -> String {
    let bytes = include_str!("../packages.sizes")
        .lines()
        .filter_map(|line| line.split_once(' '))
        .find(|x| x.0 == id)
        .and_then(|(_, n)| n.parse::<u64>().ok())
        .unwrap_or_default();
    let bytes = bytes
        + match id {
            "pets" => 62_243_681 + 59_118_123,
            "timer" => 298_223,
            "desktop" => 4_145_664,
            _ => 0,
        };
    if bytes >= 1048576 {
        format!("{:.2} МиБ", bytes as f32 / 1048576.)
    } else {
        format!("{} КиБ", bytes.div_ceil(1024))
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
const MANIFEST: &str = include_str!("../packages.sha256");
pub fn root() -> PathBuf {
    PathBuf::from(std::env::var_os("LOCALAPPDATA").expect("LOCALAPPDATA")).join("OrbitHub")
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
    module(id).is_file() && expected(id).is_some()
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
        let fetched;
        let packed = if let Some(data) = embedded(id) {
            data
        } else {
            let file = format!("{id}.exe.gz");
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
            fetched = fs::read(&archive).map_err(|e| e.to_string())?;
            &fetched[..]
        };
        let raw = decompress(packed)?;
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
/// The catalog also downloads a portable program's pinned payload. Migration
/// only installs the launcher so a network outage cannot block sTools startup.
pub fn install_from_catalog(id: &str) -> Result<(), String> {
    let was_installed = installed(id);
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
fn preload(id: &str) -> Result<(), String> {
    if matches!(id, "pets" | "timer" | "desktop") {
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
    verify(&path, id)?;
    let mut cmd = Command::new(path);
    cmd.creation_flags(0x08000000).current_dir(root());
    Ok(cmd)
}
pub fn start(
    id: &str,
    dark: bool,
    limit: i32,
    audio: bool,
    keys: &str,
    replace_shell: bool,
) -> Result<Child, String> {
    let mut cmd = command(id)?;
    cmd.env("STOOLS_KEYS", keys);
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
pub fn show(pid: u32) -> Result<(), String> {
    signal(pid, "open")
}
pub fn signal(pid: u32, kind: &str) -> Result<(), String> {
    use windows::{
        core::HSTRING,
        Win32::{Foundation::CloseHandle, System::Threading::*},
    };
    let name = HSTRING::from(format!(r"Local\Orbit03-{kind}-{pid}"));
    unsafe {
        let event = OpenEventW(EVENT_MODIFY_STATE, false, &name).map_err(|e| e.to_string())?;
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
#[cfg(all(test, feature = "offline"))]
#[test]
fn check_embedded() {
    for m in CATALOG {
        let data = decompress(embedded(m.0).unwrap()).unwrap();
        assert_eq!(
            format!("{:x}", Sha256::digest(data)),
            expected(m.0).unwrap()
        );
    }
}
