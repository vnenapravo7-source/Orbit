use hub::core::*;
use sha2::{Digest, Sha256};
use std::{
    fs,
    io::Read,
    os::windows::process::CommandExt,
    path::{Path, PathBuf},
    process::{Child, Command, Stdio},
    time::{Duration, Instant},
};
const MANIFEST: &str = include_str!("../packages.sha256");
pub fn root() -> PathBuf {
    PathBuf::from(std::env::var_os("LOCALAPPDATA").expect("LOCALAPPDATA")).join("OrbitHub")
}
pub fn module(id: &str) -> PathBuf {
    root().join("v0.2.0").join(format!("{id}.exe"))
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
    let file = format!("{id}.exe");
    let local = std::env::current_exe()
        .map_err(|e| e.to_string())?
        .with_file_name("packages")
        .join(&file);
    fs::create_dir_all(dest.parent().unwrap()).map_err(|e| e.to_string())?;
    let tmp = dest.with_extension(format!("{}.part", std::process::id()));
    let result = (|| {
        if local.is_file() {
            fs::copy(local, &tmp).map_err(|e| e.to_string())?;
        } else {
            let curl = PathBuf::from(std::env::var_os("SystemRoot").ok_or("Нет Windows")?)
                .join("System32/curl.exe");
            let url = format!(
                "https://raw.githubusercontent.com/vnenapravo7-source/Orbit/f629daa785e5ca93e9746082cedc55fe3175d287/{file}"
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
                .arg(&tmp)
                .status()
                .map_err(|e| e.to_string())?
                .success()
            {
                return Err(format!("Нет доступа к {file} на GitHub. Проверьте сеть."));
            }
        }
        verify(&tmp, id)?;
        fs::rename(&tmp, &dest).map_err(|e| e.to_string())
    })();
    if result.is_err() && tmp.exists() {
        let _ = fs::remove_file(tmp);
    }
    result
}
fn command(id: &str) -> Result<Command, String> {
    let path = module(id);
    verify(&path, id)?;
    let mut cmd = Command::new(path);
    cmd.creation_flags(0x08000000).current_dir(root());
    Ok(cmd)
}
pub fn query(id: &str, r: Request) -> Output {
    let mut c = command(id)?
        .arg(serde_json::to_string(&r).unwrap())
        .stdout(Stdio::piped())
        .spawn()
        .map_err(|e| e.to_string())?;
    let stream = c.stdout.take().unwrap();
    let reader = std::thread::spawn(move || {
        let mut b = vec![];
        stream.take(1 << 20).read_to_end(&mut b).map(|_| b)
    });
    let start = Instant::now();
    while c.try_wait().map_err(|e| e.to_string())?.is_none() {
        if start.elapsed() > Duration::from_secs(8) {
            let _ = c.kill();
            let _ = c.wait();
            return Err("Устройство не ответило за 8 с. Опрос остановлен.".into());
        }
        std::thread::sleep(Duration::from_millis(30))
    }
    let b = reader
        .join()
        .map_err(|_| "Ошибка чтения")?
        .map_err(|e| e.to_string())?;
    serde_json::from_slice::<Output>(&b).map_err(|_| format!("{id} · нет ответа модуля"))?
}
pub fn start(id: &str, dark: bool, limit: i32) -> Result<Child, String> {
    let mut cmd = command(id)?;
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
        cmd.arg(std::process::id().to_string())
            .arg(if dark { "dark" } else { "light" });
    }
    cmd.spawn().map_err(|e| e.to_string())
}
pub fn show(id: &str) -> Result<(), String> {
    let mut c = command(id)?
        .arg("show")
        .spawn()
        .map_err(|e| e.to_string())?;
    std::thread::spawn(move || {
        let _ = c.wait();
    });
    Ok(())
}
pub fn stop(mut c: Child) {
    if c.stdin.take().is_none() {
        use windows::{
            core::HSTRING,
            Win32::{Foundation::CloseHandle, System::Threading::*},
        };
        let name = HSTRING::from(format!(r"Local\Orbit02-stop-{}", c.id()));
        unsafe {
            if let Ok(event) = OpenEventW(EVENT_MODIFY_STATE, false, &name) {
                let _ = SetEvent(event);
                let _ = CloseHandle(event);
            }
        }
    }
    for _ in 0..50 {
        if let Ok(Some(_)) = c.try_wait() {
            return;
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
