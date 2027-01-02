//! Module-owned preferences and staging debris. Removal runs **after** the
//! module exits. Downloaded assets and archive members belong to storage.rs.
//! Never resolve addresses from configuration files, registry values or links.
use super::{index, plain};
use rusqlite::Connection;
use sha2::{Digest as _, Sha256};
use std::{
    fs,
    io::{self, Read},
    path::Path,
};

fn check_id(id: &str) -> Result<(), String> {
    if hub::core::available(id) && id.bytes().all(|c| c.is_ascii_lowercase()) {
        Ok(())
    } else {
        Err("Неизвестный модуль".into())
    }
}

/// Keep the database, global preferences and the other modules' bindings.
/// If a statement fails, roll back the complete set of changes.
pub(super) fn forget(db: &Connection, id: &str) -> Result<(), String> {
    check_id(id)?;
    let run = || -> rusqlite::Result<()> {
        let tx = db.unchecked_transaction()?;
        tx.execute("DELETE FROM prefs_v03 WHERE id=?1", [id])?;
        if tx.query_row("SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE name='module_errors' AND type='table')",
            [], |row| row.get::<_, bool>(0))? {
            tx.execute("DELETE FROM module_errors WHERE id=?1", [id])?;
        }
        tx.execute(
            "DELETE FROM hotkeys WHERE action GLOB ?1",
            [format!("{id}.*")],
        )?;
        match id {
            "audio" => {
                tx.execute_batch(
                    "DELETE FROM settings WHERE id IN ('auto','limit');
                     DELETE FROM preferred WHERE flow IN ('in','out');
                     DELETE FROM profiles WHERE device IN ('global','user:global','presets:global')
                        OR device GLOB 'in:*' OR device GLOB 'out:*'
                        OR device GLOB 'user:in:*' OR device GLOB 'user:out:*'
                        OR device GLOB 'presets:in:*' OR device GLOB 'presets:out:*';",
                )?;
                if tx.query_row(
                    "SELECT EXISTS(SELECT 1 FROM sqlite_master
                       WHERE type='table' AND name='audio_routing')",
                    [],
                    |row| row.get::<_, bool>(0),
                )? {
                    tx.execute("DELETE FROM audio_routing WHERE id=1", [])?;
                }
            }
            "voice" => {
                tx.execute("DELETE FROM hotkeys WHERE action GLOB 'layout.*'", [])?;
            }
            "battery" => tx.execute_batch(
                "DELETE FROM settings WHERE id IN ('battery.widget','battery.scale',
                    'battery.widget.x','battery.widget.y','battery.widget.topmost')
                    OR id GLOB 'battery.hide/hid:*' OR id GLOB 'battery.hide/BTH*'
                    OR id GLOB 'battery.icon/hid:*' OR id GLOB 'battery.icon/BTH*';
                 DELETE FROM names WHERE device GLOB 'hid:*' OR device GLOB 'BTH*';",
            )?,
            "brightness" => tx.execute_batch(
                "DELETE FROM settings WHERE id IN ('sync','step','brightness.panel.scale',
                    'brightness.panel.x','brightness.panel.y')
                    OR id GLOB 'lo/ddc:*' OR id GLOB 'hi/ddc:*'
                    OR id GLOB 'lo/panel:*' OR id GLOB 'hi/panel:*'
                    OR id GLOB 'lo/shade:*' OR id GLOB 'hi/shade:*';
                 DELETE FROM names WHERE device GLOB 'ddc:*' OR device GLOB 'panel:*'
                    OR device GLOB 'shade:*';",
            )?,
            "desktop" => {
                tx.execute("DELETE FROM settings WHERE id='smooth-full'", [])?;
            }
            _ => {}
        }
        tx.commit()
    };
    run().map_err(|e| format!("Не удалось удалить настройки модуля {id}: {e}"))
}

// Only names written by the respective adapters. The second field is the
// extension used when atomically saving <name>.<Guid:N>.<extension>.
fn files(id: &str) -> &'static [(&'static str, &'static str)] {
    match id {
        "battery" => &[
            ("battery-history.sqlite", ""),
            ("battery-history.sqlite-wal", ""),
            ("battery-history.sqlite-shm", ""),
            ("battery-history.sqlite-journal", ""),
        ],
        "desktop" => &[
            ("desktop.txt", ""),
            ("Smooth/config.toml", "new"),
            ("Smooth/config.broken.toml", ""),
            ("Smooth/mode.txt", ""),
            ("Smooth/crash.txt", ""),
            ("Smooth/claude-line.txt", ""),
        ],
        "cat" => &[("sphynx-settings.json", ""), ("sphynx.json", "")],
        "pets" => &[("pets-settings.json", "")],
        "weather" => &[("weather.json", "new")],
        "history" => &[
            ("metrics-overlay.json", "part"),
            ("activity.log", ""),
            ("history.options", "part"),
            ("history-alerts.txt", "part"),
            ("history.off", ""),
        ],
        "cooling" => &[
            ("cooling-settings.json", "new"),
            ("cooling-presets.json", "new"),
            ("lighting-presets.json", "new"),
        ],
        "home" => &[
            ("home-favorites.txt", "tmp"),
            ("home-hidden.txt", "tmp"),
            ("home-oauth.protected", "tmp"),
        ],
        "wall" => &[("wall.json", "new"), ("AsciiLive/mode.txt", "")],
        "voice" => &[
            ("voice-models/preferences.txt", "tmp"),
            ("layout-hints.txt", "tmp"),
            ("layout-auto.txt", "tmp"),
            ("translation.json", "tmp"),
        ],
        "layout" => &[
            ("text-templates.json", "tmp"),
            ("layout-hints.txt", "tmp"),
            ("layout-auto.txt", "tmp"),
            ("translation.json", "tmp"),
            ("layout-meetings.json", "tmp"),
            ("Browser/policy.json", "tmp"),
            ("Browser/manifest.json", ""),
            ("Browser/page.js", ""),
            ("Browser/language.js", ""),
            ("Browser/popup.js", ""),
            ("Browser/popup.html", ""),
            ("Browser/popup.css", ""),
        ],
        "capture" => &[("capture-folder.txt", "part")],
        "camera" => &[
            ("camera.json", "tmp"),
            ("camera-presets.json", "tmp"),
            ("sTools.Camera.ico", "new"),
        ],
        "studio" => &[("studio.json", "tmp")],
        "radial" => &[("radial-menu.json", "part")],
        "clicker" => &[("clicker-settings.json", "part")],
        "timer" => &[
            ("timer-presets.json", ""),
            ("timer-presets.json.part", ""),
            ("TaskTimer/window.json", ""),
            ("TaskTimer/data.json", ""),
            ("TaskTimer/data.json.tmp", ""),
            ("TaskTimer/1.0.0.zip", "new"),
            ("TaskTimer/Fork/Timer.exe", "new"),
            ("TaskTimer/Fork/Microsoft.Web.WebView2.Core.dll", "new"),
            ("TaskTimer/Fork/Microsoft.Web.WebView2.WinForms.dll", "new"),
            ("TaskTimer/Fork/WebView2Loader.dll", "new"),
            ("TaskTimer/Fork/www/index.html", "new"),
            ("TaskTimer/Fork/www/app.js", "new"),
            ("TaskTimer/Fork/www/styles.css", "new"),
        ],
        _ => &[],
    }
}

fn hex(name: &str, width: usize) -> bool {
    name.len() == width && name.bytes().all(|c| c.is_ascii_hexdigit())
}

fn guid(name: &str) -> bool {
    // All adapters use Guid.NewGuid().ToString("N") for transient names.
    hex(name, 32)
        && name.as_bytes()[12] == b'4'
        && matches!(name.as_bytes()[16], b'8' | b'9' | b'a' | b'b')
}

fn staged(name: &str, target: &str, extension: &str) -> bool {
    let Some(rest) = name.strip_prefix(target).and_then(|s| s.strip_prefix('.')) else {
        return false;
    };
    if extension.is_empty() {
        return guid(rest); // LocalSpeech stages without an extension.
    }
    rest.split_once('.')
        .is_some_and(|(key, ext)| ext == extension && guid(key))
}

fn pid(s: &str) -> bool {
    !s.starts_with('0') && s.bytes().all(|b| b.is_ascii_digit()) && s.parse::<u32>().is_ok()
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum Action<'a> {
    Keep,
    Folder,
    WebView,
    File,
    EmptyMarker,
    Digest(&'a str),
}

use Action::*;

const CURRENT: &str = concat!("v", env!("CARGO_PKG_VERSION"));

fn previous(version: &str, id: &str) -> Option<&'static str> {
    let &(_, entries) = RELEASES.iter().find(|(v, _)| *v == version)?;
    entries.lines().find_map(|line| {
        let (hash, name) = line.split_once("  ")?;
        (name.strip_suffix(".exe") == Some(id)).then_some(hash)
    })
}

fn package(id: &str, version: &str, name: &str) -> Action<'static> {
    let Some(base) = name.strip_prefix(id).and_then(|s| s.strip_prefix('.')) else {
        return Keep;
    };
    if base == "exe" {
        // The current launcher is already handled by storage.rs.
        return previous(version, id).map_or(Keep, Digest);
    }
    // Both current and previously released camera packages can leave
    // process-scoped hotkey files. Unknown version directories are skipped.
    if id == "camera"
        && (version == CURRENT || previous(version, id).is_some())
        && (base.strip_suffix(".keys").is_some_and(pid)
            || base
                .strip_suffix(".keys-new")
                .and_then(|s| s.split_once('.'))
                .is_some_and(|(child, hub)| pid(child) && pid(hub)))
    {
        return File;
    }
    if base == "startup.txt"
        || base
            .split_once('.')
            .is_some_and(|(p, ext)| pid(p) && matches!(ext, "gz" | "part"))
    {
        return File;
    }
    Keep
}

fn speech_file(name: &str) -> bool {
    matches!(
        name,
        "whisper-cli.exe"
            | "parakeet-cli.exe"
            | "whisper.dll"
            | "parakeet.dll"
            | "onnxruntime.dll"
            | "onnxruntime_providers_shared.dll"
            | "sherpa-onnx-c-api.dll"
            | "ggml.dll"
            | "ggml-base.dll"
    ) || name
        .strip_prefix("ggml-cpu-")
        .and_then(|s| s.strip_suffix(".dll"))
        .is_some_and(|s| {
            !s.is_empty()
                && s.bytes()
                    .all(|c| c.is_ascii_lowercase() || c.is_ascii_digit())
        })
}

fn clock(s: &str) -> bool {
    s.len() == 6
        && s.bytes().all(|c| c.is_ascii_digit())
        && &s[..2] < "24"
        && &s[2..4] < "60"
        && &s[4..] < "60"
}

fn date(s: &str) -> bool {
    if s.len() != 8 || !s.bytes().all(|c| c.is_ascii_digit()) {
        return false;
    }
    let y = s[..4].parse::<u32>().unwrap_or(0);
    let limit = match &s[4..6] {
        "02" if y % 4 == 0 && (y % 100 != 0 || y % 400 == 0) => "29",
        "02" => "28",
        "04" | "06" | "09" | "11" => "30",
        "01" | "03" | "05" | "07" | "08" | "10" | "12" => "31",
        _ => return false,
    };
    y > 0 && &s[6..] >= "01" && &s[6..] <= limit
}

fn hour_file(name: &str) -> bool {
    name.split_once('.').is_some_and(|(stamp, ext)| {
        matches!(ext, "tsv" | "perf")
            && stamp.len() == 10
            && stamp.bytes().all(|c| c.is_ascii_digit())
            && date(&stamp[..8])
            && &stamp[8..] < "24"
    })
}

fn smooth_image(name: &str) -> bool {
    // Smooth 0.6.0 keep_picture: stash/<16 hex>/<localized label> yyyy-MM-dd HHmmss.png
    let Some((head, ext)) = name.rsplit_once('.') else {
        return false;
    };
    let Some((head, time)) = head.rsplit_once(' ') else {
        return false;
    };
    let Some((label, day)) = head.rsplit_once(' ') else {
        return false;
    };
    matches!(ext, "png" | "tmp")
        && matches!(
            label,
            "Picture"
                | "Screenshot"
                | "Obrázek"
                | "Snímek"
                | "Bild"
                | "Imagen"
                | "Captura"
                | "Image"
                | "Capture d'écran"
                | "Kép"
                | "Képernyőkép"
                | "Immagine"
                | "画像"
                | "スクリーンショット"
                | "그림"
                | "스크린샷"
                | "Obraz"
                | "Zrzut ekranu"
                | "Imagem"
                | "Captura de tela"
                | "Изображение"
                | "Снимок экрана"
                | "Resim"
                | "Ekran alıntısı"
                | "Hình ảnh"
                | "Chụp màn hình"
                | "图片"
                | "截图"
                | "圖片"
                | "螢幕截圖"
        )
        && clock(time)
        && day.len() == 10
        && day.as_bytes()[4] == b'-'
        && day.as_bytes()[7] == b'-'
        && date(&day.replace('-', ""))
}

fn smooth(dir: &str, name: &str) -> Action<'static> {
    match dir {
        "Smooth" => {
            if matches!(name, "calendars" | "stash") {
                return Folder;
            }
            if name == "config.tmp"
                || name.split_once('.').is_some_and(|(stem, ext)| {
                    matches!(
                        stem,
                        "todos" | "events" | "screen" | "stash" | "timer" | "claude" | "update"
                    ) && matches!(ext, "json" | "bad" | "tmp")
                })
            {
                return File;
            }
        }
        "Smooth/calendars"
            if name
                .split_once('.')
                .is_some_and(|(key, ext)| hex(key, 16) && matches!(ext, "ics" | "tmp")) =>
        {
            return File
        }
        "Smooth/stash" if hex(name, 16) => return Folder,
        _ if dir
            .strip_prefix("Smooth/stash/")
            .is_some_and(|s| hex(s, 16))
            && smooth_image(name) =>
        {
            return File
        }
        _ => {}
    }
    Keep
}

const CAT: &str = "KuroCat/Profile/kuro-cat-pet";
const SKINS: [(&str, &str); 3] = [
    (
        "Sphynx-Portrait.json",
        "a5d98453a8d8063f39930f394695c934de5c984376ca09e173474b5b18948b7f",
    ),
    (
        "Sphynx-Backup.json",
        "1a09f0859abb942726255f4419751432fd23641bf8ade00210adc218e56c4398",
    ),
    (
        "Sphynx-Upright.json",
        "2cb67e65c43952f3a4c90251bad6030ebb6a4b4da17e0c4885dac17a36a0ce28",
    ),
];

fn cat_settings(name: &str) -> bool {
    let Some((stem, ext)) = name.split_once('.') else {
        return false;
    };
    if !matches!(
        stem,
        "settings"
            | "cats"
            | "fishing"
            | "knitting"
            | "activity_stats"
            | "companion_memory"
            | "aquarium"
            | "piano_scores"
            | "piano_history"
            | "wardrobe"
    ) {
        return false;
    }
    // KuroCat's own fallback copies are read on start if the main JSON is gone.
    matches!(ext, "json" | "json.bak" | "json.tmp" | "tmp")
        || ext
            .strip_prefix("json.")
            .and_then(|s| s.strip_suffix(".tmp"))
            .and_then(|s| s.split_once('.'))
            .is_some_and(|(p, seq)| {
                pid(p) && seq.bytes().all(|b| b.is_ascii_digit()) && seq.parse::<u64>().is_ok()
            })
}

fn cat<'n>(dir: &str, name: &'n str) -> Action<'n> {
    if dir.is_empty() {
        let Some(rest) = name.strip_prefix("sphynx-") else {
            return Keep;
        };
        let Some((prefix, ext)) = rest.split_once('.') else {
            return Keep;
        };
        if !hex(prefix, 16) {
            return Keep;
        }
        if ext == "json" {
            // The former adapter used the first 8 bytes of the SHA of the actual
            // data for cached wardrobe copies, including user-imported skins.
            return Digest(prefix);
        }
        if staged(ext, "json", "part")
            && SKINS
                .iter()
                .any(|(_, sha)| sha[..16].eq_ignore_ascii_case(prefix))
        {
            return File;
        }
    }
    if dir == "KuroCat/Profile" && name == "WebView2" {
        return WebView;
    }
    if dir == CAT {
        return match name {
            "dropin-packs"
            | "wardrobe-skins"
            | "wardrobe-accessories"
            | "wardrobe-thumbs"
            | "skills"
            | "dsh-plugin"
            | "opencode-plugin" => Folder,
            "kurocat.wake" | "crash.log" | "privacy.log" | ".first-run-pending" => File,
            _ if cat_settings(name) || staged(name, "settings.json", "new") => File,
            _ => Keep, // including exports/ and unknown user files
        };
    }
    let Some(folder) = dir.strip_prefix(CAT).and_then(|s| s.strip_prefix('/')) else {
        return Keep;
    };
    match folder {
        "dropin-packs" => {
            let original = name
                .strip_prefix("sTools-r5-0-")
                .or_else(|| name.strip_prefix("sTools-r5-1-"));
            let source = original.unwrap_or(name);
            for (file, sha) in SKINS {
                if source.strip_suffix(".imported").unwrap_or(source) == file {
                    return Digest(sha);
                }
                if original.is_some() && staged(source, file, "new") {
                    return File;
                }
            }
            Keep
        }
        "wardrobe-skins" | "wardrobe-accessories"
            if name.ends_with(".json") || name.ends_with(".json.tmp") =>
        {
            File
        }
        "wardrobe-thumbs" if name.ends_with(".thumb") || name.ends_with(".thumb.tmp") => File,
        "dsh-plugin"
            if matches!(
                name,
                "package.json" | "index.js" | "cordis.patch.yml" | "dsh-kurocat.tgz"
            ) =>
        {
            File
        }
        "opencode-plugin" if name == "kurocat.js" => File,
        "skills" if matches!(name, "installed.json" | "reminders.json") => File,
        "skills" if matches!(name, "packs" | "storage") => Folder,
        "skills/packs" if name.ends_with(".kcskill.json") => File,
        "skills/storage" if name.ends_with(".json") => File,
        _ => Keep,
    }
}

fn ffmpeg(name: &str) -> Action<'static> {
    let Some((nonce, rest)) = name.split_once('.') else {
        return Keep;
    };
    if !guid(nonce) {
        return Keep;
    }
    if rest == "zip" {
        return Digest("b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd");
    }
    if staged(rest, "zip", "part") {
        File
    } else {
        Keep
    }
}

fn ancestor(path: &str, known: &str) -> bool {
    known.strip_prefix(path).is_some_and(|s| s.starts_with('/'))
}

fn gigaam_file(name: &str) -> Action<'_> {
    let owned = [
        "model.int8.onnx",
        "tokens.txt",
        "onnxruntime.dll",
        "onnxruntime_providers_shared.dll",
        "sherpa-onnx-c-api.dll",
    ]
    .iter()
    .any(|base| name == *base || staged(name, base, ""));
    if owned {
        File
    } else {
        Keep
    }
}

fn choose<'n>(id: &str, dir: &str, name: &'n str, path: &str) -> Action<'n> {
    if id == "gigaam-v3" {
        return match (dir, name) {
            ("", "voice-models") | ("voice-models", "gigaam-v3-data") => Folder,
            ("voice-models/gigaam-v3-data", _) => gigaam_file(name),
            _ => Keep,
        };
    }
    if dir.is_empty() && (name == CURRENT || previous(name, id).is_some()) {
        return Folder;
    }
    if dir == CURRENT || (dir.starts_with('v') && previous(dir, id).is_some()) {
        return package(id, dir, name);
    }
    for &(file, ext) in files(id) {
        if path == file || !ext.is_empty() && staged(path, file, ext) {
            return File;
        }
        if ancestor(path, file) {
            return Folder;
        }
    }
    for asset in index()
        .iter()
        .filter(|a| a.owner == id || (id == "camera" && a.owner == "retired"))
    {
        // Argus is shared. storage.rs decides its lifetime after checking both owners.
        if asset.path.starts_with("Argus/") {
            continue;
        }
        if ancestor(path, asset.path) {
            return Folder;
        }
        let ext = match id {
            "camera" => "download",
            "voice" if asset.key == "translation-ru-en" => "part",
            "voice" => "",
            _ => "part",
        };
        if staged(path, asset.path, ext) {
            return File;
        }
        if asset.key == "translation-ru-en" && staged(path, asset.path, "new") {
            return File;
        }
    }
    match (id, dir) {
        ("history", "") if name == "history" => Folder,
        ("history", "history") if hour_file(name) => File,
        ("tasks", "") if staged(name, "tasks-blocks.json", "part") => File,
        ("brightness", "") if name == "duplicate-edid" => Folder,
        ("brightness", "duplicate-edid") if hex(name, 64) => EmptyMarker,
        ("desktop", _) => smooth(dir, name),
        ("cat", _) if path == CAT || ancestor(path, CAT) => Folder,
        ("cat", _) => cat(dir, name),
        ("timer", "TaskTimer") if name == ".webview2" => WebView,
        ("voice", "voice-models") if guid(name) || name == "gigaam-v3-data" => Folder,
        ("voice", "voice-models/gigaam-v3-data") => gigaam_file(name),
        ("voice", _)
            if dir.strip_prefix("voice-models/").is_some_and(guid) && speech_file(name) =>
        {
            File
        }
        ("convert", "convert/ffmpeg-9.1") => ffmpeg(name),
        _ => Keep,
    }
}

// Open the directory itself, without traversing a junction. On Windows deny
// rename/delete sharing until its children are processed. Delete by the same
// handle that was inspected, so a replacement at this path cannot be removed.
fn open(path: &Path, directory: bool, delete: bool, read: bool) -> io::Result<fs::File> {
    fn validate(m: &fs::Metadata, directory: bool) -> io::Result<()> {
        if m.file_type().is_symlink() || !(if directory { m.is_dir() } else { m.is_file() }) {
            return Err(invalid("Неожиданный тип файла или ссылка"));
        }
        Ok(())
    }
    validate(&plain(path)?, directory)?;
    #[cfg(windows)]
    {
        use std::os::windows::{fs::OpenOptionsExt, io::AsRawHandle};
        use windows::Win32::{
            Foundation::HANDLE,
            Storage::FileSystem::{
                GetFileInformationByHandle, BY_HANDLE_FILE_INFORMATION, DELETE,
                FILE_ATTRIBUTE_REPARSE_POINT, FILE_FLAG_BACKUP_SEMANTICS,
                FILE_FLAG_OPEN_REPARSE_POINT, FILE_GENERIC_READ, FILE_READ_ATTRIBUTES,
                FILE_SHARE_READ, FILE_SHARE_WRITE,
            },
        };
        let mut access = FILE_READ_ATTRIBUTES.0;
        if delete {
            access |= DELETE.0;
        }
        if read {
            access |= FILE_GENERIC_READ.0;
        }
        let mut flags = FILE_FLAG_OPEN_REPARSE_POINT.0;
        let mut share = FILE_SHARE_READ.0;
        if directory {
            flags |= FILE_FLAG_BACKUP_SEMANTICS.0;
            share |= FILE_SHARE_WRITE.0;
        }
        let file = fs::OpenOptions::new()
            .access_mode(access)
            .share_mode(share)
            .custom_flags(flags)
            .open(path)?;
        let mut info = BY_HANDLE_FILE_INFORMATION::default();
        // SAFETY: the File owns the handle throughout the call.
        unsafe { GetFileInformationByHandle(HANDLE(file.as_raw_handle()), &mut info) }
            .map_err(|e| io::Error::other(e.to_string()))?;
        if info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT.0 != 0
            || (!directory && info.nNumberOfLinks != 1)
        {
            return Err(invalid("Небезопасная ссылка в данных модуля"));
        }
        validate(&file.metadata()?, directory)?;
        Ok(file)
    }
    #[cfg(not(windows))]
    {
        let _ = (delete, read);
        let file = fs::File::open(path)?;
        let meta = file.metadata()?;
        validate(&meta, directory)?;
        #[cfg(unix)]
        if !directory && std::os::unix::fs::MetadataExt::nlink(&meta) != 1 {
            return Err(invalid("Несколько ссылок на файл"));
        }
        Ok(file)
    }
}

#[cfg(windows)]
fn unlink(handle: fs::File, _: &Path, _: bool) -> io::Result<()> {
    use std::{mem::size_of_val, os::windows::io::AsRawHandle};
    use windows::Win32::{
        Foundation::HANDLE,
        Storage::FileSystem::{
            FileDispositionInfo, SetFileInformationByHandle, FILE_DISPOSITION_INFO,
        },
    };
    let info = FILE_DISPOSITION_INFO { DeleteFile: true };
    // SAFETY: the handle has DELETE access, and info points to the exact structure
    // requested by FileDispositionInfo. Never fall back to a second path lookup.
    unsafe {
        SetFileInformationByHandle(
            HANDLE(handle.as_raw_handle()),
            FileDispositionInfo,
            std::ptr::addr_of!(info).cast(),
            size_of_val(&info) as u32,
        )
    }
    .map_err(|e| io::Error::other(e.to_string()))
}

#[cfg(not(windows))]
fn unlink(_: fs::File, path: &Path, directory: bool) -> io::Result<()> {
    if directory {
        fs::remove_dir(path)
    } else {
        fs::remove_file(path)
    }
}

fn invalid(message: &str) -> io::Error {
    io::Error::new(io::ErrorKind::InvalidData, message)
}

fn file_hash(file: &mut fs::File, len: u64) -> io::Result<String> {
    let mut sha = Sha256::new();
    let mut buffer = [0; 32 * 1024];
    let mut stream = file.take(len + 1);
    let mut total = 0;
    loop {
        let n = stream.read(&mut buffer)?;
        if n == 0 {
            break;
        }
        total += n as u64;
        sha.update(&buffer[..n]);
    }
    if total != len {
        return Err(invalid("Размер файла изменился"));
    }
    Ok(format!("{:x}", sha.finalize()))
}

fn matches_hash(file: &mut fs::File, expected: &str) -> io::Result<bool> {
    let len = file.metadata()?.len();
    let max = if expected.len() == 16 {
        12_000_000
    } else {
        119_467_219
    };
    if len == 0 || len > max {
        return Ok(false);
    }
    let hash = file_hash(file, len)?;
    // Sphynx.Dress turns activateOnImport off when restoring a non-default skin.
    if expected == SKINS[0].1
        && hash == "7ce8b910de9a9ef0f97c60ef998ca4f91a740724a5c9228be63924d35205c634"
    {
        return Ok(true);
    }
    Ok(matches!(expected.len(), 16 | 64) && hash[..expected.len()].eq_ignore_ascii_case(expected))
}

/// Use the same non-renamable handle for hashing and deletion of each package.
/// Keep every parent directory open until the last filesystem operation.
pub(super) fn checked(
    root: &Path,
    relative: &str,
    bytes: Option<u64>,
    digest: &str,
    erase: bool,
) -> io::Result<bool> {
    let mut parents = vec![open(root, true, false, false)?];
    let mut path = root.to_path_buf();
    let mut parts = relative.split('/').peekable();
    while let Some(part) = parts.next() {
        if !safe_leaf(part) {
            return Err(invalid("Недопустимый путь компонента"));
        }
        path.push(part);
        let last = parts.peek().is_none();
        let mut handle = match open(&path, !last, last && erase, last) {
            Err(e) if e.kind() == io::ErrorKind::NotFound => return Ok(false),
            other => other?,
        };
        if !last {
            parents.push(handle);
            continue;
        }
        let len = handle.metadata()?.len();
        let size_ok = bytes.map_or(len <= 32 * 1024 * 1024, |n| len == n);
        if !size_ok || file_hash(&mut handle, len)? != digest {
            return Err(invalid(&format!(
                "Файл изменён, поэтому оставлен на диске · {relative}"
            )));
        }
        if erase {
            unlink(handle, &path, false)?;
        }
        return Ok(true);
    }
    Err(invalid("Не указан файл компонента"))
}

fn safe_leaf(s: &str) -> bool {
    let stem = s
        .split('.')
        .next()
        .unwrap_or("")
        .trim_end()
        .to_ascii_uppercase();
    let port = stem
        .strip_prefix("COM")
        .or_else(|| stem.strip_prefix("LPT"));
    !matches!(
        stem.as_str(),
        "AUX" | "NUL" | "CON" | "CONIN$" | "CONOUT$" | "PRN" | "CLOCK$"
    ) && !port.is_some_and(|n| {
        matches!(n, "¹" | "²" | "³") || (n.len() == 1 && n.as_bytes()[0].is_ascii_digit())
    }) && !s.is_empty()
        && !s.ends_with('.')
        && !s.ends_with(' ')
        && !s.chars().any(|c| {
            c.is_control() || matches!(c, '/' | '\\' | ':' | '*' | '?' | '"' | '<' | '>' | '|')
        })
}

// Only two explicitly private, module-specific WebView2 profiles. Never recurse
// into an arbitrary folder named "cache", follow a user path, or delete exports.
fn webview(name: &str, entry: &fs::DirEntry) -> io::Result<Action<'static>> {
    let lower = name.to_ascii_lowercase();
    if matches!(
        lower.as_str(),
        "exports" | "backups" | "recordings" | "documents" | "downloads"
    ) || lower.rsplit_once('.').is_some_and(|(_, ext)| {
        matches!(
            ext,
            "pdf"
                | "doc"
                | "docx"
                | "xlsx"
                | "pptx"
                | "odt"
                | "csv"
                | "tsv"
                | "zip"
                | "7z"
                | "rar"
                | "mp4"
                | "mov"
                | "mkv"
                | "avi"
                | "wav"
                | "mp3"
                | "strec"
                | "stcam"
                | "jpeg"
                | "jpg"
                | "heic"
                | "png"
                | "bmp"
                | "gif"
                | "webp"
                | "bak"
        )
    }) {
        return Ok(Keep);
    }
    Ok(if entry.file_type()?.is_dir() {
        WebView
    } else {
        File
    })
}

struct Sweep<'a> {
    id: &'a str,
    apply: bool,
    budget: usize,
}

impl Sweep<'_> {
    fn visit(&mut self, here: &Path, dir: &str, private: bool, depth: usize) -> io::Result<()> {
        if depth > 48 || dir.len() > 4096 {
            return Err(invalid("Слишком глубокий каталог настроек"));
        }
        // Other modules may be running from the same version directory. Do not
        // ask for DELETE on ancestor directories merely to inspect their files.
        let folder = open(here, true, false, false)?;
        if depth == 0 && self.id == "tasks" {
            // The journal is the only recovery mechanism for explicit ACL rules.
            match fs::symlink_metadata(here.join("tasks-blocks.json")) {
                Err(e) if e.kind() == io::ErrorKind::NotFound => {}
                Err(e) => return Err(e),
                Ok(_) => {
                    return Err(invalid(
                        "Сначала снимите запреты запуска в разделе «Процессы»",
                    ))
                }
            }
        }
        // Close the enumerator before deleting entries or their parent.
        let mut names = Vec::new();
        for entry in fs::read_dir(here)? {
            let entry = entry?;
            self.budget = self
                .budget
                .checked_sub(1)
                .ok_or_else(|| invalid("Слишком много объектов в хранилище"))?;
            let Ok(name) = entry.file_name().into_string() else {
                continue;
            };
            let rel = if dir.is_empty() {
                name.clone()
            } else {
                format!("{dir}/{name}")
            };
            let action = if private {
                webview(&name, &entry)?
            } else {
                choose(self.id, dir, &name, &rel)
            };
            if action == Keep {
                continue;
            }
            if !safe_leaf(&name) {
                return Err(invalid("Недопустимое имя файла модуля"));
            }
            names.push(name);
        }
        for name in names {
            let rel = if dir.is_empty() {
                name.clone()
            } else {
                format!("{dir}/{name}")
            };
            let path = here.join(&name);
            let action = if private {
                if plain(&path)?.is_dir() {
                    WebView
                } else {
                    File
                }
            } else {
                choose(self.id, dir, &name, &rel)
            };
            if matches!(action, Folder | WebView) {
                self.visit(&path, &rel, action == WebView, depth + 1)?;
                continue;
            }
            let mut handle = open(&path, false, true, matches!(action, Digest(_)))?;
            if !self.apply {
                continue;
            }
            let ok = match action {
                File => true,
                EmptyMarker => handle.metadata()?.len() == 0,
                Digest(hash) => matches_hash(&mut handle, hash)?,
                _ => false,
            };
            if ok {
                unlink(handle, &path, false)?;
            }
        }
        if self.apply && depth != 0 && fs::read_dir(here)?.next().transpose()?.is_none() {
            drop(folder);
            // The parent stays pinned. With DELETE access, opening another
            // enumerator here fails on Windows (ERROR_SHARING_VIOLATION).
            // FileDispositionInfo rejects a directory that is no longer empty.
            let empty = open(here, true, true, false)?;
            unlink(empty, here, true)?;
        }
        Ok(())
    }
}

pub(super) fn preflight(root: &Path, id: &str) -> Result<(), String> {
    check_id(id)?;
    sweep(root, id, false)
}

pub(super) fn remove(root: &Path, id: &str) -> Result<(), String> {
    preflight(root, id)?;
    sweep(root, id, true)
}

pub(super) fn remove_gigaam_cache(root: &Path) -> Result<(), String> {
    sweep(root, "gigaam-v3", false)?;
    sweep(root, "gigaam-v3", true)
}

fn sweep(root: &Path, id: &str, apply: bool) -> Result<(), String> {
    if !root.is_absolute()
        || root.parent().is_none()
        || root
            .components()
            .any(|p| matches!(p, std::path::Component::ParentDir))
    {
        return Err("Недопустимый путь к данным sTools".into());
    }
    match fs::symlink_metadata(root) {
        Err(e) if e.kind() == io::ErrorKind::NotFound => return Ok(()),
        Err(e) => return Err(e.to_string()),
        Ok(_) => {}
    }
    // Reject links, active blocks and locked files before the first deletion.
    // Re-open with the same checks for the mutation pass. WebView2 processes
    // can still hold their profile briefly after the owning module has exited.
    for attempt in 0..=4 {
        let result = Sweep {
            id,
            apply,
            budget: 120_000,
        }
        .visit(root, "", false, 0);
        match result {
            Ok(()) => return Ok(()),
            Err(e)
                if attempt < 4
                    && (matches!(e.raw_os_error(), Some(32 | 33))
                        || matches!(
                            e.kind(),
                            io::ErrorKind::NotFound | io::ErrorKind::PermissionDenied
                        )) =>
            {
                std::thread::sleep(std::time::Duration::from_millis(80 << attempt));
            }
            Err(e) => return Err(format!("Не удалось очистить данные модуля {id}: {e}")),
        }
    }
    Err("Данные модуля заняты".into())
}

// Literal packages.sha256 from previous published versions.
// Version names, module names and hashes must all match. No earlier folder
// gets imported, and a replaced program or a build we don't know is left alone.
const RELEASES: &[(&str, &str)] = &[
    (
        "v0.5.13",
        include_str!("../../assets/manifests/v0.5.13.sha256"),
    ),
    (
        "v0.5.12",
        include_str!("../../assets/manifests/v0.5.12.sha256"),
    ),
    (
        "v0.5.11",
        include_str!("../../assets/manifests/v0.5.11.sha256"),
    ),
    (
        "v0.5.10",
        include_str!("../../assets/manifests/v0.5.10.sha256"),
    ),
    (
        "v0.5.9",
        include_str!("../../assets/manifests/v0.5.9.sha256"),
    ),
    (
        "v0.5.8",
        include_str!("../../assets/manifests/v0.5.8.sha256"),
    ),
    (
        "v0.5.7",
        include_str!("../../assets/manifests/v0.5.7.sha256"),
    ),
    (
        "v0.5.6",
        include_str!("../../assets/manifests/v0.5.6.sha256"),
    ),
    (
        "v0.5.5",
        include_str!("../../assets/manifests/v0.5.5.sha256"),
    ),
    (
        "v0.5.4",
        include_str!("../../assets/manifests/v0.5.4.sha256"),
    ),
    (
        "v0.5.3",
        "\
85c54736ccd1a10d7b51d3f954ff308fb382c14503cb43be29108c45c4c13aa7  audio.exe
0afb7f7fb4fc7d211e8f395d2e42938c44becfadabf99e574a647062fac706fb  battery.exe
6362d9bc70351bee13c51f7f0bf4642b18a1eab6ab2035c1ddd1f91f7dd312cf  brightness.exe
7466b3ebce6eb6dd6c58c3fa9ef766d028c58b044c8b720e121b71ed5d89d6cd  camera.exe
081f7865e4d53b91793101794619ecb94608a025a8f47030324591153323337e  capture.exe
e2e7471c64d4607f5333d5e83095eb85390a26074eabcb1ba24d9e3884615eeb  cat.exe
b422575fe59edbcda8c02661b7fed6517b53eb881fd0ccb4075888b7b7366bdd  clicker.exe
1483fb2c537e8add3e6ad0606f20fae3a509c56c961fac150879da97344d484c  convert.exe
e950fb7ebd7c7851273da4dc08aa06ca5eb9830a7e976d7051fcc799eb1b61b2  cooling.exe
8ec24b347d0a6cd7f55fd2ccf74ff6b55668e328c4718ce6558a2c2d9ba7c9b8  desktop.exe
0a2961192709141ff56aac5a2cdb25d6f1dc473b97cd1e83cbb26e550cbc6777  history.exe
84cdae1e0ff17134f273964af7c6731e02a8cd318dafbf2bcf8bdc63b270ff35  home.exe
f8e6ec155a17e17bd4a814beb611f789e59cf4d2eaa90693e316fee5264c66b2  layout.exe
d1d5b2459396aa8bccc612c158c9828f9feed1931c2f5c3afdd1f1f76c578aed  pets.exe
44e7f6478f887dc3ba773c6b1da8362875ce7e441e0ac4998d224f4937b47187  preview.exe
3c90f38b3f6f047e666ade53d0fc6dceb5adac5a3bd2a6885d3811d233c5cf51  studio.exe
492410600bd511f9a9bcc260b023a3f12322c31143fe54ce696447d3103e0d17  tasks.exe
56099de318e091b36cfe2510c13dd1a1e32bee0fb88d32de0214e97e9fd49e9f  timer.exe
1c95c5c776f05aac97b51c86b5bc150390298439129fae827388a6c2f7f38915  trace.exe
4b4336fcfa7d0a5da727e250f854254993893c3bdc2031ea8f5455df54f981e1  voice.exe
e06f65f56160a70c9f7ac9983e15b6844b811060974554650ba74ba44342a014  wall.exe",
    ),
    (
        "v0.5.2",
        "\
b11af3803e4f82012a1f3f4d4a9e4aa97408febdd06debd9101fa3437bca69a0  audio.exe
12eb3a8a862a16ca670109f20e0c09396863c737da982c771cbc4e8af9f75497  battery.exe
b07359cfe07cdf9124c04201351e14af54f83b1581404b2633c3ca26dbebe3d9  brightness.exe
072260274f214deec1a88b196d7ca4d32f2397fe3424c6bc315ff5478f53623c  camera.exe
1b08181d679ee0e62df0e25cf8a7db07aa7a59f83689e29a8a6b652726e45b96  capture.exe
d74879da690ee0f0bf5e94f3483aaf72fb369155cb6a912a6e54012f55cc8c76  cat.exe
8ae1deef0f5d13102ef1d22d3eb6c636dae8e3ecec991a6996e277a5b7685314  clicker.exe
b6a130f5d93188ee6ce9855ffa0f2f194cf1eedf7fb34fe3918e9d002e8aa20c  convert.exe
d828f9aba8220e4797a3b4afec1b7a7f6f9b5924f810c4feea3b423d3895993c  cooling.exe
4f3cbbbf9b67e77a2b52f7449801f2d2ca25ac997825c28858194c1ab33f82a3  desktop.exe
91737381cae641a5b84b5d4a6c9bda2f830050d66b5f7687fed3b43c35f88d6f  history.exe
44c2a0cb65edc4d4841128c250a895da4d3c8adc7284a2e2f340dbb677ea2e53  home.exe
f9e956261155b64d8feefee0359f9e13eadf61c0dc529a26b872c9ba01b37f60  layout.exe
b766581c26b39f167b1adafec41b52feb4d54535231148dc67c69685e9e00df2  pets.exe
61bde2a2ac88e00df3466d2f73fbc326566574ec4b0f04d59c45347e623ba4b7  preview.exe
b3d18c2c0abaa2ca32ee09af80c0c7ee9615a347ffe8e725bb4cd6989aa7a5f2  studio.exe
b0a6050ffd3350936a29bda571d7f18a08391fa9ae55b2820f1f18e93eeeffab  tasks.exe
ae1a96d862a0a78c4c10fa96c9a557d8d441f8730d8f553700ccb29162c266c5  timer.exe
6543f57260e12e0591d698f2d28bce93bd65f3121106bc319af252e403f2b3fd  trace.exe
94982468d978cc611018a0076c0a734f7e81aa1b52de0312f210e47c42d3b0b0  voice.exe
809758b0db813db4b512815efb3aa359ce15bd230fd53e1ad99bc599b09913c1  wall.exe",
    ),
    (
        "v0.5.1",
        "\
87d3ea51651b1816245cfec88a6b332532f4926276760d64aca9b93b56f47c34  audio.exe
389f1bba4ec0ef12662ed7da809904983af32b9c93798a3b7c0b5e972ff6d948  battery.exe
c3f77c47e5945cce0df941e99871f2575ce9fe4631adb7516a978a49407d0178  brightness.exe
b7634f6e767447e295c9ddd135908e5b3b10dd462eb5aa5e99606c6fe0764efd  camera.exe
78315e5b0d7a1a4fc868203e91f14c80382b06cd396f95c832ed6fd746d0c72d  capture.exe
e5f026d5d266bd7712689a2603c59f2ecfcc2b6ce4edb1a671b773b4ddc5a188  cat.exe
8506fa5f649f8517129cf6729d4c63989082ba937f98fb31d3d6989bd4a14225  clicker.exe
3e7c011c6aae559913be083986f03e195b80d8f368cb6c3f1342affa14192d46  convert.exe
ae6df9bc58e4e63c27b0494eb81bada395b7dd38a186d6aaa6e432e51747dc63  cooling.exe
e5df32afe2ca99ba9a4aa012d7a61bae365d6ca11c0413610603837ce0ef4986  desktop.exe
25dbb5dc9264646fa9e0b737e98141d9fd8f0cad9b20027d6bea1080fc9faf74  history.exe
0ee5d8a01809742be48b09b66d7f9ab0e431c33cb143dc23a62215b2e0c95337  home.exe
bbef4a8a1f731c93eb0471beda5ab8d61ee6174e16869e2ee87f18d0ff75513a  layout.exe
35a7c2ff336df97fc65fb04eeaabf35b47395c0aa70e5a3cc7eda13b4e9c31ca  pets.exe
10b5e9fa241beac0293dbb629fd40bffb4bef9329b965c96ce2faec9eec80963  preview.exe
2f33c7ee96ac32996f68a8997e4a5d54856ff7c4342cc1977090bc5e75b4f665  studio.exe
6db51411d3afef27e447ca588a124b50f5694f61292196dedfaaf96cfc3cebe2  tasks.exe
35196fcf447eff97cd383d7936f4b789aef641b7f5bd7a27f22d705848277e92  timer.exe
3585d0e6751399a2a7810e28304955b8814e05a15a429465f69db118c60212c2  trace.exe
fff6f7d2685c45764d4d7a3734b14bd61063c42cfef0522870691805512dfe37  voice.exe
de2b946f8e5953842bfac4c73c922b9730777191f5909f7dfb1942dde76741c3  wall.exe",
    ),
    (
        "v0.5.0",
        "\
a05b8e3b0d122c29d573faaaeb8eff5ecfdae672223c57d3fb4c20db0bc194de  audio.exe
f8e03e2b88cc6d520742bb970c9603bc7a08115575fc5eb1a9cd0259b7bcb79d  battery.exe
9d3c301e511df3dc14817d08dde63019ba5df3fb10c093e82dc6aa2edca7d4e0  brightness.exe
e1de4cbeeb7c2ac16b605cd27f338ec1f6764987d144f8fbbdf31262558b5b08  camera.exe
518e8e3ab1987faa10f035381ab202e8c31b946eda1cdd8f7a8895f2ff2a3d3b  capture.exe
991711a101cb963022412266dfa683a63bf914e544d697706a6a2a31ff43c164  cat.exe
2de801d3a9693ed8843920f50cdc0e056a9fd70935e0a0a3a4e27520c6772cf7  clicker.exe
0e666ab47de46fce86afe3b343e9a539d3e71fdd5649ded8a3f7f0dce77ef111  convert.exe
ff50d2ea68e40fd929daad9875f091e72d3b169b943866b9a9eee762fa83c2b5  cooling.exe
58e7c7ffbb1ac19ad7429f48ac390e7eca00f1da23ff402e6d69c452cd1fe5d3  desktop.exe
eaae186c37c622ad9a17ab623b1ba70be6d1fbf9ce32744e5565018a6ffa03b0  history.exe
e8167b05eb9c9b1180d15ea8504d5f666d44ac925b15ccc13e89152ac8e110ff  home.exe
25e0a501b3bf27c2a0cd0e952ebd417d36f3977f4a322dd61caf868a670bd18e  layout.exe
a854ce4f89b1bfd40da2d225c9a8252f1b5cd83ed0e1a339a42aa6106e973885  pets.exe
542bdcfc6aa9f7841ad0039a76950e5b3a2ecd0ee36fdab047accad73dc18c25  preview.exe
462e9ab55fb6c60a677c7e6ce290f0122480f035df56b44269b95d0cac9cb4fb  studio.exe
36baa8bcc8e1f47039da2d78fc962b347ebb36f49e227d0a6bb8a4ca23af26d3  tasks.exe
39d771c03cfa4089f20bb04ab92e816fefbf06749d0d80d2848f7c5b1994aeac  timer.exe
52b27a37e1170ea433ab6a346da4f072a5ac0dba284727852bb4335b1846c1aa  trace.exe
20e761bc822509ded7dd2400941d1a2e70e3e9cd08e45ca04f18e79fae6ff452  voice.exe
afb2a63d57fe7dcab4ff7695c38601ad6e53102ac720699c3ceb74eb60746445  wall.exe",
    ),
    (
        "v0.4.2",
        "\
82b6b43a27c6714aa1029965f73d96329f25ed5b2a06145f20c1f6a47d0d8146  audio.exe
b34cf7d68c78a03e3a800d5166204c2adf6f24b9285303643b6509ba1027bf05  battery.exe
bc8b884b650dc6077684704d23398f6f00f7c190a7ffab054dbc9c6c131364aa  brightness.exe
e7c30dabc1a9726a515e50dcd2f8a501757a497fef89281d73d0ab8aa94f62a0  camera.exe
de967887834e33e7f3a423fb7455d1e29b7911eabe99c1c4a1f364c55ea2ffe1  capture.exe
19f26c534a9ce6ac533dd8eadb4a7368ffc7095607c1e505b0b099a97c2d94da  cat.exe
d3c497e00679b3dd92f3687a4ef0eb43ac069b666dbe643165ca7d2423786b35  clicker.exe
4dd9d3756c7385963108c415b3cbc152d9bca0af5786da22aa64a9fb5679c69f  convert.exe
80d3b3649bff120025f61a6e796a198c7a4c8f8a826cbbfb8b6e2319b1b84ff7  cooling.exe
39fff3cb6c440fbcd5d4ffb92c9abbb13d8fe2f037bee7cd23afb1989d2ad019  desktop.exe
8ec4c5de3690a6c890beec51ee2ddf2381fa65ab49c7188d3d7f625992ca507d  history.exe
9e7a7e4fff688e6eac0c5a2d61903729941e841934ab9874bd8b19ad4c9338c5  home.exe
0d43471706cd156274398dc54c2d0a5c48f76606db06b3c4fea8a615ec2e23c3  layout.exe
46e27b796815fa4d7d88bd543ad671cbc31f5a797a3bf8f1fd295ef8a163da90  pets.exe
86e168c773da741bd2e117a3d1b0788355f0fb0828c05d23db8d263257fd524a  preview.exe
476d5324d6f065523acc6da7c6606838a071f7252382f73ed852deaa20049418  studio.exe
0452dbeb881de261cba78028f1bc343b6f60ef220fcb35af040d15e1b9def9ff  tasks.exe
84e3fb298320eb1008b41652a7c03b042a106fe4b805dafa543635dbaf05854a  trace.exe
0169dead9eab9798250afea1bf8f34aa733493c27006f82686e2d941e9c6017a  voice.exe
e41bada6ef14b39172bb4222bd2fe75a1fbb572d32bc49dcadf0596caf564252  wall.exe",
    ),
    (
        "v0.4.1",
        "\
d03a929d2977749d856aa05008200dffcad70459b6cb740d552a7f5a3644863e  audio.exe
625f5d955ffb1752e7618f888e1a5b0e89fb03fbb316cf6a399ccbe3a292ffb0  battery.exe
864647321781cf9218d9cfaeef51e66037915c82b877fd00b6c277b0e6fff4f4  brightness.exe
0fa1533b9c68bf0aad5ddf771f789be640e66fa760d3e51205b149c6d0378ae5  camera.exe
445da9b82725d38f23fb2ffe031309deaac90ba9655dbaea5f5d8610c35a47e9  capture.exe
f7a1b2721c036bf561e683c033275402744798a8b66bb8b9bc73ea2adf4ba066  cat.exe
5ad979ef6910a67e68976da87df878971d0854d210fa6d72498e9f9170552d1b  clicker.exe
2d8cae25bf81f781a842883f40a570bf33a9feff881cbc16577e6ed6cca5e040  convert.exe
753b9ad3fb39d889fa4b54a39054560fed373ab07e38559e4c6baa5b05698cfe  cooling.exe
db29a5a19012907d406978f0c7e6d45d928652a3ef3549f2ab02b16f2dd2b7d2  desktop.exe
eecb0f84017149781a1ab9ebdf1227edebb2edcc6ab3e02efd7a22a92d6299d6  history.exe
d78a6347fd98311a5416c27c98d370dff59bb6eaedb3f68a9140e4218cd9108b  home.exe
4c6a5cda08ab99c66032783eff98da8d6dc7f206151023aca92e0869ca6bd87e  layout.exe
86f2e413a92ffbe59558b0d6879d099d718fc2550fec48321e379b774a7c6ec6  pets.exe
8a36cf34b0f62305141ce0d4d4563604708af228888cf90a5930f407bb1eb34e  preview.exe
fb783da501acd95ae262101b63f38adaa0f6552175a2f3ff7c86f30779dc0209  studio.exe
1d520813fdcdce0c9c4aea121c1bfedda3a0e0f2cb4b6a751c0300a50c7e5926  tasks.exe
14c1cf3e2f0522bad8b2375995dd77cd917c112ecd0b3e36ff564ac1301cf387  trace.exe
bc1660ee54663cc96de9094f0d0394984711a67b89518082110a7a4a894129b8  voice.exe
b0d4a69c275d8ef606b37fba25d50b11eb6d2e35543f0074ff64ce95863a87a7  wall.exe",
    ),
    (
        "v0.4.0",
        "\
020fc1a8e94af74b554ac75410e1984dc50e79981409b984919b751aaabb6d7c  audio.exe
eaf40997bffca30dc99f943409ef953caf88fe04d25506d98ebfd9b0ca59ee88  battery.exe
1f1d5f2d7ffd801030ac3e5ee1fbf1adcca404b9a76024aa980b178cbb7cf9df  brightness.exe
14d714f94f61c762924ef47d70243a26998960d35a7ebbb37c1ac7963c9d93a6  camera.exe
46998726dc74d35c1c7474c5d787fa32b824823c48628a7f32a5a25c8380d5c0  capture.exe
42661015de69db0f7518afcb34b16be03938b9985e52e38e105950444fd83157  cat.exe
77537c5775d55db0169267352ddfe47fbd2eabde838c845e313fe445cad1dd54  clicker.exe
49a22bd272e22e194257ce4c6d4a486a9000e8221bd7b5ecdf78022f656dcb90  convert.exe
6e934ac4a4cab3cf98a7743a366978a61b7fe1736ebde9cd551f91f839d186cb  cooling.exe
888ee8c82db6f1ec925a8348c34882dbe27c6cc928c6634ceaef1cb086f60be1  desktop.exe
9296ba3eab992b65d6da1e61591cc4add633da846590fbe062fe9b7ab2d3506c  history.exe
7454a1199ccc2d6e2fdd2d2e0961926190fc1304456e577dedd943a035f7174a  home.exe
fbd17de4650ef512ae12bf4ac48bab46d4bd84e794f3e1cdd0083b30b7be45cb  layout.exe
969c9b39363137bd14baa9cbeca939dedb748a670b52d7117fdd3f95e4eab00b  pets.exe
a9151b1d34377719cf4d250d48e8e6788fd4994ef873bfeb85688bf66de8dd20  preview.exe
1ba3ba854b3947b1284693d83ad00601b3464d96cb40281e5314659275afd6a6  studio.exe
762981efd4ee941feff2fb0e5f9a3ecdb6a478c21b1edc880b74a22a49dd55ef  tasks.exe
ceed7cbe436fc491de61bc6152caded45d92b39f3e6e6632461269167f836e68  trace.exe
a637071f4498e987ceb60ae5253a1eb8e73914c6158b50a8014844c74a7f7929  voice.exe
577c4e921c30c2f1f23e81907c0439a25dcf5a9f5565ac082e77c805bd4e4101  wall.exe",
    ),
    (
        "v0.3.1",
        "\
7780def5ab475db749d0dad55686ca670be53afa8b10084eb6c0dcb95152b0a1  audio.exe
563faf92466c28779dcd22c3ad515a3040084bda5f3fbfacd1172fcd73a5d1a6  battery.exe
f8897cd54001e5887eec5b5c0dfe83a92db9d49cc4463756172b6520b8812c4a  brightness.exe
eb977b716fdcc2663e05322f8b97446d4ca97195f5358993cc3097a2fef987b9  capture.exe
7aa96f6f4be9a4b90010a0003e943d25c10da93d7c2760f296bc73f923e7f06e  cat.exe
bc7b54b7b31df6e80158f7f84663d2a264182292b77fc5092810ecaec2714c0c  convert.exe
171ef6df599369b42d5192d328e991aa2552fd445fc3876a517badb5d2d43c03  cooling.exe
30db1d6ac5e7dd7d9173277d35f65d0ece1c8289a2690737e65522facd724231  desktop.exe
901827f1bf97d13d317abda9cb4358da106be12531412279fef24415ae8acdd8  history.exe
d23a2de5785d96437a4991ef4586665ceb0426bc26befcd202db48f74ec438b7  home.exe
36cee2c0bceb39ea637a5cbc7d9928c7b594631a4e261777d334787251c830ce  layout.exe
097bd165ac8e4db7ebbd2c94015bf17772dfa4105ce3873ec1a01ef5f659c133  pets.exe
b02d6b3ba6400557ddeb3941eb7dc6519edb6d62420b0b2c8ea92acbe77ba5a5  preview.exe
95184e4e1ae9b2989797c2ac3837e6086ccc37f7dfb6bfcda90aaf6232514066  tasks.exe
252c1220397006a53f88c27611e15be5bafe0a9199c8a60e8bfd9e5b1bf2e679  trace.exe
5843173fe95d8db185d796f03b7bc5c3ec6a7c38517e2de5c6f3959b0b77a54e  voice.exe
f098d531dbd57e20db3ecc03163aa54d3cfde12f0266d7dcd9cc814c7b8bb0fe  wall.exe",
    ),
    (
        "v0.3.0",
        "\
56df3baf93fb4c383f51b787885d95a62f1d2f813b4e28c4d95247a48bd7f96f  audio.exe
f95fa7d3d358f25082b9cff4e98c6cbb90fa136111b332eaebbe5ab864106311  battery.exe
3da0658b7b0cfe41a54e59daa2055f0431d607ffbe670b010f4d17a6d3ed6eaf  brightness.exe
4f091c231aca212deca4f4fa1a3d9f234e3678cbf9f316f096ab762eba54b2d1  capture.exe
50ff6f56826304d49788bdee94bff675162ecb140c04595e96c93d2fa52901cf  cat.exe
e978efc102a61363ff4c55b5f9aa7e06ff47a2144cc33eecdfb266f24ebd0f1e  convert.exe
25b17949448ccac702a733139ed4f3bb63d5b9c066f9cb869802338b7c8d6e5e  cooling.exe
30e78eded1b97499420848416c196c829ad9dfd7a490a1455506ecd7b439f92a  desktop.exe
f9ce6e034845cd9dceed6e2ca25b9834b7871dccc452b94b115e370734e944e1  history.exe
eca0da5cda8a8d52ec1359a8822b1e4561330dfa28948bde14e1a82817a0fbad  home.exe
0deffc147079bae657fa2a716130020c5d94db845835e76ca970062b793753de  layout.exe
a8c5bc1d415d678230cd161756a7971bdeb04c60e42d2ccf95cb4fb081da5f33  pets.exe
c404d96a5a61af56ccad436f8779eb5f83884a1f5c20ed8ef221d53d8fadc389  preview.exe
dc613b95bf58e3a97573d555a9efb490efedb720a4b5b1adf5fcdecaea36cdf9  tasks.exe
c88ca4f2e1e277a27082c79f10f8bc961d17798a47ed0d1e4c29a8e11d342791  trace.exe
66e1b40a1bfc3a92ddccd3e5940eecbdfabef220468de68cec013702e2b5f958  voice.exe
ae0f31d4ab7c3a63216ea032c17b245442b50a124cc19c3216b9500b121f1f78  wall.exe",
    ),
    (
        "v0.2.0",
        "\
d1d77ed203b750bbc982437a3ad78b8a7f13a1115671abd832f99ca85375abb6  audio.exe
b3c26b20e8072d2878ceafb87844d6d221f177ea895eba88434028a7d7c3fa28  battery.exe
95aab3f2058dc2344663fb51a4967a79c2e8a1e2a8cfd7fe336d2bab683f6242  brightness.exe
73bf846bf20f72b6e7acdea440099e88adc4c7d11e92bcc25620e2ba85c0bafc  capture.exe
bbaac190773750d22a21175a9109efed64b238d74da97c0899e5864a6ff34151  cat.exe
51e7726e6f2b49a986a370e7b2f5bc71b6bf7ff43b78788a746bbd32eaa4e983  convert.exe
c7055adcf8f59038f20d46cf65bb76c31c045f772815963e932c6188f08d887e  cooling.exe
c35390b63805dbe001546e29f94c9ae014e44026e4212b860894511d523cd55f  desktop.exe
ffcee4829c9e2712f56cee79e4e85e20dd82e313c8e8f7e3484b2f5567710f8f  history.exe
6ddbd5c530025de46ae94efe249e9da73b228430ff41f66355512be62a98e9bf  home.exe
42560638d2a6fe36922ea9c85180632b9e1a2104e0341ea6524f6295bd8e0acb  layout.exe
d66efcdcb6d392a138d1010006f4c9639af9e4929028a8c6c996d13fa19d7b17  pets.exe
0720520f00f4f499a80d964e7ab376a410cc9abd5195cac4e1c9f01d72f898f5  preview.exe
c8f2548e0d261f3ee0e1094023ab09f72a39dccfff92cbfd5d7d6bb4f9ef2590  tasks.exe
743f4f4bde7b40adda02a3144b31354520dc99bcd385fea6bb2cb65da2ba127d  trace.exe
42cfb703bb76343c9d4dfae82de38e11df3ef947afbc27f554cfce6047f5590a  voice.exe
d6185dd76f11f26bc4d976e5427552ee4b00fd42c745132ef1b616a995253b16  wall.exe",
    ),
];

#[cfg(test)]
mod tests {
    use super::*;
    use std::{
        path::PathBuf,
        sync::atomic::{AtomicUsize, Ordering},
    };

    struct Scratch(PathBuf);

    impl Scratch {
        fn new() -> Self {
            static NEXT: AtomicUsize = AtomicUsize::new(0);
            let dir = std::env::temp_dir().join(format!(
                "sTools-profile-tests-{}-{}",
                std::process::id(),
                NEXT.fetch_add(1, Ordering::Relaxed),
            ));
            fs::create_dir(&dir).unwrap();
            Self(dir)
        }

        fn put(&self, name: &str) {
            let path = self.0.join(name);
            fs::create_dir_all(path.parent().unwrap()).unwrap();
            fs::write(path, b"abc").unwrap();
        }

        fn left(&self, name: &str, expected: bool) {
            assert_eq!(self.0.join(name).try_exists().unwrap(), expected, "{name}");
        }
    }

    impl Drop for Scratch {
        fn drop(&mut self) {
            fs::remove_dir_all(&self.0).unwrap();
        }
    }

    const NONCE: &str = "0123456789ab4def8123456789abcdef";

    #[test]
    fn current_adapter_residue_is_recognized_without_globs() {
        let dir = Scratch::new();
        let keys = format!("{CURRENT}/camera.123.keys");
        let staging = format!("{CURRENT}/camera.123.456.keys-new");
        let foreign = format!("{CURRENT}/camera.custom.keys");
        let settings = format!("{CAT}/settings.json.{NONCE}.new");
        let import = format!("{CAT}/dropin-packs/sTools-r5-1-Sphynx-Portrait.json");
        let aborted = format!("{import}.{NONCE}.new");
        let edited = format!("{import}.imported");
        for name in [&keys, &staging, &foreign, &settings, &aborted, &edited] {
            dir.put(name);
        }
        remove(&dir.0, "camera").unwrap();
        dir.left(&keys, false);
        dir.left(&staging, false);
        dir.left(&foreign, true);
        dir.left(&settings, true);
        remove(&dir.0, "cat").unwrap();
        dir.left(&settings, false);
        dir.left(&aborted, false);
        dir.left(&edited, true);
        assert_eq!(
            cat(
                &format!("{CAT}/dropin-packs"),
                "sTools-r5-0-Sphynx-Backup.json.imported"
            ),
            Digest(SKINS[1].1)
        );
    }

    #[test]
    fn checked_package_rejects_replaced_locked_or_linked_files() {
        let dir = Scratch::new();
        let name = "version/module.exe";
        let sha = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        dir.put(name);
        let file = dir.0.join(name);
        assert!(checked(&dir.0, "../module.exe", None, sha, true).is_err());
        assert!(checked(&dir.0, "version/../module.exe", None, sha, true).is_err());
        assert!(checked(&dir.0, name, None, sha, false).unwrap());
        fs::write(&file, "bad").unwrap();
        assert!(checked(&dir.0, name, None, sha, true).is_err());
        dir.left(name, true);
        fs::write(&file, "abc").unwrap();
        #[cfg(windows)]
        {
            use std::os::windows::fs::OpenOptionsExt;
            let locked = fs::OpenOptions::new()
                .read(true)
                .share_mode(1)
                .open(&file)
                .unwrap();
            assert!(checked(&dir.0, name, None, sha, true).is_err());
            drop(locked);
        }
        let link = dir.0.join("other");
        fs::hard_link(&file, &link).unwrap();
        assert!(checked(&dir.0, name, Some(3), sha, true).is_err());
        fs::remove_file(link).unwrap();
        assert!(checked(&dir.0, name, Some(3), sha, true).unwrap());
        assert!(!checked(&dir.0, name, None, sha, true).unwrap());
        dir.left(name, false);
    }

    #[test]
    fn exact_name_ownership_across_catalog() {
        let dir = Scratch::new();
        let keep = [
            "Recordings/input.wav",
            "backups/archive",
            "restore.pending/camera.json",
            "screens/shot.png",
            "studio.strec",
            "video.mp4",
            "foreign.db",
            "voice-models/user.bin",
            "camera-models/user.onnx",
            "Smooth/stash/notes.txt",
            "history/2026133225.tsv",
            "history/2026122401.csv",
            "Browser/custom.js",
            "FanControl/291/app/Configurations/sTools-user.json",
            "TaskTimer/.webview2/exports/result.pdf",
            "AsciiLive/1.7.1/custom.zip",
            "camera.json.backup",
            "studio.json.evil.tmp",
            "sphynx-mine.json",
            "KuroCat/Profile/kuro-cat-pet/dropin-packs/local.json",
            "KuroCat/Profile/kuro-cat-pet/exports/avatar.png",
            "KuroCat/Profile/kuro-cat-pet/dropin-packs/Sphynx-Upright.json.imported",
            "KuroCat/Profile/notes.txt",
            "KuroCat/other/settings.json",
            "sphynx-0123456789ABCDEF.json",
            "v0.5.2/audio.exe",
            "v9.9.9/audio.42.part",
            "v0.5.1/audio.042.part",
            "v0.5.1/audio.0.gz",
            "v0.5.1/audio.1.part.zip",
        ];
        for file in keep {
            dir.put(file);
        }
        for m in hub::core::CATALOG {
            for &(file, ext) in files(m.0) {
                dir.put(file);
                if !ext.is_empty() {
                    dir.put(&format!("{file}.{NONCE}.{ext}"));
                }
            }
        }
        let owned = [
            ("audio", "v0.5.1/audio.42.part"),
            ("audio", "v0.4.0/audio.42.gz"),
            ("desktop", "Smooth/timer.json"),
            ("desktop", "Smooth/calendars/abcdef1234567890.ics"),
            (
                "desktop",
                "Smooth/stash/abcdef1234567890/Снимок экрана 2024-02-29 102030.png",
            ),
            (
                "cat",
                "KuroCat/Profile/WebView2/EBWebView/Default/GPUCache/data_1",
            ),
            ("cat", "KuroCat/Profile/kuro-cat-pet/wardrobe.json"),
            (
                "cat",
                "KuroCat/Profile/kuro-cat-pet/wardrobe-skins/test.json",
            ),
            ("cat", "KuroCat/Profile/kuro-cat-pet/settings.json.42.0.tmp"),
            ("cat", "sphynx-BA7816BF8F01CFEA.json"), // SHA-256("abc")
            (
                "timer",
                "TaskTimer/.webview2/EBWebView/Default/Local Storage/data",
            ),
            ("history", "history/2024022907.tsv"),
            ("history", "history/2026122101.perf"),
            (
                "voice",
                "voice-models/0123456789ab4def8123456789abcdef/ggml-cpu-haswell.dll",
            ),
        ];
        for (_, name) in owned {
            dir.put(name);
        }
        for m in hub::core::CATALOG {
            remove(&dir.0, m.0).unwrap();
            remove(&dir.0, m.0).unwrap();
            for &(file, ext) in files(m.0) {
                dir.left(file, false);
                if !ext.is_empty() {
                    dir.left(&format!("{file}.{NONCE}.{ext}"), false);
                }
            }
            for &(owner, file) in &owned {
                if owner == m.0 {
                    dir.left(file, false);
                }
            }
        }
        for file in keep {
            dir.left(file, true);
        }
    }

    #[test]
    fn staging_is_tied_to_the_exact_module_and_asset() {
        for asset in index()
            .iter()
            .filter(|a| a.owner == "voice" || a.owner == "camera")
        {
            let ext = match asset.owner {
                "voice" if asset.key == "translation-ru-en" => ".part",
                "voice" => "",
                _ => ".download",
            };
            let rel = format!("{}.{NONCE}{ext}", asset.path);
            let (dir, name) = rel.rsplit_once('/').unwrap_or(("", &rel));
            assert_eq!(choose(asset.owner, dir, name, &rel), File, "{rel}");
            assert_eq!(choose("preview", dir, name, &rel), Keep, "{rel}");
            assert_eq!(choose(asset.owner, dir, name, &format!("{rel}.user")), Keep);
        }
        let rel = format!("translation-models/bergamot-0.4.9/run.mjs.{NONCE}.new");
        let (dir, name) = rel.rsplit_once('/').unwrap();
        assert_eq!(choose("voice", dir, name, &rel), File);
        assert_eq!(choose("preview", dir, name, &rel), Keep);
        assert_eq!(
            previous("v0.5.2", "audio"),
            Some("b11af3803e4f82012a1f3f4d4a9e4aa97408febdd06debd9101fa3437bca69a0")
        );
        assert_eq!(package("studio", "v0.5.2", "studio.startup.txt"), File);
        assert!(previous("v0.4.2", "timer").is_none());
        for &(version, data) in RELEASES {
            for line in data.lines() {
                let (hash, name) = line.split_once("  ").unwrap();
                assert!(hex(hash, 64));
                let id = name.strip_suffix(".exe").unwrap();
                assert_eq!(package(id, version, name), Digest(hash));
            }
        }
    }

    #[test]
    fn published_launchers_match_only_their_own_version() {
        // Catch a missing manifest when the next patch is prepared.
        let patch: u32 = env!("CARGO_PKG_VERSION_PATCH").parse().unwrap();
        if patch > 0 {
            let last = format!(
                "v{}.{}.{}",
                env!("CARGO_PKG_VERSION_MAJOR"),
                env!("CARGO_PKG_VERSION_MINOR"),
                patch - 1
            );
            assert!(
                previous(&last, "camera").is_some(),
                "Add the released packages.sha256 for {last}"
            );
        }
        assert!(previous(CURRENT, "camera").is_none());
        assert_eq!(
            previous("v0.5.7", "camera"),
            Some("24a29eec8505dc4e21dc9c31e94e07ecd5ea2a14f181f2bfb43c6268bad4aa53")
        );
        for patch in 4..=13 {
            let version = format!("v0.5.{patch}");
            assert_eq!(choose("camera", "", &version, &version), Folder);
            let hash = previous(&version, "camera").unwrap();
            assert_eq!(package("camera", &version, "camera.exe"), Digest(hash));
            assert_eq!(package("camera", &version, "camera.exe.old"), Keep);
            assert_eq!(package("camera", &version, "capture.exe"), Keep);
        }
        let dir = Scratch::new();
        for f in [
            "v0.5.7/camera.exe",
            "v0.5.7/camera.124.keys",
            "v0.5.7/capture.exe",
            "v0.5.7/camera.12.keys-new.1",
            "v0.5.7a/camera.124.keys",
        ] {
            dir.put(f);
        }
        preflight(&dir.0, "camera").unwrap();
        dir.left("v0.5.7/camera.124.keys", true);
        remove(&dir.0, "camera").unwrap();
        dir.left("v0.5.7/camera.124.keys", false);
        dir.left("v0.5.7/camera.exe", true); // Intentional digest mismatch.
        dir.left("v0.5.7/capture.exe", true);
        dir.left("v0.5.7/camera.12.keys-new.1", true);
        dir.left("v0.5.7a/camera.124.keys", true);
    }

    #[test]
    fn gigaam_component_cleans_only_its_extracted_files() {
        let dir = Scratch::new();
        let cache = "voice-models/gigaam-v3-data";
        let weights = format!("{cache}/model.int8.onnx");
        let engine = format!("{cache}/sherpa-onnx-c-api.dll");
        let unowned = format!("{cache}/notes.txt");
        let whisper = "voice-models/ggml-tiny.bin";
        for file in [&*weights, &*engine, &*unowned, whisper] {
            dir.put(file);
        }
        remove_gigaam_cache(&dir.0).unwrap();
        dir.left(&weights, false);
        dir.left(&engine, false);
        dir.left(&unowned, true);
        dir.left(whisper, true);
    }

    #[test]
    fn preserve_foreign_files_rules_markers_and_links() {
        let dir = Scratch::new();
        let empty = format!("duplicate-edid/{}", "a".repeat(64));
        let full = format!("duplicate-edid/{}", "b".repeat(64));
        dir.put(&full);
        fs::write(dir.0.join(&empty), b"").unwrap();
        dir.put("tasks-blocks.json");
        dir.put("v0.5.2/tasks.startup.txt");
        dir.put("v0.5.2/preview.startup.txt");
        dir.put("camera-presets.json");
        dir.put("camera.json");
        dir.put("capture-folder.txt");
        fs::hard_link(dir.0.join("camera.json"), dir.0.join("photo.txt")).unwrap();
        for bad in ["", "..", "camera*", "CAMERA", "camera/../capture"] {
            assert!(remove(&dir.0, bad).is_err());
        }
        assert!(remove(Path::new("../sTools"), "camera").is_err());
        assert!(remove(&dir.0, "camera").is_err());
        assert!(remove(&dir.0, "tasks").is_err());
        remove(&dir.0, "brightness").unwrap();
        remove(&dir.0, "preview").unwrap();
        dir.left(&empty, false);
        dir.left(&full, true);
        dir.left("v0.5.2/preview.startup.txt", false);
        for name in [
            "camera.json",
            "photo.txt",
            "camera-presets.json",
            "capture-folder.txt",
            "v0.5.2/tasks.startup.txt",
            "tasks-blocks.json",
        ] {
            dir.left(name, true);
        }
    }

    #[test]
    fn timer_removal_cleans_fork_and_its_partial_install() {
        let dir = Scratch::new();
        let owned = [
            "TaskTimer/Fork/Timer.exe",
            "TaskTimer/Fork/WebView2Loader.dll",
            "TaskTimer/Fork/www/index.html",
            "TaskTimer/Fork/www/app.js.4a7b3a5bb75242029123cb19df83d05d.new",
            "TaskTimer/data.json",
            "timer-presets.json",
        ];
        for path in owned {
            dir.put(path);
        }
        dir.put("TaskTimer/Fork/notes.txt");
        remove(&dir.0, "timer").unwrap();
        for path in owned {
            dir.left(path, false);
        }
        dir.left("TaskTimer/Fork/notes.txt", true);
    }

    #[cfg(unix)]
    #[test]
    fn linked_roots_files_and_cache_subfolders_are_rejected() {
        use std::os::unix::fs::symlink;
        let dir = Scratch::new();
        let outside = Scratch::new();
        outside.put("camera.json");
        dir.put("TaskTimer/.webview2/cache");
        dir.put("TaskTimer/data.json");
        symlink(&outside.0, dir.0.join("link")).unwrap();
        symlink(&outside.0, dir.0.join("TaskTimer/.webview2/foreign")).unwrap();
        symlink(outside.0.join("camera.json"), dir.0.join("camera.json")).unwrap();
        assert!(remove(&dir.0.join("link"), "camera").is_err());
        assert!(remove(&dir.0, "camera").is_err());
        assert!(remove(&dir.0, "timer").is_err());
        dir.left("TaskTimer/data.json", true);
        outside.left("camera.json", true);
    }

    #[test]
    fn sql_is_scoped_and_atomic() -> rusqlite::Result<()> {
        let db = Connection::open_in_memory()?;
        db.execute_batch(
            "CREATE TABLE prefs_v03(id TEXT PRIMARY KEY,enabled INTEGER);
             CREATE TABLE settings(id TEXT PRIMARY KEY);
             CREATE TABLE hotkeys(action TEXT PRIMARY KEY);
             CREATE TABLE names(device TEXT PRIMARY KEY);
             CREATE TABLE profiles(device TEXT PRIMARY KEY);
             CREATE TABLE preferred(flow TEXT PRIMARY KEY);
             CREATE TABLE audio_routing(id INTEGER PRIMARY KEY);
             INSERT INTO prefs_v03 VALUES('audio',1),('battery',0),('home',1);
             INSERT INTO settings VALUES ('auto'),('limit'),('dark'),('battery.widget.x'),
                ('battery.scale'),('battery.icon/hid:test'),('battery.hide/BTHDEV'),
                ('battery.icon/foreign'),('brightness.panel.x'),('brightness.panel.y'),
                ('brightness.panel.scale'),('sync'),('step'),('lo/ddc:1'),('hi/shade:2'),
                ('lo/other'),('smooth-full');
             INSERT INTO hotkeys VALUES('audio.A'),('audio2.A'),('battery.W');
             INSERT INTO names VALUES('hid:mouse'),('BTHDEV'),('ddc:1'),('panel:1'),
                ('shade:a|ddc:b'),('foreign');
             INSERT INTO profiles VALUES('global'),('in:mic'),('out:speaker'),('user:global'),
                ('user:out:speaker'),('user:in:mic'),('external');
             INSERT INTO preferred VALUES('in'),('out'),('other');
             INSERT INTO audio_routing VALUES(1),(2);
             CREATE TRIGGER reject BEFORE DELETE ON profiles BEGIN SELECT RAISE(ABORT,'test'); END;",
        )?;
        let n = |table: &str| -> rusqlite::Result<i64> {
            db.query_row(&format!("SELECT count(*) FROM {table}"), [], |r| r.get(0))
        };
        assert!(forget(&db, "*").is_err());
        assert!(forget(&db, "audio").is_err());
        assert_eq!((n("settings")?, n("prefs_v03")?, n("hotkeys")?), (17, 3, 3));
        db.execute_batch("DROP TRIGGER reject;")?;
        forget(&db, "battery").unwrap();
        assert_eq!((n("settings")?, n("names")?, n("profiles")?), (13, 4, 7));
        for id in ["audio", "brightness", "desktop", "desktop"] {
            forget(&db, id).unwrap();
        }
        assert_eq!(n("settings")?, 3);
        for table in [
            "profiles",
            "preferred",
            "names",
            "prefs_v03",
            "hotkeys",
            "audio_routing",
        ] {
            assert_eq!(n(table)?, 1, "{table}");
        }
        db.execute_batch("DROP TABLE audio_routing;")?;
        forget(&db, "audio").unwrap();
        Ok(())
    }
}
