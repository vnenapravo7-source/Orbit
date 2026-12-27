//! Only remove verified module assets. A full uninstall also clears the module's
//! own settings. Preserve saved media, imported originals and unrelated files.
use crate::{err, packages, Hub, State, Status, StorageRow, CATALOG};
use sha2::{Digest, Sha256};
use std::fs;
use std::io::{self, Read};
use std::os::windows::fs::{MetadataExt, OpenOptionsExt};
use std::path::{Component, Path, PathBuf};
use std::process::Stdio;
use std::rc::Rc;

mod profiles;
pub fn forget(db:&rusqlite::Connection,id:&str)->Status {
    profiles::forget(db,id)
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
        INDEX.lines().map(|line| {
            let mut fields = line.split('\t');
            let mut field = || fields.next().expect("invalid component descriptor");
            Asset {
                owner: field(), key: field(), label: field(), path: field(),
                bytes: field().parse().expect("component size"),
                hash: field(), archive: field() != "-",
            }
        }).collect()
    })
}

pub fn bundled_program(id: &str) -> bool {
    matches!(id, "cat" | "wall" | "pets" | "timer" | "desktop")
}

pub fn extra_size(id: &str) -> u64 {
    if !bundled_program(id) {
        return 0;
    }
    index().iter().filter(|a| a.owner == id).map(|a| a.bytes).sum()
}

fn plain(path: &Path) -> io::Result<fs::Metadata> {
    let m = path.symlink_metadata()?;
    if m.file_attributes() & 0x400 != 0 {
        return Err(io::Error::other(format!("Ссылка в каталоге компонентов · {}",path.display())));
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
    index().iter().filter(|a| a.owner == id).all(|a| {
        matches!(regular(&root, a.path), Ok(Some((_, len))) if len == a.bytes)
    })
}

fn remove_file(root: &Path, a: Asset) -> Status {
    let Some((path, bytes)) = regular(root, a.path).map_err(err)? else {return Ok(())};
    let changed = || format!("Файл изменён, поэтому оставлен на диске · {}",a.path);
    if bytes != a.bytes {
        return Err(changed());
    }
    // Permit a delete while the verified file is open, but no writer.
    let mut file = fs::OpenOptions::new().read(true).share_mode(1 | 4)
        .custom_flags(0x0020_0000).open(&path).map_err(err)?;
    let meta = file.metadata().map_err(err)?;
    if meta.file_attributes() & 0x400 != 0 || meta.len() != bytes {
        return Err(changed());
    }
    let mut hash = Sha256::new();
    let n = io::copy(&mut (&mut file).take(bytes + 1), &mut hash).map_err(err)?;
    if n != bytes || format!("{:x}", hash.finalize()) != a.hash {
        return Err(changed());
    }
    if regular(root, a.path).map_err(err)? != Some((path.clone(), bytes)) {
        return Err(changed());
    }
    fs::remove_file(path).map_err(err)
}

pub fn retire(root: &Path) -> Status {
    let mut failures = Vec::new();
    for a in index().iter().filter(|a| a.owner == "retired") {
        if let Err(e) = remove_file(root,*a) {
            failures.push(e);
        }
    }
    if failures.is_empty() {Ok(())} else {Err(failures.join(" · "))}
}

fn archive_cleanup(id: &str) -> Status {
    let path = packages::module(id);
    let temporary = !path.exists();
    if temporary {
        // A previous adapter-only uninstall can leave a ZIP behind. Obtain a
        // verified helper without activating the program or redownloading the ZIP.
        packages::install(id)?;
    }
    let result = (|| {
        let report = packages::command(id)?
            .arg(std::process::id().to_string()).arg("--remove-content")
            .stdin(Stdio::null()).stdout(Stdio::null()).stderr(Stdio::piped())
            .output().map_err(err)?;
        if !report.status.success() {
            let message: String = String::from_utf8_lossy(&report.stderr).trim().chars().take(240).collect();
            return Err(if message.is_empty() {"Закройте приложение и повторите удаление.".into()} else {message});
        }
        Ok(())
    })();
    if temporary {
        fs::remove_file(path).map_err(err)?;
    }
    result
}

pub fn owner(key: &str) -> Option<&'static str> {
    index().iter().find(|a| a.key == key).map(|a| a.owner)
}

pub fn remove(id: &str, key: Option<&str>, keep_argus: bool) -> Status {
    let root = packages::root();
    let uninstall = key.is_none() || bundled_program(id);
    let mut archive = false;
    for a in index().iter().filter(|a| {
        let owns=a.owner==id || (id=="history" && a.key=="argus" && !keep_argus);
        owns && key.is_none_or(|k| k==a.key)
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
        archive_cleanup(id)?;
    }
    if uninstall && id!="retired" {
        if packages::expected(id).is_none() {
            return Err("Неизвестный модуль".into());
        }
        let rel = format!("v{}/{id}.exe",env!("CARGO_PKG_VERSION"));
        profiles::remove(&root,id)?;
        if let Some((path,_))=regular(&root,&rel).map_err(err)? {
            fs::remove_file(path).map_err(err)?;
        }
    }
    Ok(())
}

pub fn refresh(app: &State, ui: &Hub) {
    let root=packages::root();
    ui.set_data_folder(root.display().to_string().into());
    let mut groups=Vec::<(Asset,u64)>::new();
    for a in index() {
        let size = match regular(&root,a.path) {
            Ok(None)=>continue,
            Ok(Some((_,bytes)))=>bytes,
            Err(e)=>{
                ui.set_status(err(e).into());
                continue
            }
        };
        if let Some((_,total))=groups.iter_mut().find(|(b,_)| b.key==a.key) {
            *total+=size;
        }else{
            groups.push((*a,size));
        }
    }
    let mut rows=Vec::new();
    for (a,total) in groups {
        let owner=CATALOG.iter().find(|m| m.0==a.owner).map_or("Камера",|m|m.1);
        let title=format!("{} · {}",owner,a.label);
        let disabled=app.active(a.owner) || app.stopping.contains_key(a.owner) ||
            (a.key=="argus" && (app.active("history") || app.stopping.contains_key("history")));
        let amount=if total>=1_048_576 {format!("{:.1} МиБ",total as f64/1_048_576.)}
            else {format!("{} КиБ",total.div_ceil(1024))};
        rows.push(StorageRow{
            key:a.key.into(), title:title.into(), size:amount.into(),
            blocked:disabled, whole:bundled_program(a.owner),
        });
    }
    ui.set_storage_rows(Rc::new(slint::VecModel::from(rows)).into());
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn manifest_ownership() {
        let mut paths=std::collections::BTreeSet::new();
        let mut keys=std::collections::BTreeMap::new();
        for row in INDEX.lines() {
            let parts=row.split('\t').collect::<Vec<_>>();
            assert_eq!(parts.len(),7);
            assert!(parts.iter().all(|p| !p.is_empty()));
            for p in [parts[3],parts[6]] {
                assert!(!p.contains(['\\',':']) && p.split('/').all(|c| !matches!(c,""|"."|"..")));
            }
        }
        for a in index() {
            assert!(paths.insert(a.path.to_lowercase()));
            assert!(a.owner=="retired"||CATALOG.iter().any(|m|m.0==a.owner));
            assert!(a.bytes>0&&a.hash.len()==64&&a.hash.bytes().all(|n|n.is_ascii_hexdigit()));
            if let Some(prev)=keys.insert(a.key,a.owner) {assert_eq!(prev,a.owner)}
        }
        assert_eq!(extra_size("cat"),12_457_493);
        assert_eq!(extra_size("wall"),54_989_293);
        assert_eq!(extra_size("camera"),0);
        assert_eq!(index().iter().filter(|a|a.owner=="retired").count(),14);
    }
    #[test]
    fn cleanup_preserves_unknown_and_changed_data() {
        let home=std::env::temp_dir().join(format!("stools-clean-{}",std::process::id()));
        fs::create_dir(&home).unwrap();
        let folder=home.join("camera-models");
        fs::create_dir(&folder).unwrap();
        let part=Asset{owner:"retired",key:"test",label:"test",path:"camera-models/a",
            bytes:3,hash:"ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",archive:false};
        let path=folder.join("a");
        fs::write(home.join("camera.json"),"user").unwrap();
        fs::write(&path,"xyz").unwrap();
        assert!(remove_file(&home,part).is_err());
        assert_eq!(fs::read(&path).unwrap(),b"xyz");
        assert!(regular(&home,"../other").is_err());
        fs::write(&path,"abc").unwrap();
        remove_file(&home,part).unwrap();
        remove_file(&home,part).unwrap();
        assert!(!path.exists());
        fs::write(folder.join("user.onnx"),"user").unwrap();
        retire(&home).unwrap();
        assert!(folder.join("user.onnx").is_file() && home.join("camera.json").is_file());
        assert!(fs::remove_dir_all(&home).is_ok());
    }
}
