use super::*;
use sha2::{Digest, Sha256};
use std::os::windows::process::CommandExt;
use std::path::{Path, PathBuf};
use std::process::Command;
use windows::{
    core::w,
    Win32::{Foundation::ERROR_FILE_NOT_FOUND, System::Registry::*},
};
const RUN: windows::core::PCWSTR = w!("Software\\Microsoft\\Windows\\CurrentVersion\\Run");
pub fn autostart() -> bool {
    let Ok(executable) = std::env::current_exe() else {
        return false;
    };
    let mut size = 0;
    unsafe {
        if RegGetValueW(
            HKEY_CURRENT_USER,
            RUN,
            w!("sTools"),
            RRF_RT_REG_SZ,
            None,
            None,
            Some(&mut size),
        )
        .is_err()
            || size == 0
            || size > 520
            || size % 2 != 0
        {
            return false;
        }
        let mut command = vec![0u16; size as usize / 2];
        if RegGetValueW(
            HKEY_CURRENT_USER,
            RUN,
            w!("sTools"),
            RRF_RT_REG_SZ,
            None,
            Some(command.as_mut_ptr().cast()),
            Some(&mut size),
        )
        .is_err()
        {
            return false;
        }
        start_matches(&String::from_utf16_lossy(&command), &executable)
    }
}

fn start_command(executable: &Path) -> String {
    format!("\"{}\" --tray", executable.display())
}

fn start_matches(command: &str, executable: &Path) -> bool {
    command
        .trim_end_matches('\0')
        .eq_ignore_ascii_case(&start_command(executable))
}

pub fn toggle_start(on: bool) -> Status {
    unsafe {
        if !on {
            let result = RegDeleteKeyValueW(HKEY_CURRENT_USER, RUN, w!("sTools"));
            return if result == ERROR_FILE_NOT_FOUND {
                Ok(())
            } else {
                result.ok().map_err(err)
            };
        }
        let executable = std::env::current_exe().map_err(err)?;
        let cmd = start_command(&executable)
            .encode_utf16()
            .chain([0])
            .collect::<Vec<_>>();
        if cmd.len() > 260 {
            return Err("Путь sTools слишком длинный для автозапуска Windows.".into());
        }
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

#[test]
fn startup_registration_targets_current_copy() {
    let executable = Path::new(r"C:\Портативные программы\sTools.exe");
    let command = start_command(executable);
    assert_eq!(command, r#""C:\Портативные программы\sTools.exe" --tray"#);
    assert!(start_matches(&format!("{command}\0"), executable));
    assert!(!start_matches(
        &command,
        Path::new(r"C:\Updates\sTools.exe")
    ));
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
const CANCELLED: &str = "Проверка обновлений остановлена.";
const MAX_EXE: usize = 134_217_728;

pub fn due(previous: i32, now: i32) -> bool {
    previous <= 0 || previous > now || now.saturating_sub(previous) >= 24 * 60
}

pub fn minutes() -> i32 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs()
        .div_euclid(60)
        .min(i32::MAX as u64) as i32
}

fn get(url: &str, dest: &Path, max: usize, cancel: &AtomicBool) -> Status {
    if cancel.load(Ordering::Acquire) {
        return Err(CANCELLED.into());
    }
    let curl = PathBuf::from(std::env::var_os("SystemRoot").ok_or("Нет Windows")?)
        .join("System32/curl.exe");
    let mut child = Command::new(curl)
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
        .spawn()
        .map_err(err)?;
    let status = loop {
        if cancel.load(Ordering::Acquire) {
            let _ = child.kill();
            child.wait().map_err(err)?;
            return Err(CANCELLED.into());
        }
        match child.try_wait() {
            Ok(Some(exit)) => break exit,
            Ok(None) => std::thread::sleep(Duration::from_millis(100)),
            Err(error) => {
                let _ = child.kill();
                let _ = child.wait();
                return Err(err(error));
            }
        }
    };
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
pub struct Request {
    pub background: bool,
    cancel: Arc<AtomicBool>,
    worker: Option<std::thread::JoinHandle<()>>,
}
impl Request {
    pub fn start(tx: Sender<Event>, background: bool) -> Result<Self, String> {
        let cancel = Arc::new(AtomicBool::new(false));
        let token = cancel.clone();
        let worker = std::thread::Builder::new()
            .name("stools-update".into())
            .spawn(move || {
                let _ = tx.send(Event::Update(check(&token)));
            })
            .map_err(err)?;
        Ok(Self {
            background,
            cancel,
            worker: Some(worker),
        })
    }
    pub fn cancel(&self) {
        self.cancel.store(true, Ordering::Release);
    }
    pub fn cancelled(&self) -> bool {
        self.cancel.load(Ordering::Acquire)
    }
}
impl Drop for Request {
    fn drop(&mut self) {
        self.cancel();
        if self.worker.take().is_some_and(|job| job.join().is_err()) {
            eprintln!("Не удалось завершить проверку обновлений.");
        }
    }
}
fn executable_hash(path: &Path) -> Result<String, String> {
    let mut input = std::fs::File::open(path).map_err(err)?;
    if input.metadata().map_err(err)?.len() > MAX_EXE as u64 {
        return Err("Слишком большой файл".into());
    }
    let mut header = [0; 2];
    let mut hasher = Sha256::new();
    input.read_exact(&mut header).map_err(err)?;
    hasher.update(header);
    let size = std::io::copy(&mut input.take(MAX_EXE as u64 - 1), &mut hasher).map_err(err)?;
    if size + 2 > MAX_EXE as u64 || &header != b"MZ" {
        return Err("Повреждён исполняемый файл.".into());
    }
    Ok(format!("{:x}", hasher.finalize()))
}
fn verify(path: &Path, digest: &str) -> Status {
    if executable_hash(path)? != digest {
        return Err("Обновление повреждено. Приложение не изменено.".into());
    }
    Ok(())
}
fn fetch_verified(path: &Path, digest: &str, download: impl FnOnce() -> Status) -> Status {
    // A restart between downloading and installing should not cost another
    // download. Only trust a local cache against the newly obtained manifest.
    if path.is_file() && verify(path, digest).is_ok() {
        return Ok(());
    }
    download()?;
    verify(path, digest)
}

pub fn check(cancel: &AtomicBool) -> Result<Option<Update>, String> {
    let dir = packages::root().join("updates");
    std::fs::create_dir_all(&dir).map_err(err)?;
    let releases = dir.join("releases.json");
    get(
        "https://api.github.com/repos/vnenapravo7-source/Orbit/releases?per_page=20",
        &releases,
        2097152,
        cancel,
    )?;
    let tag = latest(&std::fs::read(releases).map_err(err)?)?;
    if version(&tag) <= version(env!("CARGO_PKG_VERSION")) {
        return Ok(None);
    }
    let base = format!("https://raw.githubusercontent.com/vnenapravo7-source/Orbit/packages-{tag}");
    let manifest = dir.join("SHA256SUMS");
    get(&format!("{base}/SHA256SUMS"), &manifest, 65536, cancel)?;
    let digest = std::fs::read_to_string(manifest)
        .map_err(err)?
        .lines()
        .find_map(|s| s.strip_suffix("  sTools.exe"))
        .filter(|s| s.len() == 64 && s.bytes().all(|c| c.is_ascii_hexdigit()))
        .ok_or("Не найдена контрольная сумма sTools.exe")?
        .to_owned();
    let path = dir.join(format!("sTools-{tag}.part"));
    fetch_verified(&path, &digest, || {
        get(&format!("{base}/sTools.exe"), &path, MAX_EXE, cancel)
    })?;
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
mod install;
pub use install::{apply_update, cleanup_update};
use std::io::Read;
#[test]
fn valid_release() {
    assert!(version("1.2.3/../test").is_none());
    assert!(version("01.2.3").is_none());
    assert_eq!(latest(br#"[{"draft":true,"tag_name":"v9.0.0"},{"draft":false,"tag_name":"v1.10.0"},{"draft":false,"tag_name":"v1.9.9"}]"#).unwrap(),"1.10.0");
}

#[test]
fn background_frequency_and_cancel_before_download() {
    assert!(due(0, 100));
    assert!(!due(100, 100));
    assert!(!due(100, 1539));
    assert!(due(100, 1540));
    assert!(due(101, 100)); // Local clock was corrected.
    let cancel = AtomicBool::new(true);
    assert_eq!(
        get("", Path::new("unused"), 0, &cancel),
        Err(CANCELLED.into())
    );
}

#[test]
fn reuses_only_complete_update_matching_current_manifest() {
    let path = std::env::temp_dir().join(format!("stools-cached-{}.part", std::process::id()));
    let good = b"MZ released package";
    let digest = format!("{:x}", Sha256::digest(good));
    std::fs::write(&path, good).unwrap();
    fetch_verified(&path, &digest, || panic!("duplicate download")).unwrap();
    std::fs::write(&path, b"MZ partial").unwrap();
    assert!(fetch_verified(&path, &digest, || Err("offline".into())).is_err());
    fetch_verified(&path, &digest, || std::fs::write(&path, good).map_err(err)).unwrap();
    let other = format!("{:x}", Sha256::digest(b"not an executable"));
    assert!(fetch_verified(&path, &other, || {
        std::fs::write(&path, b"not an executable").map_err(err)
    })
    .is_err());
    std::fs::remove_file(path).unwrap();
}
