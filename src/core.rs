use rusqlite::{params, Connection};
pub struct Module(
    pub &'static str,
    pub &'static str,
    pub &'static str,
    pub &'static str,
);
pub const CATALOG: &[Module] = &[
    Module("radial", "Радиальное меню", "Два уровня действий, хоткей и пресеты", "Radial menu"),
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
        "Кастомная панель задач",
        "Smooth · панель, Пуск и Alt+Tab",
        "Smooth",
    ),
    Module(
        "cat",
        "Сфинкс",
        "Сидячий и мультяшный варианты в 2D",
        "KuroCat Sphynx Sphinx",
    ),
    Module(
        "pets",
        "Codex Pets",
        "Три питомца с плавной анимацией",
        "BB Pets темы",
    ),
    Module(
        "history",
        "Диспетчер задач",
        "Список процессов, журнал запусков и уведомления",
        "AppControl Argus",
    ),
    Module(
        "tasks",
        "Процессы",
        "Дерево, CPU, порты и открытые файлы",
        "Argus",
    ),
    Module(
        "cooling",
        "Охлаждение и подсветка",
        "Датчики и кривые вентиляторов платы и GPU",
        "Fan Control",
    ),
    Module(
        "preview",
        "Быстрый просмотр",
        "Предпросмотр файлов при нажатии Space (пробел)",
        "QuickLook",
    ),
    Module(
        "brightness",
        "Яркость",
        "Яркость экранов из трея",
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
        "AsciiLive · живые обои и галерея",
        "AsciiLive",
    ),
    Module(
        "voice",
        "Диктовка и раскладка",
        "Речь в текст, автосмена RU ↔ EN и перевод",
        "Handy, Clover",
    ),
    Module("convert", "Конвертер", "Удерживайте Ctrl при перетаскивании файла", "Filee"),
    Module(
        "trace",
        "Анализ FPS",
        "FPS и скачки времени кадра · CSV",
        "Stuttometer ETW",
    ),
    Module(
        "capture",
        "Снимки экрана",
        "Захват и редактор снимков",
        "ShareX",
    ),
    Module(
        "camera",
        "Камера",
        "Изображение, жесты и фон",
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
    Module(
        "timer",
        "Таймер задач",
        "Круговой таймер, быстрые пресеты и отсчёт в трее",
        "Task Timer Pomodoro",
    ),
    Module("weather", "Погода", "Прогноз на сегодня, неделю и месяц", "Open-Meteo"),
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
    pub bands: [f64; 10],
    #[serde(deserialize_with = "read_hz")]
    pub hz: [f64; 10],
    #[serde(deserialize_with = "read_q")]
    pub q: [i32; 10],
    #[serde(default = "peak_shapes")]
    pub shape: [u8; 10],
    #[serde(default)]
    pub quick: [i32; 3],
    #[serde(default)]
    pub compression: i32,
    #[serde(default)]
    pub gate: i32,
    pub preamp: i32,
    pub denoise: i32,
    pub bypass: bool,
}
fn peak_shapes() -> [u8; 10] {
    [crate::equalizer::PEAK; 10]
}
impl Default for Profile {
    fn default() -> Self {
        Self {
            bands: [0.; 10],
            shape: peak_shapes(),
            quick: [0; 3],
            hz: [31, 63, 125, 250, 500, 1000, 2000, 4000, 8000, 16000].map(f64::from),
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
    pub profile: Profile,
}

// A legacy 5-band filter occupies every second slot. New filters start flat.
fn expand<'de, D: serde::Deserializer<'de>, T: serde::Deserialize<'de>>(
    d: D,
    mut out: [T; 10],
) -> Result<[T; 10], D::Error> {
    use serde::Deserialize;
    let data = Vec::<T>::deserialize(d)?;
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
fn read_bands<'de, D: serde::Deserializer<'de>>(d: D) -> Result<[f64; 10], D::Error> {
    expand(d, Profile::default().bands)
}
fn read_hz<'de, D: serde::Deserializer<'de>>(d: D) -> Result<[f64; 10], D::Error> {
    expand(d, Profile::default().hz)
}
fn read_q<'de, D: serde::Deserializer<'de>>(d: D) -> Result<[i32; 10], D::Error> {
    expand(d, Profile::default().q)
}
#[test]
fn import_old_eq() {
    let p:Profile=serde_json::from_str(r#"{"bands":[1,2,-1,0,3],"hz":[60,250,1100,4000,12000],"q":[8,12,10,5,12],"preamp":-2,"denoise":50,"bypass":false}"#).unwrap();
    assert_eq!(p.bands, [0, 1, 0, 2, 0, -1, 0, 0, 0, 3].map(f64::from));
    assert_eq!(p.q[1], 8);
    assert_eq!(p.hz[9], 12000.);
    assert_eq!(p.hz[5], 1100.);
    assert_eq!(p.shape, [1; 10]);
    assert_eq!(
        serde_json::from_str::<Profile>(&serde_json::to_string(&p).unwrap()).unwrap(),
        p
    );
}
