//! Versioned, authenticated settings snapshots. The archive never supplies SQL,
//! filesystem paths, executables, model data, logs, or permissions.
mod presets;
use super::packages;
use aes_gcm::{
    aead::{Aead, Payload},
    Aes256Gcm, KeyInit, Nonce,
};
use base64::{engine::general_purpose::URL_SAFE_NO_PAD, Engine};
use hub::core::{available, Profile};
use rusqlite::{params, Connection, OpenFlags, OptionalExtension, TransactionBehavior};
use serde::{Deserialize, Serialize};
use serde_json::Value;
use sha2::{Digest, Sha256};
use std::{
    collections::{BTreeMap, HashSet},
    fs,
    io::{Read, Write},
    path::{Path, PathBuf},
};

type Res<T> = Result<T, Box<dyn std::error::Error>>;
const MAGIC: &[u8] = b"sTools-settings-1\0";
const LIMIT: usize = 2 * 1024 * 1024;
fn file_limit(file: &str) -> usize {
    // The local background library may contain up to 100 long paths.
    match file {
        presets::CAMERA => 2 * 1024 * 1024,
        presets::COOLING => 1024 * 1024,
        "camera.json" => 262144,
        _ => 65536,
    }
}
const HOME_LISTS: [&str; 2] = ["home-favorites.txt", "home-hidden.txt"];
const FILES: [&str; 12] = [
    HOME_LISTS[0],
    HOME_LISTS[1],
    presets::CAMERA,
    presets::COOLING,
    "camera.json",
    "studio.json",
    "clicker-settings.json",
    "cooling-settings.json",
    "pets-settings.json",
    "sphynx-settings.json",
    "wall.json",
    "desktop.txt",
];
const ACTIONS: &[&str] = &[
    "audio.A",
    "audio.G",
    "audio.J",
    "audio.K",
    "audio.B",
    "tasks.T",
    "history.I",
    "history.T",
    "desktop.Space",
    "pets.P",
    "preview.Space",
    "home.H",
    "voice.D",
    "voice.X",
    "layout.L",
    "layout.P",
    "layout.Y",
    "layout.R",
    "layout.O",
    "layout.U",
    "convert.C",
    "capture.S",
    "capture.W",
    "capture.M",
    "capture.F",
    "clicker.F6",
    "clicker.F7",
    "clicker.F8",
    "camera.F9",
    "camera.F13",
    "camera.F14",
    "camera.F15",
    "camera.F16",
    "camera.F17",
    "timer.T",
    "studio.F10",
    "studio.F8",
    "studio.Z",
    "trace.F11",
];
const INVALID: &str = "Недопустимый формат настроек";
const GENERATION: &str = "internal.restore-generation";
type Fields = BTreeMap<String, Value>;

#[derive(Serialize, Deserialize, Default)]
#[serde(deny_unknown_fields)]
struct Snapshot {
    modules: BTreeMap<String, i32>,
    settings: BTreeMap<String, i32>,
    names: BTreeMap<String, String>,
    preferred: BTreeMap<String, String>,
    profiles: BTreeMap<String, Profile>,
    #[serde(default)]
    routing: hub::routes::Plan,
    hotkeys: BTreeMap<String, (i32, i32)>,
    files: BTreeMap<String, Fields>,
}

pub fn directory() -> PathBuf {
    packages::root().join("backups")
}
pub fn export() -> Result<String, String> {
    save(&packages::root()).map_err(|e| e.to_string())
}
pub fn restore(key: &str) -> Result<(), String> {
    load(&packages::root(), key).map_err(|e| e.to_string())
}
pub fn recover() -> Result<(), String> {
    let root = packages::root();
    if !root.join("restore.pending").exists() {
        return Ok(());
    }
    open(&root)
        .and_then(|mut db| recover_at(&root, &mut db))
        .map_err(|e| e.to_string())
}
fn require(valid: bool) -> Res<()> {
    if valid {
        Ok(())
    } else {
        Err(INVALID.into())
    }
}
fn random<const N: usize>() -> Res<[u8; N]> {
    let mut data = [0; N];
    getrandom::fill(&mut data).map_err(|_| "Не удалось получить случайные данные Windows")?;
    Ok(data)
}
fn open(root: &Path) -> Res<Connection> {
    let db =
        Connection::open_with_flags(root.join("sTools.db"), OpenFlags::SQLITE_OPEN_READ_WRITE)?;
    db.busy_timeout(std::time::Duration::from_secs(2))?;
    db.execute_batch("PRAGMA trusted_schema=OFF;")?;
    Ok(db)
}
fn read(path: &Path, limit: usize) -> Res<Vec<u8>> {
    require(fs::symlink_metadata(path)?.is_file())?;
    let mut data = Vec::new();
    fs::File::open(path)?
        .take((limit + 1) as u64)
        .read_to_end(&mut data)?;
    require(data.len() <= limit)?;
    Ok(data)
}
fn write_new(path: &Path, data: &[u8]) -> Res<()> {
    let mut f = fs::OpenOptions::new()
        .create_new(true)
        .write(true)
        .open(path)?;
    f.write_all(data)?;
    f.sync_all()?;
    Ok(())
}
fn archive(root: &Path, key: &[u8; 32]) -> PathBuf {
    root.join("backups")
        .join(format!("{:x}.stools", Sha256::digest(key)))
}
fn save(root: &Path) -> Res<String> {
    let mut db = open(root)?;
    recover_at(root, &mut db)?;
    let tx = db.transaction_with_behavior(TransactionBehavior::Immediate)?;
    let snapshot = Snapshot::capture(root, &tx)?;
    tx.commit()?;
    let clear = serde_json::to_vec(&snapshot)?;
    require(clear.len() <= LIMIT)?;
    let key = random::<32>()?;
    let nonce = random::<12>()?;
    let encrypted = Aes256Gcm::new((&key).into())
        .encrypt(
            Nonce::from_slice(&nonce),
            Payload {
                msg: &clear,
                aad: MAGIC,
            },
        )
        .map_err(|_| "Не удалось зашифровать копию")?;
    let path = archive(root, &key);
    fs::create_dir_all(root.join("backups"))?;
    let tmp = path.with_extension("tmp");
    write_new(&tmp, &[MAGIC, &nonce, &encrypted].concat())?;
    if let Err(e) = fs::rename(&tmp, path) {
        let _ = fs::remove_file(tmp);
        return Err(e.into());
    }
    Ok(URL_SAFE_NO_PAD.encode(key))
}
fn load(root: &Path, input: &str) -> Res<()> {
    let input = input.trim();
    let invalid = "Некорректный ключ восстановления";
    if input.len() != 43 {
        return Err(invalid.into());
    }
    let key: [u8; 32] = URL_SAFE_NO_PAD
        .decode(input)
        .map_err(|_| invalid)?
        .try_into()
        .map_err(|_| invalid)?;
    let path = archive(root, &key);
    if !path.try_exists()? {
        return Err("Нет файла .stools для этого ключа в папке резервных копий".into());
    }
    let data = read(&path, LIMIT + MAGIC.len() + 28)?;
    let sealed = data
        .strip_prefix(MAGIC)
        .filter(|b| b.len() >= 28)
        .ok_or("Повреждённая или несовместимая копия")?;
    let (nonce, ciphertext) = sealed.split_at(12);
    let clear = Aes256Gcm::new((&key).into())
        .decrypt(
            Nonce::from_slice(nonce),
            Payload {
                msg: ciphertext,
                aad: MAGIC,
            },
        )
        .map_err(|_| "Неверный ключ или нарушена целостность копии")?;
    let snapshot: Snapshot = serde_json::from_slice(&clear)?;
    snapshot.validate()?;
    let mut db = open(root)?;
    recover_at(root, &mut db)?;
    apply(root, &mut db, &snapshot)
}

fn clean(s: &str, n: usize) -> bool {
    !s.trim().is_empty() && s.chars().count() <= n && !s.chars().any(char::is_control)
}
fn display(id: &str) -> bool {
    clean(id, 512)
        && (id.starts_with("ddc:") || id.starts_with("panel:") || id.starts_with("shade:"))
}
fn audio(id: &str) -> bool {
    clean(id, 512) && (id.starts_with("in:") || id.starts_with("out:"))
}
fn profile_key(id: &str) -> bool {
    let id = id.strip_prefix("user:").unwrap_or(id);
    audio(id) || id == "global"
}
fn setting(key: &str) -> Option<std::ops::RangeInclusive<i32>> {
    Some(match key {
        "dark"
        | "auto"
        | "sync"
        | "battery.widget"
        | "battery.widget.topmost"
        | "top-tabs"
        | "smooth-full"
        | "mint"
        | "mint-tabs"
        | "overview"
        | "matrix" => 0..=1,
        "limit" => 5..=100,
        "step" => 1..=20,
        "columns" | "mint-columns" => 2..=4,
        "battery.scale" => 75..=200,
        "brightness.panel.scale" => 75..=175,
        "brightness.panel.x" | "brightness.panel.y" => -100000..=100000,
        _ if key.strip_prefix("battery.icon/").is_some_and(|id| {
            clean(id, 512) && (id.starts_with("hid:") || id.starts_with("BTH"))
        }) =>
        {
            0..=4
        }
        _ if key.strip_prefix("battery.hide/").is_some_and(|id| {
            clean(id, 512) && (id.starts_with("hid:") || id.starts_with("BTH"))
        }) =>
        {
            0..=1
        }
        "battery.widget.x" | "battery.widget.y" => -100000..=100000,
        _ => {
            let (kind, id) = key.split_once('/')?;
            if !display(id) {
                return None;
            }
            match kind {
                "lo" => 0..=99,
                "hi" => 1..=100,
                _ => return None,
            }
        }
    })
}
fn allowed_fields(file: &str) -> &'static [&'static str] {
    if HOME_LISTS.contains(&file) {
        return &["ids"];
    }
    match file {
        // Never restore permission to start capture, record audio, pass frames
        // to another app, or trigger actions by gesture. No file or device IDs.
        "camera.json" => &[
            "Rate",
            "Resolution",
            "Preset",
            "Engine",
            "Vision",
            "Turns",
            "Zoom",
            "Exposure",
            "Contrast",
            "Saturation",
            "Warmth",
            "Detail",
            "Noise",
            "Shadows",
            "Highlights",
            "Temporal",
            "QualityVersion",
            "AutoWhite",
            "Protect",
            "ProtectSkin",
            "Mirror",
            "Enabled",
            "Auto",
            "Blur",
            "CameraEffects",
            "FrameSpeed",
            "CoverHold",
            "PalmHold",
            "ShushHold",
            "VictoryHold",
            "HornsHold",
            "FistHold",
            "TargetHeight",
            "OutputSelected",
            "Strength",
            "Barrel",
            "QualityFirst",
        ],
        "studio.json" => &["Rate", "Resolution", "Delay", "Countdown", "TrayOnly"],
        "pets-settings.json" => &[
            "X", "Y", "Width", "Paused", "Hidden", "Follow", "Toy", "Animal", "Fur",
        ],
        "sphynx-settings.json" => &[
            "X", "Y", "Width", "Alpha", "Paused", "Through", "Keyboard", "Model", "Motion",
        ],
        "clicker-settings.json" => &[
            "Rate",
            "Limit",
            "Seconds",
            "Hold",
            "LockFocus",
            "DoubleClick",
        ],
        "cooling-settings.json" => &[
            "Low",
            "Middle",
            "High",
            "Delay",
            "Hysteresis",
            "Mix",
            "Curve",
        ],
        "wall.json" => &[
            "Mode",
            "Palette",
            "Size",
            "Speed",
            "Fps",
            "Battery",
            "Disabled",
            "Playlist",
            "Interval",
            "Shuffle",
            "DayNight",
            "Clock",
            "Covered",
            "NightMode",
            "DayStart",
            "NightStart",
            "Tint",
        ],
        "desktop.txt" => &["top", "auto"],
        _ => &[],
    }
}
fn valid_curve(v: &Value) -> bool {
    let Some(points) = v.as_array() else {
        return false;
    };
    if !(4..=24).contains(&points.len()) || points.len() % 2 != 0 {
        return false;
    }
    let (mut t, mut pct) = (19, 20);
    for pair in points.chunks_exact(2) {
        let (Some(next), Some(value)) = (pair[0].as_i64(), pair[1].as_i64()) else {
            return false;
        };
        if next <= t || next > 89 || !(pct..=100).contains(&value) {
            return false;
        }
        (t, pct) = (next, value);
    }
    true
}
fn valid_field(file: &str, key: &str, v: &Value) -> bool {
    if !allowed_fields(file).contains(&key) {
        return false;
    }
    if HOME_LISTS.contains(&file) {
        return v.as_array().is_some_and(|ids| {
            ids.len() <= (file_limit(file) + 2) / 66
                && ids.iter().all(|id| {
                    id.as_str()
                        .is_some_and(|s| s.len() == 64 && s.bytes().all(|b| b.is_ascii_hexdigit()))
                })
        });
    }
    let range = match key {
        "Rate" if file == "camera.json" => 0..=1,
        "Rate" if file == "studio.json" => 0..=3,
        "Resolution" if file == "studio.json" => 0..=2,
        "Delay" if file == "studio.json" => return v.is_boolean(),
        "Countdown" => -1..=3,
        "Resolution" | "Turns" => 0..=3,
        "Vision" | "QualityVersion" => 0..=1,
        "FrameSpeed" => 1..=100,
        "CoverHold" | "PalmHold" | "ShushHold" | "VictoryHold" | "HornsHold" | "FistHold" => {
            250..=2500
        }
        "Engine" | "Mix" => 0..=2,
        "Curve" => return valid_curve(v),
        "Preset" => 0..=6,
        "Zoom" => 0..=4,
        "Exposure" => -40..=40,
        "Contrast" => -60..=60,
        "Saturation" | "Warmth" => -100..=100,
        "Shadows" | "Highlights" => -80..=80,
        "Barrel" => -65..=65,
        "Blur" => 5..=100,
        "Detail" | "Noise" | "Temporal" | "Strength" => 0..=100,
        "TargetHeight" => return matches!(v.as_i64(), Some(0 | 1080 | 1440 | 2160)),
        "CameraEffects" => 0..=((1_i64 << 34) - 1),
        "X" | "Y" => -100000..=100000,
        "Width" if file == "pets-settings.json" => 72..=480,
        "Width" => 160..=800,
        "Alpha" => 30..=100,
        "Low" | "Middle" | "High" => 20..=100,
        "Delay" => 0..=180,
        "Hysteresis" => 0..=15,
        "Motion" | "Animal" => 0..=2,
        "Toy" => 0..=5,
        "Fur" => i32::MIN as i64..=0,
        "Mode" | "NightMode" => 0..=19,
        "DayStart" | "NightStart" => 0..=1439,
        "Tint" => -1..=0xffffff,
        "Interval" => return matches!(v.as_i64(), Some(0 | 5 | 15 | 30 | 60 | 180 | 720 | 1440)),
        "Playlist" => {
            return v.as_array().is_some_and(|order| {
                let mut unique = HashSet::new();
                order.len() <= 20
                    && order.iter().all(|scene| {
                        scene
                            .as_u64()
                            .is_some_and(|id| id < 20 && unique.insert(id))
                    })
            })
        }
        "Palette" => 0..=7,
        "Size" => 10..=48,
        "Speed" => 10..=300,
        "Fps" => 1..=24,
        "Rate" => 1..=40,
        "Limit" => 0..=1000000,
        "Seconds" => 0..=3600,
        _ => return v.is_boolean(),
    };
    v.as_i64().is_some_and(|x| range.contains(&x))
}
fn screen_key(key: &str) -> bool {
    key.strip_prefix(r"\\.\DISPLAY")
        .is_some_and(|x| (1..=5).contains(&x.len()) && x.bytes().all(|c| c.is_ascii_digit()))
}
fn check_cooling(values: &Fields) -> Res<()> {
    require(
        ["Low", "Middle", "High", "Delay", "Hysteresis"]
            .iter()
            .all(|k| values.contains_key(*k))
            && values["Low"].as_i64() <= values["Middle"].as_i64()
            && values["Middle"].as_i64() <= values["High"].as_i64(),
    )
}
fn fields(file: &str, data: &[u8]) -> Res<Fields> {
    if HOME_LISTS.contains(&file) {
        let text = std::str::from_utf8(data)?.trim_start_matches('\u{feff}');
        let ids = text
            .lines()
            .filter(|s| !s.is_empty())
            .map(|s| Value::String(s.to_ascii_uppercase()))
            .collect();
        return Ok(Fields::from([("ids".into(), Value::Array(ids))]));
    }
    if data.is_empty() {
        return Ok(Fields::new());
    }
    let text = std::str::from_utf8(data)?.trim_start_matches('\u{feff}');
    if file == "desktop.txt" {
        let mut lines = text.lines().skip(1);
        let edge = lines.next().ok_or(INVALID)?;
        let mode = lines.next().ok_or(INVALID)?;
        require(matches!(edge, "top" | "bottom") && matches!(mode, "auto" | "fixed"))?;
        return Ok(Fields::from([
            ("top".into(), Value::Bool(edge == "top")),
            ("auto".into(), Value::Bool(mode == "auto")),
        ]));
    }
    Ok(serde_json::from_str(text)?)
}
fn combine(file: &str, old: &[u8], updates: &Fields) -> Res<Vec<u8>> {
    if HOME_LISTS.contains(&file) {
        let ids = updates.get("ids").ok_or(INVALID)?;
        require(updates.len() == 1 && valid_field(file, "ids", ids))?;
        let lines = ids
            .as_array()
            .ok_or(INVALID)?
            .iter()
            .map(|id| id.as_str().ok_or(INVALID))
            .collect::<Result<Vec<_>, _>>()?;
        return Ok(lines.join("\r\n").to_ascii_uppercase().into_bytes());
    }
    if matches!(file, presets::CAMERA | presets::COOLING) {
        return presets::merge(file, old, updates);
    }
    if file == "desktop.txt" {
        let mut lines: Vec<_> = std::str::from_utf8(old)?.lines().collect();
        if lines.len() < 3 {
            lines = vec!["", "bottom", "fixed"]
        }
        lines[1] = if updates["top"] == true {
            "top"
        } else {
            "bottom"
        };
        lines[2] = if updates["auto"] == true {
            "auto"
        } else {
            "fixed"
        };
        return Ok(lines.join("\r\n").into_bytes());
    }
    let mut merged = fields(file, old)?;
    if file == "wall.json" {
        for (screen, values) in updates {
            let item = merged
                .entry(screen.clone())
                .or_insert_with(|| Value::Object(Default::default()));
            item.as_object_mut()
                .ok_or(INVALID)?
                .extend(values.as_object().ok_or(INVALID)?.clone());
        }
    } else {
        if file == "cooling-settings.json" {
            // Legacy three-point curves must not inherit a newer local curve.
            merged.remove("Curve");
        }
        merged.extend(updates.clone());
    }
    let data = serde_json::to_vec(&merged)?;
    require(data.len() <= file_limit(file))?;
    Ok(data)
}
fn pairs<T: rusqlite::types::FromSql>(db: &Connection, sql: &str) -> Res<BTreeMap<String, T>> {
    let mut stmt = db.prepare(sql)?;
    let mut result = BTreeMap::new();
    let mut rows = stmt.query([])?;
    while let Some(row) = rows.next()? {
        require(result.len() < 4096)?;
        result.insert(row.get(0)?, row.get(1)?);
    }
    Ok(result)
}
impl Snapshot {
    fn capture(root: &Path, db: &Connection) -> Res<Self> {
        let mut s = Self {
            modules: pairs(db, "SELECT id,enabled FROM prefs_v03")?,
            settings: pairs(db, "SELECT id,value FROM settings")?,
            preferred: pairs(db, "SELECT flow,device FROM preferred")?,
            names: pairs(db, "SELECT device,name FROM names")?,
            ..Default::default()
        };
        s.routing = super::routing::load(db)?;
        // A restored archive never opts a machine into a driver operation.
        s.routing.virtual_devices = false;
        s.modules.retain(|id, _| available(id));
        s.settings.retain(|id, _| setting(id).is_some());
        s.names
            .retain(|id, _| display(id) || id.starts_with("hid:") || id.starts_with("BTH"));
        for (id, raw) in pairs::<String>(db, "SELECT device,data FROM profiles")? {
            if profile_key(&id) {
                s.profiles.insert(id, serde_json::from_str(&raw)?);
            }
        }
        let mut stmt = db.prepare("SELECT action,mods,vk FROM hotkeys")?;
        let mut rows = stmt.query([])?;
        while let Some(row) = rows.next()? {
            let id: String = row.get(0)?;
            if ACTIONS.contains(&id.as_str()) {
                s.hotkeys.insert(id, (row.get(1)?, row.get(2)?));
            }
        }
        for file in FILES {
            let path = root.join(file);
            if !path.try_exists()? {
                continue;
            }
            let data = read(&path, file_limit(file))?;
            if matches!(file, presets::CAMERA | presets::COOLING) {
                let map = presets::capture(file, &data)?;
                if !map.is_empty() {
                    s.files.insert(file.into(), map);
                }
                continue;
            }
            let mut map = fields(file, &data)?;
            if file == "cooling-settings.json" && map.get("Curve").is_some_and(Value::is_null) {
                map.remove("Curve");
            }
            if file == "wall.json" {
                map.retain(|k, v| {
                    let Some(scene) = v.as_object_mut() else {
                        return false;
                    };
                    scene.retain(|name, _| allowed_fields(file).contains(&name.as_str()));
                    screen_key(k) && !scene.is_empty()
                });
            } else {
                map.retain(|k, _| allowed_fields(file).contains(&k.as_str()));
            }
            if !map.is_empty() {
                s.files.insert(file.into(), map);
            }
        }
        s.validate()?;
        Ok(s)
    }
    fn validate(&self) -> Res<()> {
        require(self.routing.valid() && !self.routing.virtual_devices)?;
        for (id, v) in &self.modules {
            require(available(id) && matches!(*v, 0 | 1))?
        }
        for (id, v) in &self.settings {
            require(setting(id).is_some_and(|range| range.contains(v)))?;
            if let Some(key) = id.strip_prefix("lo/") {
                require(v < self.settings.get(&format!("hi/{key}")).unwrap_or(&100))?
            }
        }
        for (flow, id) in &self.preferred {
            require(
                matches!(flow.as_str(), "in" | "out")
                    && audio(id)
                    && id.starts_with(&format!("{flow}:")),
            )?
        }
        for (id, name) in &self.names {
            require(
                (display(id) || id.starts_with("hid:") || id.starts_with("BTH"))
                    && clean(id, 512)
                    && clean(name, 64),
            )?
        }
        for (id, p) in &self.profiles {
            require(
                profile_key(id)
                    && (0..=100).contains(&p.compression)
                    && (0..=60).contains(&p.gate)
                    && p.bands.iter().all(|n| (-12.0..=12.0).contains(n))
                    && p.hz.iter().all(|n| (20.0..=20000.0).contains(n))
                    && p.q.iter().all(|n| (1..=200).contains(n))
                    && p.shape.iter().all(|n| *n <= 6)
                    && p.quick.iter().all(|n| (-12..=12).contains(n))
                    && (-24..=6).contains(&p.preamp)
                    && (0..=100).contains(&p.denoise),
            )?
        }
        let mut assigned = HashSet::new();
        for (action, &(mods, vk)) in &self.hotkeys {
            require(
                ACTIONS.contains(&action.as_str())
                    && (0..=15).contains(&mods)
                    && (action != "clicker.F8" || vk != 0)
                    && ((mods, vk) == (0, 0)
                        || (action == "preview.Space" && vk == 32 && mods == 0
                            || matches!(vk, 112..=122)
                            || mods != 0 && mods != 4 && matches!(vk,32|48..=57|65..=90))
                            && assigned.insert((mods, vk))),
            )?;
        }
        for (file, values) in &self.files {
            if matches!(file.as_str(), presets::CAMERA | presets::COOLING) {
                presets::validate(file, values)?;
                continue;
            }
            require(
                FILES.contains(&file.as_str())
                    && !values.is_empty()
                    && values.iter().all(|(k, v)| {
                        if file == "wall.json" {
                            screen_key(k)
                                && v.as_object().is_some_and(|o| {
                                    !o.is_empty()
                                        && o.iter().all(|(name, val)| valid_field(file, name, val))
                                })
                        } else {
                            valid_field(file, k, v)
                        }
                    }),
            )?;
            if file == "cooling-settings.json" {
                check_cooling(values)?;
            }
            if file == "desktop.txt" {
                require(values.len() == 2)?
            }
        }
        Ok(())
    }
}

fn put(db: &Connection, s: &Snapshot) -> Res<()> {
    // Leave migrations, non-portable keys and tables from newer releases alone.
    for (id, _) in pairs::<i64>(db, "SELECT id,value FROM settings")? {
        if setting(&id).is_some() {
            db.execute("DELETE FROM settings WHERE id=?", [id])?;
        }
    }
    for m in hub::core::CATALOG {
        db.execute("DELETE FROM prefs_v03 WHERE id=?", [m.0])?;
    }
    for action in ACTIONS {
        db.execute("DELETE FROM hotkeys WHERE action=?", [action])?;
    }
    db.execute_batch("DELETE FROM preferred WHERE flow IN ('in','out');
 DELETE FROM profiles WHERE device='global' OR device GLOB 'in:*' OR device GLOB 'out:*' OR device='user:global' OR device GLOB 'user:in:*' OR device GLOB 'user:out:*';
 DELETE FROM names WHERE device GLOB 'shade:*' OR device GLOB 'ddc:*' OR device GLOB 'panel:*' OR device GLOB 'hid:*' OR device GLOB 'BTH*';")?;
    super::routing::save(db, &s.routing)?;
    for (k, v) in &s.modules {
        db.execute(
            "INSERT INTO prefs_v03(id,enabled) VALUES(?,?)",
            params![k, v],
        )?;
    }
    for (k, v) in &s.settings {
        db.execute("INSERT INTO settings(id,value) VALUES(?,?)", params![k, v])?;
    }
    for (k, v) in &s.names {
        db.execute("INSERT INTO names(device,name) VALUES(?,?)", params![k, v])?;
    }
    for (k, v) in &s.preferred {
        db.execute(
            "INSERT INTO preferred(flow,device) VALUES(?,?)",
            params![k, v],
        )?;
    }
    for (k, v) in &s.profiles {
        db.execute(
            "INSERT INTO profiles(device,data) VALUES(?,?)",
            params![k, serde_json::to_string(v)?],
        )?;
    }
    for (k, (mods, vk)) in &s.hotkeys {
        db.execute(
            "INSERT INTO hotkeys(action,mods,vk) VALUES(?,?,?)",
            params![k, mods, vk],
        )?;
    }
    Ok(())
}

fn generation(db: &Connection) -> Res<i32> {
    Ok(db
        .query_row("SELECT value FROM settings WHERE id=?", [GENERATION], |r| {
            r.get(0)
        })
        .optional()?
        .unwrap_or(0))
}

// Hold the SQLite write lock across staging and publication. A crash before
// COMMIT rolls SQLite back; the generation number then selects file rollback
// on next startup. All journal filenames are constants, never archive data.
fn recover_at(root: &Path, db: &mut Connection) -> Res<()> {
    let pending = root.join("restore.pending");
    let tx = db.transaction_with_behavior(TransactionBehavior::Immediate)?;
    if pending.try_exists()? {
        require(fs::symlink_metadata(&pending)?.is_dir())?;
        let marker = pending.join("generation");
        if marker.try_exists()? {
            let id = std::str::from_utf8(&read(&marker, 16)?)?.parse::<i32>()?;
            if generation(&tx)? != id {
                for file in FILES {
                    let old = pending.join(format!("{file}.old"));
                    let dst = root.join(file);
                    if old.try_exists()? {
                        require(fs::symlink_metadata(&old)?.is_file())?;
                        fs::rename(old, dst)?;
                    } else if pending.join(format!("{file}.absent")).try_exists()?
                        && dst.try_exists()?
                    {
                        fs::remove_file(dst)?;
                    }
                }
            }
            fs::remove_file(marker)?;
        }
        let incomplete = pending.join("generation.tmp");
        if incomplete.try_exists()? {
            fs::remove_file(incomplete)?;
        }
        // No recursive deletion of unexpected files in a user-writable directory.
        for file in FILES {
            for suffix in ["old", "new", "absent"] {
                let path = pending.join(format!("{file}.{suffix}"));
                if path.try_exists()? {
                    fs::remove_file(path)?;
                }
            }
        }
        fs::remove_dir(pending)?;
    }
    tx.commit()?;
    Ok(())
}

fn publish(root: &Path, db: &mut Connection, s: &Snapshot) -> Res<()> {
    let tx = db.transaction_with_behavior(TransactionBehavior::Immediate)?;
    let id = generation(&tx)?.wrapping_add(1);
    let pending = root.join("restore.pending");
    fs::create_dir(&pending)?;
    for (file, updates) in &s.files {
        let current = root.join(file);
        let old = if current.try_exists()? {
            read(&current, file_limit(file))?
        } else {
            write_new(&pending.join(format!("{file}.absent")), &[])?;
            vec![]
        };
        write_new(
            &pending.join(format!("{file}.new")),
            &combine(file, &old, updates)?,
        )?;
    }
    put(&tx, s)?;
    tx.execute(
        "INSERT OR REPLACE INTO settings(id,value) VALUES(?,?)",
        params![GENERATION, id],
    )?;
    write_new(&pending.join("generation.tmp"), id.to_string().as_bytes())?;
    fs::rename(pending.join("generation.tmp"), pending.join("generation"))?;
    for file in s.files.keys() {
        let dst = root.join(file);
        if dst.try_exists()? {
            fs::rename(&dst, pending.join(format!("{file}.old")))?;
        }
        fs::rename(pending.join(format!("{file}.new")), dst)?;
    }
    tx.commit()?;
    Ok(())
}
fn apply(root: &Path, db: &mut Connection, s: &Snapshot) -> Res<()> {
    let result = publish(root, db, s);
    if let Err(e) = recover_at(root, db) {
        return Err(format!("Не завершено восстановление настроек. Сохраните папку restore.pending и повторите запуск: {e}").into());
    }
    result
}

#[cfg(test)]
mod tests {
    #[test]
    fn both_styles_keep_separate_layout_preferences() {
        for name in [
            "mint",
            "dark",
            "overview",
            "mint-tabs",
            "top-tabs",
            "matrix",
        ] {
            assert_eq!(super::setting(name), Some(0..=1));
        }
        for name in ["columns", "mint-columns"] {
            assert_eq!(super::setting(name), Some(2..=4));
        }
    }

    use super::*;
    struct Example(PathBuf);
    impl Drop for Example {
        fn drop(&mut self) {
            fs::remove_dir_all(&self.0).unwrap();
        }
    }
    fn setup() -> Res<Example> {
        let root = std::env::temp_dir().join(format!(
            "stools-test-{}-{:x}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)?
                .as_nanos()
        ));
        fs::create_dir(&root)?;
        let dir = Example(root);
        let db = Connection::open(dir.0.join("sTools.db"))?;
        db.execute_batch(
            "CREATE TABLE settings(id TEXT PRIMARY KEY,value INTEGER);
 CREATE TABLE preferred(flow TEXT PRIMARY KEY,device TEXT);
 CREATE TABLE profiles(device TEXT PRIMARY KEY,data TEXT);
 CREATE TABLE names(device TEXT PRIMARY KEY,name TEXT);
 CREATE TABLE hotkeys(action TEXT PRIMARY KEY,mods INTEGER,vk INTEGER);
 CREATE TABLE prefs_v03(id TEXT PRIMARY KEY,enabled INTEGER);
 CREATE TABLE history(secret TEXT);
 INSERT INTO history VALUES('private');
 INSERT INTO settings VALUES('dark',1),('unknown',99);
 INSERT INTO prefs_v03 VALUES('audio',1);
 INSERT INTO names VALUES('hid:mouse','Мышь');
 INSERT INTO preferred VALUES('in','in:mic');
 INSERT INTO hotkeys VALUES('audio.A',3,65);",
        )?;
        db.execute(
            "INSERT INTO profiles VALUES('in:mic',?)",
            [serde_json::to_string(&Profile::default())?],
        )?;
        fs::write(
            dir.0.join("pets-settings.json"),
            br#"{"Width":192,"Codex":true,"Selected":"private"}"#,
        )?;
        fs::write(dir.0.join("desktop.txt"), "monitor\ntop\nauto\nprivate")?;
        Ok(dir)
    }
    #[test]
    fn encrypted_roundtrip_excludes_private_data_and_preserves_local_choices() -> Res<()> {
        let path = setup()?;
        let root = &path.0;
        let db = open(root)?;
        let raw = serde_json::to_string(&Snapshot::capture(root, &db)?)?;
        for s in ["private", "unknown", "Codex", "Selected"] {
            assert!(!raw.contains(s))
        }
        let key = save(root)?;
        assert_eq!(key.len(), 43);
        assert_ne!(key, save(root)?);
        db.execute_batch("UPDATE settings SET value=0;DELETE FROM profiles;DELETE FROM hotkeys;")?;
        fs::write(
            root.join("pets-settings.json"),
            br#"{"Width":96,"Codex":false,"Selected":"local"}"#,
        )?;
        fs::write(root.join("desktop.txt"), "target\nbottom\nfixed\nlocal")?;
        load(root, &key)?;
        let restored = Snapshot::capture(root, &db)?;
        assert_eq!(raw, serde_json::to_string(&restored)?);
        assert_eq!(restored.profiles["in:mic"], Profile::default());
        assert_eq!(
            db.query_row("SELECT value FROM settings WHERE id='unknown'", [], |r| r
                .get::<_, i32>(
                0
            ))?,
            0
        );
        let opts = fields(
            "pets-settings.json",
            &fs::read(root.join("pets-settings.json"))?,
        )?;
        assert_eq!(opts["Codex"], false);
        assert_eq!(opts["Selected"], "local");
        assert_eq!(
            fs::read_to_string(root.join("desktop.txt"))?,
            "target\r\ntop\r\nauto\r\nlocal"
        );
        Ok(())
    }
    #[test]
    fn home_lists_only_export_local_display_preferences() -> Res<()> {
        let dir = setup()?;
        let root = &dir.0;
        let db = open(root)?;
        let ids = format!("{}\r\n{}", "A".repeat(64), "0".repeat(64));
        fs::write(root.join(HOME_LISTS[0]), format!("\u{feff}{ids}\r\n"))?;
        fs::write(root.join(HOME_LISTS[1]), "")?;
        fs::write(root.join("home-token.dat"), "private")?;
        fs::write(root.join("layout-meetings.json"), "private")?;
        db.execute_batch(
            "INSERT INTO settings VALUES ('background-updates',1),('last-update-check',500)",
        )?;
        let snapshot = Snapshot::capture(root, &db)?;
        assert!(!snapshot.settings.contains_key("background-updates"));
        assert!(!snapshot.settings.contains_key("last-update-check"));
        assert!(!serde_json::to_string(&snapshot)?.contains("private"));
        let key = save(root)?;
        fs::write(root.join(HOME_LISTS[0]), "")?;
        fs::write(root.join(HOME_LISTS[1]), &ids)?;
        load(root, &key)?;
        assert_eq!(fs::read_to_string(root.join(HOME_LISTS[0]))?, ids);
        assert!(fs::read(root.join(HOME_LISTS[1]))?.is_empty());
        for invalid in [
            Value::String("token".into()),
            serde_json::json!(["unknown"]),
            serde_json::json!(["Z".repeat(64)]),
            serde_json::json!(vec!["A".repeat(64); 994]),
        ] {
            assert!(!valid_field(HOME_LISTS[0], "ids", &invalid));
        }
        Ok(())
    }
    #[test]
    fn quality_and_studio_choices_roundtrip_without_local_capture_permissions() -> Res<()> {
        let dir = setup()?;
        let root = &dir.0;
        let camera = root.join("camera.json");
        let studio = root.join("studio.json");
        fs::write(&camera,br#"{"DeviceId":"secret","Photos":["secret"],"KeepTray":true,"ShareStudio":true,"Clap":true,"Mode":3,"Preset":6,"CameraEffects":4194304,"FrameSpeed":88,"CoverHold":450,"ShushHold":1200,"FistHold":1000,"TargetHeight":2160,"QualityFirst":true,"Barrel":-30,"Rate":1,"Temporal":92,"Exposure":-24,"QualityVersion":1,"Controls":{"secret":{"Value":3}}}"#)?;
        fs::write(&studio,br#"{"Rate":3,"Resolution":2,"Countdown":0,"Delay":false,"TrayOnly":true,"Camera":"secret","Mic":true,"SystemAudio":true,"Folder":"secret"}"#)?;
        let db = open(root)?;
        db.execute_batch(
            "INSERT INTO hotkeys VALUES('studio.Z',3,90),('studio.F8',0,116),
             ('camera.F13',3,48),('camera.F14',3,49),('camera.F15',3,50),
             ('camera.F16',3,51),('camera.F17',3,52)",
        )?;
        let original = serde_json::to_string(&Snapshot::capture(root, &db)?)?;
        assert!(!original.contains("secret"));
        let key = save(root)?;
        fs::write(&camera,br#"{"Rate":0,"TargetHeight":1080,"Mode":2,"KeepTray":false,"ShareStudio":false,"Clap":false,"Photos":["local"]}"#)?;
        fs::write(
            &studio,
            br#"{"Rate":1,"Mic":false,"SystemAudio":false,"Folder":"local"}"#,
        )?;
        db.execute_batch("DELETE FROM hotkeys")?;
        load(root, &key)?;
        let restored = Snapshot::capture(root, &db)?;
        assert_eq!(original, serde_json::to_string(&restored)?);
        assert_eq!(restored.hotkeys["studio.Z"], (3, 90));
        assert_eq!(restored.hotkeys["studio.F8"], (0, 116));
        for (i, code) in (48..=52).enumerate() {
            assert_eq!(restored.hotkeys[&format!("camera.F{}", 13 + i)], (3, code));
        }
        let c = fields("camera.json", &fs::read(camera)?)?;
        assert_eq!(c["TargetHeight"], 2160);
        assert_eq!(c["CameraEffects"], 4194304_i64);
        assert_eq!(c["FrameSpeed"], 88);
        assert_eq!(c["CoverHold"], 450);
        assert_eq!(c["ShushHold"], 1200);
        assert_eq!(c["FistHold"], 1000);
        assert!(!valid_field(
            "camera.json",
            "ShushHold",
            &serde_json::json!(249)
        ));
        assert!(!valid_field(
            "camera.json",
            "FistHold",
            &serde_json::json!(2501)
        ));
        assert_eq!(c["QualityFirst"], true);
        assert_eq!(c["Mode"], 2);
        assert_eq!(c["ShareStudio"], false);
        assert_eq!(c["KeepTray"], false);
        assert_eq!(c["Clap"], false);
        assert_eq!(c["Photos"][0], "local");
        let s = fields("studio.json", &fs::read(studio)?)?;
        assert_eq!(s["Rate"], 3);
        assert_eq!(s["Folder"], "local");
        assert_eq!(s["Mic"], false);
        assert_eq!(s["SystemAudio"], false);
        for (k, v) in [
            ("Rate", 2),
            ("CameraEffects", 1_i64 << 34),
            ("TargetHeight", 1439),
            ("Strength", -10),
            ("Clap", 1),
        ] {
            assert!(!valid_field("camera.json", k, &Value::from(v)));
        }
        Ok(())
    }
    #[test]
    fn portable_presets_merge_without_capture_grants_or_device_paths() -> Res<()> {
        let dir = setup()?;
        let root = &dir.0;
        let camera = root.join(presets::CAMERA);
        let cooling = root.join(presets::COOLING);
        fs::write(&camera,br#"[{"Name":"Studio","Values":{"FrameSpeed":77,"Mode":3,"Photos":["private.jpg"],"Controls":{"private":{"Value":1}},"Clap":true,"KeepTray":true,"ShareStudio":true}},{"Name":"4K","Values":{"TargetHeight":2160,"CameraEffects":4194304}}]"#)?;
        fs::write(&cooling,br#"{"Quiet":{"Low":25,"Middle":50,"High":100,"Delay":3,"Hysteresis":4,"Sensors":["private"],"Curve":[40,25,80,100]}}"#)?;
        let snapshot = Snapshot::capture(root, &open(root)?)?;
        let raw = serde_json::to_string(&snapshot)?;
        for secret in [
            "private",
            "Photos",
            "Clap",
            "KeepTray",
            "ShareStudio",
            "Sensors",
        ] {
            assert!(!raw.contains(secret));
        }
        let key = save(root)?;
        fs::write(&camera,br#"[{"Name":"studio","Values":{"FrameSpeed":10,"Device":"this-pc"}},{"Name":"local","Values":{"Blur":45}}]"#)?;
        fs::write(&cooling, br#"{"QUIET":{"Sensors":["local"]}}"#)?;
        load(root, &key)?;
        let views: Value = serde_json::from_slice(&fs::read(camera)?)?;
        let curves: Value = serde_json::from_slice(&fs::read(cooling)?)?;
        assert_eq!(views[0]["Values"]["Mode"], 2);
        assert_eq!(views[0]["Values"]["FrameSpeed"], 77);
        assert_eq!(views[0]["Values"]["Device"], "this-pc");
        assert_eq!(views[1]["Name"], "local");
        assert_eq!(views[2]["Values"]["CameraEffects"], 4194304_i64);
        assert_eq!(curves["QUIET"]["Curve"][3], 100);
        assert_eq!(curves["QUIET"]["Sensors"][0], "local");
        for (file, entry) in [
            (presets::CAMERA, serde_json::json!({"KeepTray":true})),
            (presets::CAMERA, serde_json::json!({"Mode":3})),
            (presets::CAMERA, serde_json::json!({"Photos":["path"]})),
            (presets::CAMERA, serde_json::json!({"FrameSpeed":101})),
            (
                presets::COOLING,
                serde_json::json!({"Low":80,"Middle":35,"High":90,"Delay":0,"Hysteresis":0}),
            ),
        ] {
            assert!(presets::validate(file, &Fields::from([("A".into(), entry)])).is_err());
        }
        let duplicate = serde_json::json!({"A":{"Blur":40},"a":{"Blur":60}});
        assert!(presets::validate(presets::CAMERA, &serde_json::from_value(duplicate)?).is_err());
        Ok(())
    }
    #[test]
    fn cooling_curve_is_ordered_and_legacy_restore_clears_the_override() -> Res<()> {
        let dir = setup()?;
        let root = &dir.0;
        let config = root.join("cooling-settings.json");
        let file = "cooling-settings.json";
        fs::write(
            &config,
            br#"{"Low":30,"Middle":50,"High":90,"Delay":10,"Hysteresis":3,"Curve":null}"#,
        )?;
        let legacy = save(root)?;
        fs::write(&config,br#"{"Low":35,"Middle":55,"High":95,"Delay":30,"Hysteresis":1,"Mix":2,"Curve":[20,20,45,20,60,55,89,100],"Sensors":["local"]}"#)?;
        let new = save(root)?;
        load(root, &legacy)?;
        let restored = fields(file, &fs::read(&config)?)?;
        assert_eq!(restored["Low"], 30);
        assert!(!restored.contains_key("Curve"));
        load(root, &new)?;
        let restored = fields(file, &fs::read(config)?)?;
        assert_eq!(restored["Curve"][6], 89);
        assert_eq!(restored["Sensors"][0], "local");
        for invalid in [
            vec![19, 20, 50, 40],
            vec![20, 20, 20, 30],
            vec![20, 20, 35],
            vec![25, 50, 90, 90],
            vec![20, 50, 30, 40],
            vec![20, 50, 89, 101],
        ] {
            assert!(!valid_field(file, "Curve", &serde_json::json!(invalid)));
        }
        Ok(())
    }
    #[test]
    fn wall_scenes_are_nested_and_private_symbols_stay_local() -> Res<()> {
        let dir = setup()?;
        let root = &dir.0;
        let path = root.join("wall.json");
        let key = r"\\.\DISPLAY1";
        fs::write(
            &path,
            serde_json::to_vec(
                &serde_json::json!({key: {"Mode":19,"Palette":7,"Disabled":true,"Glyphs":"private",
                    "Playlist":[5,0,19],"Interval":180,"DayStart":510,"NightStart":1170,
                    "NightMode":9,"Tint":16777215,"Shuffle":true,"Covered":false,"Clock":true,"DayNight":true}}),
            )?,
        )?;
        let snapshot = save(root)?;
        fs::write(
            &path,
            serde_json::to_vec(&serde_json::json!({key: {"Mode":2,"Glyphs":"local"}}))?,
        )?;
        load(root, &snapshot)?;
        let result = fields("wall.json", &fs::read(path)?)?;
        assert_eq!(result[key]["Mode"], 19);
        assert_eq!(result[key]["Palette"], 7);
        assert_eq!(result[key]["Glyphs"], "local");
        assert_eq!(result[key]["Disabled"], true);
        assert_eq!(result[key]["Playlist"], serde_json::json!([5, 0, 19]));
        assert_eq!(result[key]["Tint"], 16777215);
        assert_eq!(result[key]["Interval"], 180);
        assert_eq!(result[key]["NightStart"], 1170);
        assert_eq!(result[key]["Clock"], true);
        assert_eq!(result[key]["Covered"], false);
        for (field, invalid) in [
            ("Playlist", serde_json::json!([0, 5, 0])),
            ("Playlist", serde_json::json!([20])),
            ("Playlist", serde_json::json!(["0"])),
            ("Interval", serde_json::json!(61)),
            ("NightStart", serde_json::json!(1440)),
            ("Tint", serde_json::json!(16777216)),
            ("Clock", serde_json::json!(1)),
        ] {
            assert!(!valid_field("wall.json", field, &invalid));
        }
        Ok(())
    }
    #[test]
    fn tampering_is_rejected_before_writes() -> Res<()> {
        let dir = setup()?;
        let root = &dir.0;
        let key = save(root)?;
        let bytes: [u8; 32] = URL_SAFE_NO_PAD.decode(&key)?.try_into().unwrap();
        let file = archive(root, &bytes);
        let mut data = fs::read(&file)?;
        *data.last_mut().unwrap() ^= 1;
        fs::write(file, data)?;
        fs::write(root.join("desktop.txt"), "untouched")?;
        assert!(load(root, &key).is_err());
        assert!(load(root, "../bad").is_err());
        assert_eq!(fs::read_to_string(root.join("desktop.txt"))?, "untouched");
        Ok(())
    }
    #[test]
    fn rejects_unsafe_values_and_duplicate_hotkeys() {
        let mut s = Snapshot::default();
        s.files.insert("../bad".into(), Fields::new());
        assert!(s.validate().is_err());
        s.files.clear();
        s.settings.insert("autoexec".into(), 1);
        assert!(s.validate().is_err());
        s.settings.clear();
        s.hotkeys.insert("audio.A".into(), (0, 65));
        assert!(s.validate().is_err());
        s.hotkeys.insert("audio.A".into(), (3, 65));
        s.hotkeys.insert("voice.D".into(), (3, 65));
        assert!(s.validate().is_err());
        s.hotkeys.values_mut().for_each(|v| *v = (0, 0));
        assert!(s.validate().is_ok());
    }
    #[test]
    fn rolls_back_uncommitted_publication_and_keeps_committed_files() -> Res<()> {
        let dir = setup()?;
        let root = &dir.0;
        let mut db = open(root)?;
        let pending = root.join("restore.pending");
        let file = root.join("desktop.txt");
        for committed in [false, true] {
            fs::create_dir(&pending)?;
            fs::write(pending.join("generation"), "1")?;
            fs::write(pending.join("desktop.txt.old"), "old")?;
            fs::write(&file, "new")?;
            fs::write(pending.join("wall.json.absent"), "")?;
            fs::write(root.join("wall.json"), "new")?;
            if committed {
                db.execute("INSERT INTO settings VALUES(?,1)", [GENERATION])?;
            }
            recover_at(root, &mut db)?;
            assert_eq!(
                fs::read_to_string(&file)?,
                if committed { "new" } else { "old" }
            );
            assert_eq!(root.join("wall.json").exists(), committed);
            assert!(!pending.exists());
        }
        Ok(())
    }

    #[test]
    fn transaction_failure_preserves_both_stores() -> Res<()> {
        let dir = setup()?;
        let root = &dir.0;
        let mut db = open(root)?;
        let original = fs::read(root.join("desktop.txt"))?;
        let mut s = Snapshot::capture(root, &db)?;
        s.settings.insert("dark".into(), 0);
        s.files
            .get_mut("desktop.txt")
            .unwrap()
            .insert("top".into(), Value::Bool(false));
        db.execute_batch("CREATE TRIGGER stop_restore BEFORE INSERT ON profiles BEGIN SELECT RAISE(ABORT,'test'); END;")?;
        assert!(apply(root, &mut db, &s).is_err());
        assert_eq!(fs::read(root.join("desktop.txt"))?, original);
        assert_eq!(Snapshot::capture(root, &db)?.settings["dark"], 1);
        assert!(!root.join("restore.pending").exists());
        Ok(())
    }
}
