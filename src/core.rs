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
        "Громкость, микрофон и микшер",
        "Sonar Wale Sound Lock",
    ),
    Module(
        "battery",
        "Заряд",
        "Батареи подключённых устройств",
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
        "Исправление раскладки RU / EN",
        "Clover",
    ),
    Module("convert", "Конвертер", "Изображения в PNG и JPEG", "Filee"),
    Module("desktop", "Панель", "Запуск программ и виджеты", "Smooth"),
    Module("cat", "Сфинкс", "Реакции на клавиатуру и мышь", "KuroCat"),
    Module(
        "pets",
        "Питомцы",
        "Персонажи и погоня за курсором",
        "Codex Pets Cat Cursor",
    ),
    Module(
        "history",
        "История",
        "Нагрузка и доступ к сети",
        "AppControl",
    ),
    Module("tasks", "Процессы", "Приложения и соединения", "Argus"),
    Module(
        "cooling",
        "Охлаждение",
        "Датчики и кривые вентиляторов",
        "Fan Control",
    ),
    Module("home", "Умный дом", "Устройства и сценарии", "Яндекс"),
    Module(
        "wall",
        "Обои",
        "ASCII и видео на рабочем столе",
        "AsciiLive frame-rust",
    ),
    Module("voice", "Диктовка", "Локальное распознавание речи", "Handy"),
    Module(
        "trace",
        "Плавность",
        "Рывки кадров и звука",
        "Stuttometer ETW",
    ),
];
pub fn available(id: &str) -> bool {
    matches!(
        id,
        "audio" | "battery" | "brightness" | "preview" | "layout" | "convert"
    )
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
pub fn layout(s: &str) -> String {
    let en = "qwertyuiop[]asdfghjkl;'zxcvbnm,.`";
    let ru = "йцукенгшщзхъфывапролджэячсмитьбюё";
    let (a, b) = if s
        .chars()
        .any(|c| ru.contains(c.to_lowercase().next().unwrap()))
    {
        (ru, en)
    } else {
        (en, ru)
    };
    s.chars()
        .map(|c| {
            a.chars()
                .zip(b.chars())
                .find(|(k, _)| *k == c.to_lowercase().next().unwrap())
                .map_or(c, |(_, v)| {
                    if c.is_uppercase() {
                        v.to_uppercase().next().unwrap()
                    } else {
                        v
                    }
                })
        })
        .collect()
}
#[derive(Clone, Debug)]
pub struct Item(pub String, pub String, pub i32, pub bool);
#[derive(Clone, Default)]
pub struct Request {
    pub key: String,
    pub value: i32,
    pub action: String,
}
pub type Output = Result<Vec<Item>, String>;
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
        assert!(db.set("trace", true).is_err());
    }
    #[test]
    fn unique() {
        let mut ids = std::collections::HashSet::new();
        for m in CATALOG {
            assert!(ids.insert(m.0));
        }
    }
    #[test]
    fn switch() {
        assert_eq!(layout("Ghbdtn!"), "Привет!");
        assert_eq!(layout("руддщ"), "hello");
    }
}

/// Only reduce the current gain. The endpoint meter can be pre-fader,
/// so a sustained signal must not compound attenuation on every tick.
pub fn limited_gain(peak: f32, current: f32, target: f32) -> f32 {
    if !peak.is_finite() || peak <= 0.0 {
        return current;
    }
    current.min(target.clamp(0.1, 1.0) / peak)
}
#[test]
fn limiter_never_boosts() {
    assert_eq!(limited_gain(0.0, 0.2, 0.5), 0.2);
    assert_eq!(limited_gain(1., 0.9, 0.5), 0.5);
    assert_eq!(limited_gain(1., 0.5, 0.5), 0.5);
    assert_eq!(limited_gain(f32::NAN, 0.2, 0.5), 0.2);
}
