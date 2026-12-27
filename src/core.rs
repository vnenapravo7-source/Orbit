use rusqlite::{params, Connection};
pub struct Module(
    pub &'static str,
    pub &'static str,
    pub &'static str,
    pub &'static str,
);
pub const CATALOG: &[Module] = &[
    Module(
        "audio",
        "Звук",
        "Автогромкость, эквалайзер и шумодав",
        "Sonar Wale Sound Lock",
    ),
    Module(
        "battery",
        "Заряд",
        "Bluetooth и USB-приёмники",
        "BatteryMonitorOffline Bluetooth",
    ),
    Module(
        "desktop",
        "Панель",
        "Smooth · панель, Пуск и Alt+Tab",
        "Smooth",
    ),
    Module(
        "cat",
        "Сфинкс",
        "Пять вариантов, прогулка и вязание",
        "KuroCat",
    ),
    Module(
        "pets",
        "Codex Pets",
        "Импорт питомцев и следование за курсором",
        "Codex Pets Cat Cursor",
    ),
    Module(
        "history",
        "История",
        "Запуски, завершения и нагрузка",
        "AppControl",
    ),
    Module(
        "tasks",
        "Процессы",
        "Дерево, CPU, порты и открытые файлы",
        "Argus",
    ),
    Module(
        "cooling",
        "Охлаждение",
        "Датчики и предпросмотр кривых",
        "Fan Control",
    ),
    Module(
        "preview",
        "Быстрый просмотр",
        "PDF, текст, фото, аудио и видео в Проводнике",
        "QuickLook",
    ),
    Module(
        "brightness",
        "Яркость",
        "Экраны, связанная яркость и панель трея",
        "Monitorian DDC",
    ),
    Module(
        "home",
        "Умный дом",
        "Устройства, комнаты и сценарии",
        "Яндекс",
    ),
    Module(
        "wall",
        "Обои",
        "ASCII-сцены на разных мониторах",
        "AsciiLive frame-rust",
    ),
    Module(
        "voice",
        "Диктовка",
        "Запись и вставка текста голосом",
        "Handy",
    ),
    Module(
        "layout",
        "Помощник",
        "Раскладка RU / EN и инструменты браузера",
        "Clover",
    ),
    Module(
        "convert",
        "Конвертер",
        "Круговое меню · изображения и PDF",
        "Filee",
    ),
    Module(
        "trace",
        "Анализ FPS",
        "FPS и скачки времени кадра · CSV",
        "Stuttometer ETW",
    ),
    Module(
        "capture",
        "Снимки экрана",
        "Область, окно, экран и редактор снимков",
        "ShareX",
    ),
    Module(
        "camera",
        "Камера",
        "Кадр, настройки устройства и приватность",
        "Capture Broadcast",
    ),
    Module(
        "studio",
        "Студия записи",
        "Видео экрана, автозум и обрезка",
        "Recordly Studio",
    ),
    Module(
        "clicker",
        "Автокликер",
        "ЛКМ и ПКМ по клавише, таймер и лимит",
        "clicker",
    ),
];
pub fn available(id: &str) -> bool {
    CATALOG.iter().any(|m| m.0 == id)
}
pub struct Store(pub Connection);
impl Store {
    pub fn init(db: Connection) -> rusqlite::Result<Self> {
        db.execute_batch("CREATE TABLE IF NOT EXISTS prefs_v03(id TEXT PRIMARY KEY,enabled INTEGER NOT NULL); PRAGMA user_version=1;")?;
        Ok(Self(db))
    }
    pub fn enabled(&self, id: &str) -> rusqlite::Result<bool> {
        self.0.query_row(
            "SELECT EXISTS(SELECT 1 FROM prefs_v03 WHERE id=? AND enabled=1)",
            [id],
            |r| r.get(0),
        )
    }
    pub fn set(&self, id: &str, on: bool) -> rusqlite::Result<()> {
        if !available(id) {
            return Err(rusqlite::Error::InvalidParameterName(id.into()));
        }
        self.0.execute(
            "INSERT OR REPLACE INTO prefs_v03 VALUES (?,?)",
            params![id, on],
        )?;
        Ok(())
    }
}
#[derive(Clone, Debug, serde::Serialize, serde::Deserialize)]
pub struct Item(pub String, pub String, pub i32, pub bool);
#[derive(Clone, Default, serde::Serialize, serde::Deserialize)]
pub struct Request {
    pub key: String,
    pub value: i32,
    pub action: String,
}
pub type Output = Result<Vec<Item>, String>;
pub fn worker(run: impl FnOnce(Request) -> Output) {
    let result = std::env::args()
        .nth(1)
        .ok_or("Нет команды".to_string())
        .and_then(|s| serde_json::from_str(&s).map_err(|e| e.to_string()))
        .and_then(run);
    println!("{}", serde_json::to_string(&result).unwrap());
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn persistence() {
        let db = Store::init(Connection::open_in_memory().unwrap()).unwrap();
        assert!(!db.enabled("audio").unwrap());
        db.set("audio", true).unwrap();
        assert!(db.enabled("audio").unwrap());
        assert!(!db.enabled("battery").unwrap());
        db.set("audio", false).unwrap();
        assert!(!db.enabled("audio").unwrap());
        assert!(db.set("unknown", true).is_err());
    }
    #[test]
    fn unique() {
        let mut ids = std::collections::HashSet::new();
        for m in CATALOG {
            assert!(ids.insert(m.0));
        }
    }
}

#[derive(Debug, Clone, serde::Serialize, serde::Deserialize, PartialEq)]
pub struct Profile {
    #[serde(deserialize_with = "read_bands")]
    pub bands: [i32; 10],
    #[serde(deserialize_with = "read_hz")]
    pub hz: [i32; 10],
    #[serde(deserialize_with = "read_q")]
    pub q: [i32; 10],
    #[serde(default)]
    pub compression: i32,
    #[serde(default)]
    pub gate: i32,
    pub preamp: i32,
    pub denoise: i32,
    pub bypass: bool,
}
impl Default for Profile {
    fn default() -> Self {
        Self {
            bands: [0; 10],
            hz: [31, 63, 125, 250, 500, 1000, 2000, 4000, 8000, 16000],
            q: [10; 10],
            compression: 0,
            gate: 0,
            preamp: 0,
            denoise: 100,
            bypass: false,
        }
    }
}
#[derive(serde::Serialize, serde::Deserialize)]
pub struct Stream {
    pub source: String,
    pub target: String,
    pub mode: String,
    pub profile: Profile,
}

// A legacy 5-band filter occupies every second slot. New filters start flat.
fn expand<'de, D: serde::Deserializer<'de>>(
    d: D,
    mut out: [i32; 10],
) -> Result<[i32; 10], D::Error> {
    use serde::Deserialize;
    let data = Vec::<i32>::deserialize(d)?;
    if data.len() == 5 {
        for (i, v) in data.into_iter().enumerate() {
            out[2 * i + 1] = v;
        }
        Ok(out)
    } else {
        data.try_into()
            .map_err(|_| serde::de::Error::custom("ожидалось 5 или 10 полос"))
    }
}
fn read_bands<'de, D: serde::Deserializer<'de>>(d: D) -> Result<[i32; 10], D::Error> {
    expand(d, Profile::default().bands)
}
fn read_hz<'de, D: serde::Deserializer<'de>>(d: D) -> Result<[i32; 10], D::Error> {
    expand(d, Profile::default().hz)
}
fn read_q<'de, D: serde::Deserializer<'de>>(d: D) -> Result<[i32; 10], D::Error> {
    expand(d, Profile::default().q)
}
#[test]
fn import_old_eq() {
    let p:Profile=serde_json::from_str(r#"{"bands":[1,2,-1,0,3],"hz":[60,250,1100,4000,12000],"q":[8,12,10,5,12],"preamp":-2,"denoise":50,"bypass":false}"#).unwrap();
    assert_eq!(p.bands, [0, 1, 0, 2, 0, -1, 0, 0, 0, 3]);
    assert_eq!(p.q[1], 8);
    assert_eq!(p.hz[9], 12000);
    assert_eq!(p.hz[5], 1100);
    assert_eq!(
        serde_json::from_str::<Profile>(&serde_json::to_string(&p).unwrap()).unwrap(),
        p
    );
}
