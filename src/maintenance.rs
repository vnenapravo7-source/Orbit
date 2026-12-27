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
impl Update {
    pub fn replace(&self) -> Status {
        let target = std::env::current_exe().map_err(err)?;
        let staged = target.with_extension(format!("{}.new", std::process::id()));
        let previous = target.with_extension(format!("{}.old", std::process::id()));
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
            std::fs::rename(&target, &previous).map_err(err)?;
            if let Err(e) = std::fs::rename(&staged, &target) {
                std::fs::rename(&previous, &target).map_err(err)?;
                return Err(err(e));
            }
            Ok(())
        })();
        if result.is_err() {
            let _ = std::fs::remove_file(staged);
        }
        result
    }
}
use std::io::Read;
#[test]
fn valid_release() {
    assert!(version("1.2.3/../test").is_none());
    assert!(version("01.2.3").is_none());
    assert_eq!(latest(br#"[{"draft":true,"tag_name":"v9.0.0"},{"draft":false,"tag_name":"v1.10.0"},{"draft":false,"tag_name":"v1.9.9"}]"#).unwrap(),"1.10.0");
}
