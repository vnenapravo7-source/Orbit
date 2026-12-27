//! The only temporary images are the verified NEW executable and a same-volume
//! staging file. The running image is never moved aside. A failed stage or an
//! interrupted handoff leaves the installed program at its original path.
use super::{err, executable_hash, packages, verify, version, Status, Update, MAX_EXE};
use std::ffi::OsString;
use std::fs::{self, File, OpenOptions};
use std::io::{self, Read, Write};
use std::os::windows::ffi::OsStringExt;
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Path, PathBuf};
use std::process::{Command, Stdio};
use std::time::Duration;
use windows::core::PWSTR;
use windows::Win32::{Foundation::*, System::Threading::*};

fn normal(path: &Path) -> Status {
    let m = fs::symlink_metadata(path).map_err(err)?;
    if m.is_file() && m.file_attributes() & 0x400 == 0 {
        Ok(())
    } else {
        Err("Ожидался файл обновления без ссылок.".into())
    }
}

fn stage(target: &Path, nonce: u64) -> PathBuf {
    target.with_extension(format!("stools-{nonce:016x}.new"))
}

fn helper(version: &str) -> PathBuf {
    packages::root()
        .join("updates")
        .join(format!("sTools-{version}.apply.exe"))
}

fn flags(cmd: &mut Command) {
    for flag in ["--software", "--camera"] {
        if std::env::args_os().any(|a| a == flag) {
            cmd.arg(flag);
        }
    }
}

fn cleanup(path: &Path) {
    if let Err(e) = fs::remove_file(path) {
        if e.kind() != io::ErrorKind::NotFound {
            eprintln!("Очистка загрузки · {e}");
        }
    }
}

impl Update {
    fn prepare(&self, dest: &Path) -> Status {
        normal(&self.path)?;
        let mut output = OpenOptions::new()
            .create_new(true)
            .write(true)
            .open(dest)
            .map_err(err)?;
        let result = (|| -> Status {
            io::copy(
                &mut File::open(&self.path)
                    .map_err(err)?
                    .take(MAX_EXE as u64 + 1),
                &mut output,
            )
            .map_err(err)?;
            output.sync_all().map_err(err)?;
            drop(output);
            verify(dest, &self.digest)
        })();
        if result.is_err() {
            cleanup(dest);
        }
        result
    }

    pub fn replace(&self) -> Status {
        if version(&self.tag).is_none() || version(&self.tag) <= version(env!("CARGO_PKG_VERSION"))
        {
            return Err("Проверьте версию обновления.".into());
        }
        let target = std::env::current_exe().map_err(err)?;
        normal(&target)?;
        let original = executable_hash(&target)?;
        let mut bytes = [0u8; 8];
        getrandom::fill(&mut bytes).map_err(err)?;
        let nonce = u64::from_le_bytes(bytes);
        let staged = stage(&target, nonce);
        self.prepare(&staged)?;
        let installer = helper(&self.tag);
        let result = (|| -> Status {
            if installer.try_exists().map_err(err)? {
                normal(&installer)?;
                verify(&installer, &self.digest)?;
            } else {
                // Both files live in the private updates cache.
                fs::rename(&self.path, &installer).map_err(err)?;
            }
            normal(&installer)?;
            let _guard = OpenOptions::new()
                .read(true)
                .share_mode(1)
                .open(&installer)
                .map_err(err)?;
            verify(&installer, &self.digest)?;
            let mut next = Command::new(&installer);
            next.arg("--apply-update")
                .arg(std::process::id().to_string())
                .arg(nonce.to_string())
                .arg(&original)
                .arg(&self.digest)
                .stdin(Stdio::piped())
                .stdout(Stdio::piped());
            flags(&mut next);
            let mut worker = next.spawn().map_err(err)?;
            let mut stdout = worker.stdout.take().ok_or("Нет канала установки")?;
            let (send, recv) = std::sync::mpsc::channel();
            std::thread::spawn(move || {
                let mut byte = [0];
                let _ = send.send(stdout.read_exact(&mut byte).is_ok() && byte[0] == 1);
            });
            if recv.recv_timeout(Duration::from_secs(12)) != Ok(true) {
                drop(worker.stdin.take());
                let _ = worker.kill();
                let _ = worker.wait();
                return Err(
                    "Установщик не подтвердил готовность. Текущая версия остаётся на месте.".into(),
                );
            }
            worker
                .stdin
                .take()
                .ok_or("Канал установки закрыт")?
                .write_all(&[1])
                .map_err(err)?;
            // The new image owns the staged file only after acknowledgment.
            Ok(())
        })();
        if result.is_err() {
            cleanup(&staged);
            if !self.path.exists()
                && normal(&installer).is_ok()
                && verify(&installer, &self.digest).is_ok()
            {
                if let Err(e) = fs::rename(installer, &self.path) {
                    eprintln!("Кэш обновления · {e}");
                }
            }
        } else if self.path.is_file() && verify(&self.path, &self.digest).is_ok() {
            cleanup(&self.path);
        }
        result
    }
}

struct Parent(HANDLE);
impl Drop for Parent {
    fn drop(&mut self) {
        unsafe {
            let _ = CloseHandle(self.0);
        }
    }
}

impl Parent {
    fn connect(id: u32) -> Result<(Self, PathBuf), String> {
        if id == 0 || id == std::process::id() {
            return Err("Нет запущенной копии sTools.".into());
        }
        unsafe {
            let process = Self(
                OpenProcess(
                    PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SYNCHRONIZE,
                    false,
                    id,
                )
                .map_err(err)?,
            );
            let mut buffer = vec![0u16; 32768];
            let mut len = buffer.len() as u32;
            QueryFullProcessImageNameW(
                process.0,
                PROCESS_NAME_FORMAT(0),
                PWSTR(buffer.as_mut_ptr()),
                &mut len,
            )
            .map_err(err)?;
            let file = PathBuf::from(OsString::from_wide(&buffer[..len as usize]));
            normal(&file)?;
            Ok((process, file))
        }
    }
}

fn replace_checked(staged: &Path, target: &Path, before: &str, after: &str) -> Status {
    normal(staged)?;
    normal(target)?;
    verify(target, before)?;
    verify(staged, after)?;
    // On Windows a same-volume rename replaces the target in one operation.
    // Retry short-lived sharing violations from file indexers after process exit.
    for attempt in 0..=24 {
        match fs::rename(staged, target) {
            Ok(()) => return Ok(()),
            Err(e) if attempt < 24 && matches!(e.raw_os_error(), Some(5 | 32 | 33)) => {
                std::thread::sleep(Duration::from_millis(100));
            }
            Err(e) => return Err(format!("Не удалось заменить sTools. {e}")),
        }
    }
    unreachable!()
}

fn run_target(path: &Path, digest: &str, updated: bool) -> Status {
    normal(path)?;
    let _guard = OpenOptions::new()
        .read(true)
        .share_mode(1)
        .open(path)
        .map_err(err)?;
    verify(path, digest)?;
    let mut launch = Command::new(path);
    if updated {
        launch
            .arg("--after-update")
            .arg(std::process::id().to_string());
    }
    launch
        .stdin(Stdio::null())
        .stdout(Stdio::null())
        .stderr(Stdio::null());
    flags(&mut launch);
    launch.spawn().map(|_| ()).map_err(err)
}

pub fn apply_update() -> Status {
    let mut args = std::env::args().skip(2);
    let pid = args.next().ok_or("Нет PID")?.parse::<u32>().map_err(err)?;
    let nonce = args
        .next()
        .ok_or("Нет номера обновления")?
        .parse::<u64>()
        .map_err(err)?;
    let before = args.next().ok_or("Нет контрольной суммы приложения")?;
    let after = args.next().ok_or("Нет контрольной суммы обновления")?;
    let me = std::env::current_exe().map_err(err)?;
    if fs::canonicalize(&me).map_err(err)?
        != fs::canonicalize(helper(env!("CARGO_PKG_VERSION"))).map_err(err)?
        || before == after
    {
        return Err("Неверный путь установки.".into());
    }
    // Never accept a destination path, command line or executable from IPC.
    // Select the running image and bind both sides to their verified digests.
    let (parent, target) = Parent::connect(pid)?;
    let staged = stage(&target, nonce);
    verify(&me, &after)?;
    normal(&staged)?;
    verify(&staged, &after)?;
    verify(&target, &before)?;
    io::stdout().write_all(&[1]).map_err(err)?;
    io::stdout().flush().map_err(err)?;
    let mut start = [0];
    io::stdin().read_exact(&mut start).map_err(err)?;
    if start != [1] {
        return Err("Установка отменена.".into());
    }
    if unsafe { WaitForSingleObject(parent.0, 60_000) } != WAIT_OBJECT_0 {
        cleanup(&staged);
        return Err("Приложение не завершилось за минуту. Обновление отложено.".into());
    }
    let result = match replace_checked(&staged, &target, &before, &after) {
        Ok(()) => run_target(&target, &after, true),
        Err(e) => {
            cleanup(&staged);
            // The original executable must not wait for this error dialog.
            if let Err(why) = run_target(&target, &before, false) {
                Err(format!("{e} {why}"))
            } else {
                Err(e)
            }
        }
    };
    if let Err(e) = &result {
        use windows::{
            core::{w, HSTRING},
            Win32::UI::WindowsAndMessaging::*,
        };
        // The helper reports only errors that occurred after acknowledgement.
        unsafe {
            MessageBoxW(
                None,
                &HSTRING::from(e.as_str()),
                w!("Обновление sTools"),
                MB_ICONERROR | MB_OK,
            );
        }
    }
    result
}

fn remove_verified(path: &Path, hashes: &[&str]) -> Status {
    if !path.try_exists().map_err(err)? || normal(path).is_err() {
        return Ok(());
    }
    let Ok(actual) = executable_hash(path) else {
        return Ok(());
    };
    if hashes.contains(&actual.as_str()) {
        fs::remove_file(path).map_err(err)?;
    }
    Ok(())
}

pub fn cleanup_update() -> Status {
    let path = std::env::current_exe().map_err(err)?;
    let dir = path.parent().ok_or("Недоступен путь приложения")?;
    let tag = env!("CARGO_PKG_VERSION");
    let hash = executable_hash(&path)?;
    remove_verified(&helper(tag), &[&hash])?;
    remove_verified(
        &packages::root()
            .join("updates")
            .join(format!("sTools-{tag}.part")),
        &[&hash],
    )?;
    // Only 0.5.2 and earlier wrote these names. An unrelated .old file
    // must not be deleted even if its name happens to match a legacy slot.
    if let Some(stem) = path.file_stem().and_then(|n| n.to_str()) {
        let prefix = format!("{stem}.");
        for entry in fs::read_dir(dir).map_err(err)? {
            let item = entry.map_err(err)?;
            let name = item.file_name();
            if name
                .to_str()
                .and_then(|n| n.strip_prefix(&prefix))
                .and_then(|n| n.strip_suffix(".old"))
                .is_some_and(|id| id.parse::<u64>().is_ok_and(|v| v.to_string() == id))
            {
                remove_verified(&item.path(), LEGACY)?;
            }
        }
    }
    Ok(())
}

const LEGACY: &[&str] = &[
    "acbcc37a444a2b2813ecd16dca94b270d0cf509098b875a0164c1900b8fdbbd4",
    "858946582ed12205ad1ef4ee0599dbddb9beb2f5632fcc5856a426d8d8f98d56",
    "3500f4922063615a40de58b86910f0e93e4f4bd052cab2da7286143f5a9e4aa6",
    "a8891a522ff2bad3b3913b7f6c51eadf5e58e1111998952f67d243ce4a6767ca",
    "94ea2cb8911aab1c74ef6a49ac32f10c02bf4a4218ae07bbd72951623d2a351a",
    "7ba16226c1e9b885ec67f899ca3258efcf27edebcc8cfead3d8256323e484d28",
    "8feb9afbdb35efc15f00ba500c5730034de36a5a768b0f34c2b40321723897b8",
    "84941d8d352f8d092fa9a2b11d47254d884bf05a57cadca6d38098df6cd64125",
    "d9144c4ad0d754328f16cf5a6fdc6c608bbb92e5987cbe77cc2d8726ef1dfcc0",
    "f88f51cb8cfb0790180b86ce87335e5ac5f9cf74870fd4c5581ee6c938c626a3",
    "a5f25d7da1397c0a3b1e0e8890e1806867848955a96859fa07735152480fe511",
    "21937ae5505ea42f4cfca188ae2dacb3abc2f15324093b710018e460a9c2e415",
    "18ddb4bfa8023385bb1c2c9e864587086dad291a8f8e4d17bb10f90676dd5a01",
    "a05015157d67e4b63ccaa276ff3744d133088de11d54776c32909162e339c9c5",
    "a32b154c5ff8861ffe77d7fa505368330cf00fef8ce8da2c84de7c9a42b07d66",
    "c2cda6e562a380db6eeceec1b145eb1ac11cc4233c3fdfa8574a8d83503730c1",
];

#[cfg(test)]
mod tests {
    use super::*;
    use sha2::{Digest, Sha256};
    #[test]
    fn install_in_place_without_old_or_partial_files() {
        let dir = std::env::temp_dir().join(format!("sTools install {}", std::process::id()));
        fs::create_dir(&dir).unwrap();
        let target = dir.join("Программа с пробелами.exe");
        let archive = dir.join("verified.part");
        let staged = stage(&target, 123);
        let before = b"MZ previous app";
        let after = b"MZ new app";
        let digest = format!("{:x}", Sha256::digest(before));
        let update = Update {
            tag: "8.0.0".into(),
            path: archive.clone(),
            digest: format!("{:x}", Sha256::digest(after)),
        };
        fs::write(&target, before).unwrap();
        fs::write(&archive, b"broken").unwrap();
        assert!(update.prepare(&staged).is_err());
        assert!(!staged.exists());
        fs::write(&archive, after).unwrap();
        update.prepare(&staged).unwrap();
        assert!(update.prepare(&staged).is_err());
        assert!(replace_checked(&staged, &target, "wrong", &update.digest).is_err());
        assert_eq!(fs::read(&target).unwrap(), before);
        fs::write(&staged, b"MZ corrupted").unwrap();
        assert!(replace_checked(&staged, &target, &digest, &update.digest).is_err());
        assert_eq!(fs::read(&target).unwrap(), before);
        fs::remove_file(&staged).unwrap();
        update.prepare(&staged).unwrap();
        replace_checked(&staged, &target, &digest, &update.digest).unwrap();
        assert_eq!(fs::read(&target).unwrap(), after);
        assert!(!staged.exists());
        assert_eq!(fs::read_dir(&dir).unwrap().count(), 2);
        let other = target.with_extension("998.old");
        fs::write(&other, before).unwrap();
        remove_verified(&other, LEGACY).unwrap();
        assert_eq!(fs::read(&other).unwrap(), before);
        remove_verified(&other, &[&digest]).unwrap();
        assert!(!other.exists());
        fs::remove_dir_all(&dir).unwrap();
    }
}
