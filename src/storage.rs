//! Only remove verified module assets. A full uninstall also clears the module's
//! own settings. Preserve saved media, imported originals and unrelated files.
use crate::{err, packages, Hub, State, Status, StorageRow, CATALOG};
use std::fs;
use std::io;
use std::os::windows::fs::MetadataExt;
use std::path::{Component, Path, PathBuf};
use std::process::Stdio;
use std::rc::Rc;

mod profiles;
pub fn forget(db: &rusqlite::Connection, id: &str) -> Status {
    profiles::forget(db, id)
}

const INDEX: &str = include_str!("../modules/shared/components.tsv");

#[derive(Clone, Copy)]
struct Asset {
    owner: &'static str,
    key: &'static str,
    label: &'static str,
    path: &'static str,
    bytes: u64,
    hash: &'static str,
    archive: bool,
}

fn index() -> &'static [Asset] {
    static DATA: std::sync::OnceLock<Vec<Asset>> = std::sync::OnceLock::new();
    DATA.get_or_init(|| {
        INDEX
            .lines()
            .map(|line| {
                let mut fields = line.split('\t');
                let mut field = || fields.next().expect("invalid component descriptor");
                Asset {
                    owner: field(),
                    key: field(),
                    label: field(),
                    path: field(),
                    bytes: field().parse().expect("component size"),
                    hash: field(),
                    archive: field() != "-",
                }
            })
            .collect()
    })
}

pub fn bundled_program(id: &str) -> bool {
    matches!(id, "cat" | "wall" | "pets" | "desktop" | "timer")
}

fn required_asset(asset: &Asset, id: &str) -> bool {
    asset.owner == id && !asset.key.ends_with("-legacy")
}

pub fn extra_size(id: &str) -> u64 {
    if id == "camera" {
        return index()
            .iter()
            .filter(|a| a.owner == id && a.bytes < 1_000_000)
            .map(|a| a.bytes)
            .sum();
    }
    if id == "timer" {
        return 0; // The fork adapter already embeds its verified dependency archive.
    }
    if !bundled_program(id) {
        return 0;
    }
    index()
        .iter()
        .filter(|a| required_asset(a, id))
        .map(|a| a.bytes)
        .sum()
}

fn plain(path: &Path) -> io::Result<fs::Metadata> {
    let m = path.symlink_metadata()?;
    if m.file_attributes() & 0x400 != 0 {
        return Err(io::Error::other(format!(
            "Ссылка в каталоге компонентов · {}",
            path.display()
        )));
    }
    Ok(m)
}

fn regular(root: &Path, relative: &str) -> io::Result<Option<(PathBuf, u64)>> {
    if !plain(root)?.is_dir() {
        return Err(io::Error::other("Недоступна папка компонентов"));
    }
    let mut path = root.to_path_buf();
    let mut parts = Path::new(relative).components().peekable();
    while let Some(part) = parts.next() {
        let Component::Normal(name) = part else {
            return Err(io::Error::other("Недопустимый путь компонента"));
        };
        path.push(name);
        let info = match plain(&path) {
            Ok(m) => m,
            Err(e) if e.kind() == io::ErrorKind::NotFound => return Ok(None),
            Err(e) => return Err(e),
        };
        if parts.peek().is_none() && info.is_file() {
            return Ok(Some((path, info.len())));
        }
        if !info.is_dir() {
            return Err(io::Error::other("Путь к компоненту изменён"));
        }
    }
    Err(io::Error::other("Нужен обычный файл компонента"))
}

// A migrated launcher alone must not masquerade as a ready portable program.
// Hashing is done again by the adapter before starting or unpacking it.
pub fn ready(id: &str) -> bool {
    if !bundled_program(id) {
        return true;
    }
    let root = packages::root();
    index()
        .iter()
        .filter(|a| required_asset(a, id))
        .all(|a| matches!(regular(&root, a.path), Ok(Some((_, len))) if len == a.bytes))
}

pub(crate) fn materialize(relative: &str, hash: &str, bytes: &[u8]) -> Status {
    use sha2::{Digest, Sha256};
    use std::io::Write;
    let root = packages::root();
    match regular(&root, relative).map_err(err)? {
        Some((path, length)) if length == bytes.len() as u64 => {
            let current = fs::read(path).map_err(err)?;
            if format!("{:x}", Sha256::digest(current)) == hash {
                return Ok(());
            }
        }
        _ => {}
    }
    if format!("{:x}", Sha256::digest(bytes)) != hash {
        return Err(format!("Не совпадает SHA-256 встроенного файла · {relative}"));
    }
    let dest = root.join(relative);
    let parent = dest.parent().ok_or("Недопустимый путь компонента")?;
    // regular() already checked all existing ancestors.
    fs::create_dir_all(parent).map_err(err)?;
    let mut nonce = [0; 8];
    getrandom::fill(&mut nonce).map_err(err)?;
    let temporary = dest.with_extension(format!("{:016x}.part", u64::from_le_bytes(nonce)));
    let result = (|| {
        let mut file = fs::OpenOptions::new().create_new(true).write(true).open(&temporary)?;
        file.write_all(bytes)?;
        file.sync_all()?;
        drop(file);
        fs::rename(&temporary, &dest)
    })();
    if result.is_err() && temporary.is_file() {
        let _ = fs::remove_file(temporary);
    }
    result.map_err(err)
}

fn remove_file(root: &Path, a: Asset) -> Status {
    profiles::checked(root, a.path, Some(a.bytes), a.hash, true)
        .map(|_| ())
        .map_err(err)
}

// A partially removed portable program is no longer ready to run. Retain the
// delete action until SQL cleanup succeeds too, including after a restart.
pub fn removable(db: &rusqlite::Connection, id: &str) -> bool {
    packages::module(id).is_file() || recorded(db, id)
}

fn recorded(db: &rusqlite::Connection, id: &str) -> bool {
    db.query_row(
        "SELECT EXISTS(SELECT 1 FROM prefs_v03 WHERE id=?1)",
        [id],
        |r| r.get::<_, bool>(0),
    )
    .unwrap_or(false)
}

fn launcher(root: &Path, id: &str, erase: bool) -> Result<bool, String> {
    let digest = packages::expected(id).ok_or("Неизвестный модуль")?;
    let relative = format!("v{}/{id}.exe", env!("CARGO_PKG_VERSION"));
    profiles::checked(root, &relative, None, digest, erase).map_err(err)
}

pub fn retire(root: &Path) -> Status {
    let mut failures = Vec::new();
    for a in index().iter().filter(|a| a.owner == "retired") {
        if let Err(e) = remove_file(root, *a) {
            failures.push(e);
        }
    }
    if failures.is_empty() {
        Ok(())
    } else {
        Err(failures.join(" · "))
    }
}

// A virtual source is a machine component installed by an explicit UAC
// action. Only invoke its hash-checked adapter when registered.
// The adapter and its own embedded helper both validate ownership again.
fn camera_source_registered() -> Result<bool, String> {
    use windows::core::w;
    use windows::Win32::Foundation::{ERROR_FILE_NOT_FOUND, ERROR_PATH_NOT_FOUND};
    use windows::Win32::System::Registry::*;
    let mut key = HKEY::default();
    let result = unsafe {
        RegOpenKeyExW(
            HKEY_LOCAL_MACHINE,
            w!(r"SOFTWARE\Classes\CLSID\{8073F0CF-C152-4FF2-B4B5-176F0CB289A4}"),
            None,
            KEY_QUERY_VALUE | KEY_WOW64_64KEY,
            &mut key,
        )
    };
    if matches!(result, ERROR_FILE_NOT_FOUND | ERROR_PATH_NOT_FOUND) {
        return Ok(false);
    }
    result
        .ok()
        .map_err(|e| format!("Не удалось проверить источник sTools Camera · {e}"))?;
    unsafe { RegCloseKey(key) }.ok().map_err(err)?;
    Ok(true)
}

fn cleanup_content(id: &str) -> Status {
    let root = packages::root();
    let temporary = !launcher(&root, id, false)?;
    if temporary {
        // A previous adapter-only uninstall can leave a ZIP behind. Obtain a
        // verified helper without activating the program or redownloading the ZIP.
        packages::install(id)?;
    }
    let result = (|| {
        let mut child = packages::command(id)?
            .arg(std::process::id().to_string())
            .arg("--remove-content")
            .stdin(Stdio::null())
            .stdout(Stdio::null())
            .stderr(Stdio::piped())
            .spawn()
            .map_err(err)?;
        let deadline = std::time::Instant::now()
            + std::time::Duration::from_secs(if id == "camera" { 300 } else { 120 });
        loop {
            match child.try_wait() {
                Ok(Some(_)) => break,
                Ok(None) if std::time::Instant::now() < deadline => {
                    std::thread::sleep(std::time::Duration::from_millis(40));
                }
                failed => {
                    // This is only the private cleanup helper we just spawned.
                    let reason = failed.err().map(err).unwrap_or_else(|| {
                        "Превышено время удаления компонента. Повторите удаление.".into()
                    });
                    if let Err(e) = child.kill() {
                        return Err(format!("{reason} Не удалось остановить проверку: {e}"));
                    }
                    child.wait().map_err(err)?;
                    return Err(reason);
                }
            }
        }
        let report = child.wait_with_output().map_err(err)?;
        if !report.status.success() {
            let message: String = String::from_utf8_lossy(&report.stderr)
                .trim()
                .chars()
                .take(240)
                .collect();
            return Err(if message.is_empty() {
                "Закройте приложение и повторите удаление.".into()
            } else {
                message
            });
        }
        Ok(())
    })();
    if temporary {
        launcher(&root, id, true)?;
    }
    result
}

pub fn owner(key: &str) -> Option<&'static str> {
    index().iter().find(|a| a.key == key).map(|a| a.owner)
}

pub fn remove(id: &str, key: Option<&str>, keep_argus: bool) -> Status {
    let root = packages::root();
    if let Some(k) = key {
        if owner(k) != Some(id) {
            return Err("Неизвестный компонент".into());
        }
    }
    let uninstall = (key.is_none() || bundled_program(id)) && id != "retired";
    if uninstall {
        launcher(&root, id, false)?;
        profiles::preflight(&root, id)?;
        // Ask before removing any settings or models. A declined UAC prompt
        // leaves this module intact and the confirmation can be retried.
        if id == "camera" && camera_source_registered()? {
            cleanup_content(id)?;
        }
    }
    if key == Some("gigaam-v3") {
        profiles::remove_gigaam_cache(&root)?;
    }
    let mut archive = false;
    for a in index().iter().filter(|a| {
        let owns = a.owner == id
            || (id == "history" && a.key == "argus" && !keep_argus)
            || (id == "camera" && uninstall && a.owner == "retired");
        owns && key.is_none_or(|k| k == a.key)
    }) {
        if a.key == "argus" && keep_argus {
            continue;
        }
        if a.archive {
            archive |= regular(&root, a.path).map_err(err)?.is_some();
        } else {
            remove_file(&root, *a)?;
        }
    }
    if archive {
        cleanup_content(id)?;
    }
    if uninstall {
        profiles::remove(&root, id)?;
        launcher(&root, id, true)?;
    }
    Ok(())
}

pub fn refresh(app: &State, ui: &Hub) {
    let root = packages::root();
    ui.set_data_folder(root.display().to_string().into());
    let mut groups = Vec::<(Asset, u64)>::new();
    for a in index() {
        let size = match regular(&root, a.path) {
            Ok(None) => continue,
            Ok(Some((_, bytes))) => bytes,
            Err(e) => {
                ui.set_status(err(e).into());
                continue;
            }
        };
        if let Some((_, total)) = groups.iter_mut().find(|(b, _)| b.key == a.key) {
            *total += size;
        } else {
            groups.push((*a, size));
        }
    }
    let mut rows = Vec::new();
    for (a, total) in groups {
        let owner = CATALOG
            .iter()
            .find(|m| m.0 == a.owner)
            .map_or("Камера", |m| m.1);
        let title = format!("{} · {}", owner, a.label);
        let stop_id = if app.active(a.owner) {
            a.owner
        } else if a.key == "argus" && app.active("history") {
            "history"
        } else {
            ""
        };
        let disabled = !stop_id.is_empty() || app.stopping.contains_key(a.owner)
            || (a.key == "argus" && app.stopping.contains_key("history"));
        let amount = if total >= 1_048_576 {
            format!("{:.1} МиБ", total as f64 / 1_048_576.)
        } else {
            format!("{} КиБ", total.div_ceil(1024))
        };
        rows.push(StorageRow {
            key: a.key.into(),
            title: title.into(),
            size: amount.into(),
            blocked: disabled,
            whole: bundled_program(a.owner),
            stop_id: stop_id.into(),
            module_row: false,
        });
    }
    for module in CATALOG.iter().filter(|module| module.0 != "tasks") {
        let id = module.0;
        let Ok(file) = fs::symlink_metadata(packages::module(id)) else { continue };
        if !file.file_type().is_file() { continue; }
        let active = app.active(id);
        rows.push(StorageRow {
            key: id.into(), title: module.1.into(),
            size: format!("{} КиБ", file.len().div_ceil(1024)).into(),
            blocked: active || app.stopping.contains_key(id),
            stop_id: if active { id.into() } else { "".into() },
            whole: true,
            module_row: true,
        });
    }
    ui.set_storage_rows(Rc::new(slint::VecModel::from(rows)).into());
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn disabled_record_allows_retry_until_forget_commits() {
        let db = rusqlite::Connection::open_in_memory().unwrap();
        db.execute_batch(
            "CREATE TABLE prefs_v03(id TEXT PRIMARY KEY,enabled INTEGER);
             CREATE TABLE hotkeys(action TEXT PRIMARY KEY);
             INSERT INTO prefs_v03 VALUES('timer',0);
             INSERT INTO hotkeys VALUES('timer.key');
             CREATE TRIGGER retry BEFORE DELETE ON hotkeys BEGIN SELECT RAISE(ABORT,'busy');END;",
        )
        .unwrap();
        assert!(recorded(&db, "timer"));
        assert!(forget(&db, "timer").is_err());
        assert!(recorded(&db, "timer"));
        assert!(!recorded(&db, "wall"));
        db.execute_batch("DROP TRIGGER retry;").unwrap();
        forget(&db, "timer").unwrap();
        assert!(!recorded(&db, "timer"));
    }

    #[test]
    fn manifest_ownership() {
        let mut paths = std::collections::BTreeSet::new();
        let mut keys = std::collections::BTreeMap::new();
        for row in INDEX.lines() {
            let parts = row.split('\t').collect::<Vec<_>>();
            assert_eq!(parts.len(), 7);
            assert!(parts.iter().all(|p| !p.is_empty()));
            for p in [parts[3], parts[6]] {
                assert!(
                    !p.contains(['\\', ':']) && p.split('/').all(|c| !matches!(c, "" | "." | ".."))
                );
            }
        }
        for a in index() {
            assert!(paths.insert(a.path.to_lowercase()));
            assert!(a.owner == "retired" || CATALOG.iter().any(|m| m.0 == a.owner));
            assert!(
                a.bytes > 0 && a.hash.len() == 64 && a.hash.bytes().all(|n| n.is_ascii_hexdigit())
            );
            if let Some(prev) = keys.insert(a.key, a.owner) {
                assert_eq!(prev, a.owner)
            }
        }
        assert_eq!(extra_size("cat"), 8_529_535);
        assert_eq!(extra_size("wall"), 54_989_293);
        assert_eq!(extra_size("timer"), 0);
        assert_eq!(extra_size("pets"), 61_426_250);
        assert_eq!(extra_size("camera"), 284_335);
        let voice = index()
            .iter()
            .filter(|a| a.owner == "voice" && a.key != "translation-ru-en")
            .collect::<Vec<_>>();
        let converter = index()
            .iter()
            .filter(|a| a.owner == "convert")
            .collect::<Vec<_>>();
        assert_eq!(
            (voice.len(), voice.iter().map(|a| a.bytes).sum::<u64>()),
            (16, 4_897_901_283)
        );
        assert_eq!(
            index()
                .iter()
                .filter(|a| a.owner == "voice" && a.key == "translation-ru-en")
                .count(),
            13
        );
        assert_eq!(
            (
                converter.len(),
                converter.iter().map(|a| a.bytes).sum::<u64>()
            ),
            (2, 110_626_123)
        );
        assert_eq!(index().iter().filter(|a| a.owner == "retired").count(), 20);
    }
    #[test]
    fn cleanup_preserves_unknown_and_changed_data() {
        let home = std::env::temp_dir().join(format!("stools-clean-{}", std::process::id()));
        fs::create_dir(&home).unwrap();
        let folder = home.join("camera-models");
        fs::create_dir(&folder).unwrap();
        let part = Asset {
            owner: "retired",
            key: "test",
            label: "test",
            path: "camera-models/a",
            bytes: 3,
            hash: "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            archive: false,
        };
        let path = folder.join("a");
        fs::write(home.join("camera.json"), "user").unwrap();
        fs::write(&path, "xyz").unwrap();
        assert!(remove_file(&home, part).is_err());
        assert_eq!(fs::read(&path).unwrap(), b"xyz");
        assert!(regular(&home, "../other").is_err());
        fs::write(&path, "abc").unwrap();
        remove_file(&home, part).unwrap();
        remove_file(&home, part).unwrap();
        assert!(!path.exists());
        fs::write(folder.join("user.onnx"), "user").unwrap();
        retire(&home).unwrap();
        assert!(folder.join("user.onnx").is_file() && home.join("camera.json").is_file());
        assert!(fs::remove_dir_all(&home).is_ok());
    }
}
