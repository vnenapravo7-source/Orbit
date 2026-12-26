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
        "brightness",
        "Яркость",
        "Экраны, связанная яркость и панель трея",
        "Monitorian DDC",
    ),
    Module(
        "preview",
        "Быстрый просмотр",
        "Пробел · PDF, текст, фото, аудио и видео",
        "QuickLook",
    ),
    Module(
        "layout",
        "Помощник",
        "Раскладка RU / EN · Ctrl + Alt + L",
        "Clover",
    ),
    Module(
        "convert",
        "Конвертер",
        "Ctrl + перетаскивание · 6 форматов",
        "Filee",
    ),
    Module(
        "capture",
        "Снимки экрана",
        "Ctrl + Alt + S / W / F · область, окно, экран",
        "ShareX",
    ),
    Module(
        "desktop",
        "Панель",
        "Панель окон · Ctrl + Alt + пробел",
        "Smooth",
    ),
    Module("cat", "Сфинкс", "Реакции на клавиатуру и мышь", "KuroCat"),
    Module(
        "pets",
        "Питомцы",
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
        "Локальная диктовка · Ctrl + Alt + D",
        "Handy",
    ),
    Module(
        "trace",
        "Плавность",
        "FPS и скачки времени кадра · CSV",
        "Stuttometer ETW",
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
    pub bands: [i32; 5],
    pub hz: [i32; 5],
    pub q: [i32; 5],
    pub preamp: i32,
    pub denoise: i32,
    pub bypass: bool,
}
impl Default for Profile {
    fn default() -> Self {
        Self {
            bands: [0; 5],
            hz: [60, 250, 1000, 4000, 12000],
            q: [10; 5],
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
