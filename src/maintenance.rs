use super::*;
use sha2::{Digest, Sha256};
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::Command;
use windows::{core::w, Win32::System::Registry::*};
const RUN: windows::core::PCWSTR = w!("Software\\Microsoft\\Windows\\CurrentVersion\\Run");
pub fn autostart() -> bool {
    let mut size = 0;
    unsafe {
        RegGetValueW(
            HKEY_CURRENT_USER,
            RUN,
            w!("sTools"),
            RRF_RT_REG_SZ,
            None,
            None,
            Some(&mut size),
        )
        .is_ok()
    }
}
pub fn toggle_start(on: bool) -> Status {
    unsafe {
        if !on {
            return RegDeleteKeyValueW(HKEY_CURRENT_USER, RUN, w!("sTools"))
                .ok()
                .map_err(err);
        }
        let executable = std::env::current_exe().map_err(err)?;
        let cmd = format!("\"{}\" --tray\0", executable.display())
            .encode_utf16()
            .collect::<Vec<_>>();
        RegSetKeyValueW(
            HKEY_CURRENT_USER,
            RUN,
            w!("sTools"),
            REG_SZ.0,
            Some(cmd.as_ptr().cast()),
            (cmd.len() * 2) as u32,
        )
        .ok()
        .map_err(err)
    }
}
pub fn folder(path: &Path) -> Status {
    std::fs::create_dir_all(path).map_err(err)?;
    let mut child = Command::new(
        PathBuf::from(std::env::var_os("SystemRoot").ok_or("Нет Windows")?).join("explorer.exe"),
    )
    .arg(path)
    .spawn()
    .map_err(err)?;
    std::thread::spawn(move || child.wait());
    Ok(())
}
fn get(url: &str, dest: &Path, max: usize) -> Status {
    let curl = PathBuf::from(std::env::var_os("SystemRoot").ok_or("Нет Windows")?)
        .join("System32/curl.exe");
    let status = Command::new(curl)
        .creation_flags(0x08000000)
        .args([
            "-q",
            "--proto",
            "=https",
            "--proto-redir",
            "=https",
            "-fsSL",
            "--connect-timeout",
            "8",
            "--max-time",
            "120",
            "--retry",
            "1",
            "--max-filesize",
            &max.to_string(),
            url,
            "-o",
        ])
        .arg(dest)
        .status()
        .map_err(err)?;
    if !status.success() || dest.metadata().map_err(err)?.len() > max as u64 {
        return Err("Не удалось загрузить обновление с GitHub.".into());
    }
    Ok(())
}
fn version(s: &str) -> Option<[u32; 3]> {
    let parsed: [u32; 3] = s
        .split('.')
        .map(|x| x.parse().ok())
        .collect::<Option<Vec<_>>>()?
        .try_into()
        .ok()?;
    (s == format!("{}.{}.{}", parsed[0], parsed[1], parsed[2])).then_some(parsed)
}
// A newer release must not have to enumerate every older version by hand.
// Only the latest earlier catalog counts: a package absent in that version
// may have been deliberately uninstalled. No older executable is ever run.
pub fn previous_install(
    root: &Path,
    current: &str,
) -> std::io::Result<Option<(PathBuf, [u32; 3])>> {
    let Some(now) = version(current) else {
        return Ok(None);
    };
    let mut previous = None;
    for entry in std::fs::read_dir(root)? {
        let entry = entry?;
        let Some(v) = entry
            .file_name()
            .to_str()
            .and_then(|s| s.strip_prefix('v'))
            .and_then(version)
        else {
            continue;
        };
        if v >= [0, 3, 0]
            && v < now
            && entry.file_type()?.is_dir()
            && previous.as_ref().is_none_or(|(_, last)| v > *last)
        {
            previous = Some((entry.path(), v));
        }
    }
    Ok(previous)
}
#[test]
fn migrates_most_recent_compatible_install() {
    let root = std::env::temp_dir().join(format!("sTools-migrate-{}", std::process::id()));
    std::fs::create_dir(&root).unwrap();
    for name in [
        "v0.2.0",
        "v0.4.2",
        "v0.5.1",
        "v0.5.11",
        "v0.5.3",
        "v0.5.8-preview",
        "v1.0.0",
        "v0.5.09",
        "updates",
    ] {
        std::fs::create_dir(root.join(name)).unwrap();
    }
    std::fs::write(root.join("v0.5.10"), b"file").unwrap();
    assert!(previous_install(&root, "0.3.0").unwrap().is_none());
    for (current, expected) in [
        ("0.5.0", "0.4.2"),
        ("0.5.2", "0.5.1"),
        ("0.5.11", "0.5.3"),
        ("0.6.0", "0.5.11"),
    ] {
        let (path, v) = previous_install(&root, current).unwrap().unwrap();
        assert_eq!(path, root.join(format!("v{expected}")));
        assert_eq!(v, version(expected).unwrap());
        assert_eq!(v < [0, 5, 0], current == "0.5.0");
    }
    std::fs::remove_dir_all(root).unwrap();
}
fn latest(data: &[u8]) -> Result<String, String> {
    let list: Vec<serde_json::Value> = serde_json::from_slice(data).map_err(err)?;
    list.iter()
        .filter(|x| x["draft"] == false)
        .filter_map(|x| x["tag_name"].as_str()?.strip_prefix('v'))
        .filter_map(|tag| Some((version(tag)?, tag)))
        .max()
        .map(|x| x.1.into())
        .ok_or("GitHub не вернул версию sTools.".into())
}
pub struct Update {
    pub tag: String,
    path: PathBuf,
    digest: String,
}
fn verify(path: &Path, digest: &str) -> Status {
    if path.metadata().map_err(err)?.len() > 134217728 {
        return Err("Слишком большой файл".into());
    }
    let bytes = std::fs::read(path).map_err(err)?;
    if !bytes.starts_with(b"MZ") || format!("{:x}", Sha256::digest(&bytes)) != digest {
        return Err("Обновление повреждено. Приложение не изменено.".into());
    }
    Ok(())
}
pub fn check() -> Result<Option<Update>, String> {
    let dir = packages::root().join("updates");
    std::fs::create_dir_all(&dir).map_err(err)?;
    let releases = dir.join("releases.json");
    get(
        "https://api.github.com/repos/vnenapravo7-source/Orbit/releases?per_page=20",
        &releases,
        2097152,
    )?;
    let tag = latest(&std::fs::read(releases).map_err(err)?)?;
    if version(&tag) <= version(env!("CARGO_PKG_VERSION")) {
        return Ok(None);
    }
    let base = format!("https://raw.githubusercontent.com/vnenapravo7-source/Orbit/packages-{tag}");
    let manifest = dir.join("SHA256SUMS");
    get(&format!("{base}/SHA256SUMS"), &manifest, 65536)?;
    let digest = std::fs::read_to_string(manifest)
        .map_err(err)?
        .lines()
        .find_map(|s| s.strip_suffix("  sTools-Full.exe"))
        .filter(|s| s.len() == 64 && s.bytes().all(|c| c.is_ascii_hexdigit()))
        .ok_or("Нет контрольной суммы полной сборки")?
        .to_owned();
    let path = dir.join(format!("sTools-{tag}.part"));
    get(&format!("{base}/sTools-Full.exe"), &path, 134217728)?;
    verify(&path, &digest)?;
    Ok(Some(Update { tag, path, digest }))
}
// A new process must not see the old instance's notification window and
// interpret the update as a request to bring the *old* window to the front.
pub fn wait_for_previous(pid: u32) -> Status {
    use windows::Win32::{Foundation::*, System::Threading::*};
    if pid == std::process::id() || pid == 0 {
        return Err("Неверный номер предыдущего процесса".into());
    }
    unsafe {
        let h = match OpenProcess(PROCESS_SYNCHRONIZE, false, pid) {
            Ok(h) => h,
            Err(e) if e.code() == ERROR_INVALID_PARAMETER.to_hresult() => return Ok(()),
            Err(e) => return Err(err(e)),
        };
        let outcome = WaitForSingleObject(h, 30000);
        let _ = CloseHandle(h);
        if outcome != WAIT_OBJECT_0 {
            return Err("Предыдущий экземпляр sTools не завершился.".into());
        }
    }
    Ok(())
}
impl Update {
    pub fn replace(&self) -> Status {
        let target = std::env::current_exe().map_err(err)?;
        self.swap(&target, |path| {
            let mut child = Command::new(path);
            child
                .arg("--after-update")
                .arg(std::process::id().to_string());
            if std::env::args_os().any(|a| a == "--software") {
                child.arg("--software");
            }
            child.spawn().map(|_| ()).map_err(err)
        })
    }
    fn swap(&self, target: &Path, start: impl FnOnce(&Path) -> Status) -> Status {
        // Use the target volume: rename is local even for portable installations.
        let mut token = [0; 8];
        getrandom::fill(&mut token).map_err(err)?;
        let slot = u64::from_le_bytes(token);
        let staged = target.with_extension(format!("{slot}.new"));
        let previous = target.with_extension(format!("{slot}.old"));
        let mut out = std::fs::OpenOptions::new()
            .create_new(true)
            .write(true)
            .open(&staged)
            .map_err(err)?;
        let result = (|| -> Status {
            std::io::copy(
                &mut std::fs::File::open(&self.path)
                    .map_err(err)?
                    .take(134217729),
                &mut out,
            )
            .map_err(err)?;
            out.sync_all().map_err(err)?;
            drop(out);
            verify(&staged, &self.digest)?;
            if previous.exists() {
                return Err("Предыдущая копия уже существует".into());
            }
            std::fs::rename(target, &previous).map_err(err)?;
            let restore = || {
                std::fs::rename(&previous, target).map_err(|why| {
                    format!(
                        "Предыдущая версия сохранена в {}. Не удалось восстановить EXE: {why}",
                        previous.display()
                    )
                })
            };
            if let Err(e) = std::fs::rename(&staged, target) {
                restore()?;
                return Err(err(e));
            }
            if let Err(e) = start(target) {
                std::fs::rename(target, &staged).map_err(|why| {
                    format!(
                        "Ошибка перезапуска: {e}. Предыдущий EXE в {}: {why}",
                        previous.display()
                    )
                })?;
                restore()?;
                return Err(format!(
                    "Обновление отменено, восстановлена предыдущая версия. {e}"
                ));
            }
            Ok(())
        })();
        if result.is_err() && staged.exists() {
            if let Err(e) = std::fs::remove_file(staged) {
                eprintln!("Очистка обновления: {e}");
            }
        }
        result
    }
}
#[test]
fn update_launch_and_rollback() {
    let root = std::env::temp_dir().join(format!("sTools test-{}", std::process::id()));
    std::fs::create_dir(&root).unwrap();
    let target = root.join("sTools приложение.exe");
    let path = root.join("next.part");
    std::fs::write(&target, b"previous").unwrap();
    let bytes = b"MZ updated image";
    let update = Update {
        tag: "1.2.3".into(),
        path: path.clone(),
        digest: format!("{:x}", Sha256::digest(bytes)),
    };
    std::fs::write(&path, b"MZ damaged").unwrap();
    assert!(update
        .swap(&target, |_| panic!("corrupt file executed"))
        .is_err());
    std::fs::write(&path, bytes).unwrap();
    assert!(update
        .swap(&target, |_| Err("cannot launch".into()))
        .is_err());
    assert_eq!(std::fs::read(&target).unwrap(), b"previous");
    assert_eq!(std::fs::read_dir(&root).unwrap().count(), 2);
    update
        .swap(&target, |exe| {
            assert_eq!(std::fs::read(exe).unwrap(), bytes);
            Ok(())
        })
        .unwrap();
    assert_eq!(std::fs::read(&target).unwrap(), bytes);
    assert_eq!(std::fs::read_dir(&root).unwrap().count(), 3);
    std::fs::remove_dir_all(root).unwrap();
}
use std::io::Read;
#[test]
fn valid_release() {
    assert!(version("1.2.3/../test").is_none());
    assert!(version("01.2.3").is_none());
    assert_eq!(latest(br#"[{"draft":true,"tag_name":"v9.0.0"},{"draft":false,"tag_name":"v1.10.0"},{"draft":false,"tag_name":"v1.9.9"}]"#).unwrap(),"1.10.0");
}
