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
        "Автогромкость, устройства и эквалайзер",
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
        "Управление экранами",
        "Monitorian DDC",
    ),
    Module(
        "preview",
        "Быстрый просмотр",
        "Текст и изображения по пробелу",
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
        "Ctrl + перетаскивание · PNG, JPG, BMP, GIF",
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
        "Персонажи и погоня за курсором",
        "Codex Pets Cat Cursor",
    ),
    Module("history", "История", "Журнал пиков CPU", "AppControl"),
    Module("tasks", "Процессы", "Поиск, CPU, память и потоки", "Argus"),
    Module(
        "cooling",
        "Охлаждение",
        "Температуры и обороты · чтение",
        "Fan Control",
    ),
    Module("home", "Умный дом", "Устройства и сценарии", "Яндекс"),
    Module(
        "wall",
        "Обои",
        "Анимированный ASCII-фон",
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
        "Разбор скачков времени кадра из CSV",
        "Stuttometer ETW",
    ),
];
pub fn available(id: &str) -> bool {
    CATALOG.iter().any(|m| m.0 == id)
}
pub struct Store(pub Connection);
impl Store {
    pub fn init(db: Connection) -> rusqlite::Result<Self> {
        db.execute_batch("CREATE TABLE IF NOT EXISTS prefs(id TEXT PRIMARY KEY,enabled INTEGER NOT NULL); PRAGMA user_version=1;")?;
        Ok(Self(db))
    }
    pub fn enabled(&self, id: &str) -> rusqlite::Result<bool> {
        self.0.query_row(
            "SELECT EXISTS(SELECT 1 FROM prefs WHERE id=? AND enabled=1)",
            [id],
            |r| r.get(0),
        )
    }
    pub fn set(&self, id: &str, on: bool) -> rusqlite::Result<()> {
        if !available(id) {
            return Err(rusqlite::Error::InvalidParameterName(id.into()));
        }
        self.0
            .execute("INSERT OR REPLACE INTO prefs VALUES (?,?)", params![id, on])?;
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
