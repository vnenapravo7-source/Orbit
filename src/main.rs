#![windows_subsystem = "windows"]
use hub::core::*;
use slint::{ComponentHandle, Model, VecModel};
use std::{
    cell::RefCell,
    collections::{HashMap, HashSet, VecDeque},
    process::Child,
    rc::Rc,
    time::Duration,
};
mod packages;
mod platform;
slint::slint! {export {Hub,Card,Device} from "src/app.slint";}
use packages::{installed, module};
use std::sync::mpsc::{channel, Receiver, Sender};
type Status = Result<(), String>;
enum Event {
    Read(String, Output),
    Install(String),
    Progress(usize, usize, String),
}
struct State {
    db: Store,
    workers: HashMap<String, Child>,
    tx: Sender<Event>,
    rx: Receiver<Event>,
    busy: HashMap<String, VecDeque<Request>>,
    low: HashSet<String>,
    cache: HashMap<String, Vec<Item>>,
    eq: String,
    tick: u64,
}
fn native(id: &str) -> bool {
    matches!(id, "audio" | "battery" | "brightness")
}
fn err(e: impl ToString) -> String {
    e.to_string()
}
fn rows(ui: &Hub, items: &[Item], db: &Store) {
    let data: Vec<_> = items
        .iter()
        .map(|Item(key, title, level, muted)| Device {
            key: key.as_str().into(),
            title: title.as_str().into(),
            level: *level,
            muted: *muted,
            session: key.starts_with("app:"),
            output: key.starts_with("out:"),
            preferred: db
                .0
                .query_row(
                    "SELECT EXISTS(SELECT 1 FROM preferred WHERE device=?)",
                    [key],
                    |r| r.get(0),
                )
                .unwrap_or(false),
        })
        .collect();
    ui.set_devices(Rc::new(VecModel::from(data)).into());
}
fn enqueue(q: &mut VecDeque<Request>, r: Request) {
    if r.action == "set" || r.action == "prefer" {
        q.retain(|v| v.action != r.action || v.key != r.key);
    }
    q.push_back(r)
}
fn low_batteries(low: &mut HashSet<String>, items: &[Item]) -> Vec<String> {
    let mut alerts = Vec::new();
    for Item(key, title, level, _) in items {
        if *level > 20 {
            low.remove(key);
        } else if *level >= 0 && low.insert(key.clone()) {
            alerts.push(format!("{title} · {level}%"));
        }
    }
    alerts
}
impl State {
    fn pref(&self, key: &str, default: i32) -> i32 {
        self.db
            .0
            .query_row("SELECT value FROM settings WHERE id=?", [key], |r| r.get(0))
            .unwrap_or(default)
    }
    fn save(&self, key: &str, val: i32) -> Status {
        self.db
            .0
            .execute(
                "INSERT OR REPLACE INTO settings VALUES(?,?)",
                rusqlite::params![key, val],
            )
            .map_err(err)?;
        Ok(())
    }
    fn active(&self, id: &str) -> bool {
        installed(id) && self.db.enabled(id).unwrap_or(false)
    }
    fn catalog(&self, ui: &Hub) {
        let q = ui.get_query().to_lowercase();
        let mut n = 0;
        let mut cards = vec![];
        for m in CATALOG {
            let on = self.active(m.0);
            n += on as i32;
            if (!on && ui.get_page() == "active")
                || !format!("{} {} {} {}", m.0, m.1, m.2, m.3)
                    .to_lowercase()
                    .contains(&q)
            {
                continue;
            }
            cards.push(Card {
                id: m.0.into(),
                title: m.1.into(),
                info: m.2.into(),
                active: on,
                installed: installed(m.0),
                ready: packages::expected(m.0).is_some(),
            })
        }
        ui.set_count(n);
        ui.set_cards(Rc::new(VecModel::from(cards)).into());
    }
    fn launch(&mut self, ui: &Hub, id: &str) -> Status {
        if native(id) {
            if id == "audio" && self.pref("auto", 0) == 1 {
                self.guard(ui, true)?
            }
            if id == "audio" {
                ui.set_audio_key(platform::audio_hotkey(true).is_ok());
            }
            self.request(ui, id, Request::default());
        } else {
            let c = packages::start(id, ui.get_dark(), 0)?;
            self.workers.insert(id.into(), c);
        }
        Ok(())
    }
    fn guard(&mut self, ui: &Hub, on: bool) -> Status {
        if let Some(c) = self.workers.remove("audio") {
            packages::stop(c)
        }
        ui.set_guarded(false);
        if on {
            let c = packages::start("audio", false, ui.get_ceiling())?;
            self.workers.insert("audio".into(), c);
            ui.set_guarded(true);
        }
        self.save("auto", on as i32)
    }
    fn request(&mut self, ui: &Hub, id: &str, mut r: Request) {
        if !self.active(id) {
            return;
        }
        if let Some(pending) = self.busy.get_mut(id) {
            if !r.action.is_empty() {
                enqueue(pending, r);
            }
            return;
        }
        if id == "brightness" && r.action.is_empty() {
            r.action = "scan".into();
        }
        if !self.cache.contains_key(id) && ui.get_page() == id {
            ui.set_status("Поиск устройств…  До 8 секунд".into())
        }
        self.busy.insert(id.into(), VecDeque::new());
        let tx = self.tx.clone();
        let id = id.to_string();
        std::thread::spawn(move || {
            let res = packages::query(&id, r);
            let _ = tx.send(Event::Read(id, res));
        });
    }
    fn install(&self, ui: &Hub, key: &str) {
        if ui.get_downloading() {
            return;
        }
        let ids: Vec<_> = CATALOG
            .iter()
            .filter(|m| {
                (key == "all" || key == m.0)
                    && packages::expected(m.0).is_some()
                    && (!installed(m.0) || !self.active(m.0))
            })
            .map(|m| (m.0, m.1))
            .collect();
        ui.set_downloading(true);
        ui.set_status("Установка отдельных пакетов с проверкой SHA-256…".into());
        let tx = self.tx.clone();
        std::thread::spawn(move || {
            let mut failed = vec![];
            let total = ids.len();
            for (index, (id, name)) in ids.into_iter().enumerate() {
                if tx
                    .send(Event::Progress(index + 1, total, name.into()))
                    .is_err()
                {
                    return;
                }
                if let Err(e) = packages::install(id) {
                    failed.push(format!("{id} · {e}"))
                }
            }
            let msg = if failed.is_empty() {
                "Установлено. Включите нужные функции в каталоге.".to_owned()
            } else {
                format!("Ошибок: {}. {}", failed.len(), failed[0])
            };
            let _ = tx.send(Event::Install(msg));
        });
    }
    fn go(&mut self, ui: &Hub, id: &str) -> Status {
        let m = CATALOG.iter().find(|m| m.0 == id);
        if let Some(m) = m {
            if !self.active(id) {
                self.go(ui, "")?;
                ui.set_query(m.1.into());
                self.catalog(ui);
                ui.set_status("Сначала установите и включите модуль".into());
                return Ok(());
            }
            if !native(id) {
                return packages::show(id);
            }
        }
        ui.set_page(id.into());
        ui.set_heading(
            m.map_or(
                match id {
                    "active" => "Включённые",
                    "about" => "Orbit   0.2",
                    "eq" => "Эквалайзер",
                    _ => "Каталог",
                },
                |m| m.1,
            )
            .into(),
        );
        ui.set_query("".into());
        ui.set_status("".into());
        ui.set_mixer(false);
        if native(id) {
            rows(ui, self.cache.get(id).map_or(&[], Vec::as_slice), &self.db);
            self.request(ui, id, Request::default())
        } else {
            self.catalog(ui);
            if id.is_empty() {
                ui.set_status(
                    "Установите нужные модули. Включённые функции остаются в трее.".into(),
                );
            }
        }
        Ok(())
    }
    fn action(&mut self, ui: &Hub, action: &str, key: &str, value: i32) -> Status {
        let page = ui.get_page();
        match action {
            "exit" => slint::quit_event_loop().map_err(err)?,
            "refresh" => self.request(ui, &page, Request::default()),
            "filter" => self.catalog(ui),
            "theme" => {
                ui.set_dark(!ui.get_dark());
                self.save("dark", ui.get_dark() as i32)?;
            }
            "install" => self.install(ui, key),
            "toggle" => {
                if !installed(key) {
                    return Err("Пакет не установлен".into());
                }
                let on = !self.active(key);
                self.db.set(key, on).map_err(err)?;
                if on {
                    if let Err(e) = self.launch(ui, key) {
                        self.db.set(key, false).map_err(err)?;
                        return Err(e);
                    }
                } else {
                    if let Some(c) = self.workers.remove(key) {
                        packages::stop(c)
                    }
                    if key == "audio" {
                        if ui.get_audio_key() {
                            let _ = platform::audio_hotkey(false);
                            ui.set_audio_key(false);
                        }
                        ui.set_guarded(false)
                    }
                    self.cache.remove(key);
                    if let Some(q) = self.busy.get_mut(key) {
                        q.clear();
                    }
                }
                self.catalog(ui);
                ui.set_status(
                    if on {
                        match key{
 "preview"=>"В Проводнике выделите файл и нажмите пробел. Esc закрывает просмотр.",
 "capture"=>"Ctrl + Alt + S — область, F — экран, W — окно. Снимки в Изображения / Orbit и буфере.",
 "convert"=>"Ctrl + перетаскивание файла или Ctrl + Alt + C. Отпустите на нужном формате.",
 "layout"=>"Выделите фразу в редакторе и нажмите Ctrl + Alt + L.",
 _=>"Модуль включён"}
                    } else {
                        "Модуль выключен"
                    }
                    .into(),
                );
            }
            "remove" if !self.active(key) && available(key) => {
                if self.busy.contains_key(key) || ui.get_downloading() {
                    return Err("Дождитесь окончания операции".into());
                }
                std::fs::remove_file(module(key)).map_err(err)?;
                self.db.set(key, false).map_err(err)?;
                self.catalog(ui);
                ui.set_status("Модуль удалён".into());
            }
            "guard" if self.active("audio") => self.guard(ui, !ui.get_guarded())?,
            "limit" => {
                ui.set_ceiling(value);
                self.save("limit", value)?;
                if ui.get_guarded() {
                    self.guard(ui, true)?
                }
            }
            "sound" => platform::settings(),
            "eq" => {
                self.eq = key.into();
                let text = ui
                    .get_devices()
                    .iter()
                    .find(|d| d.key == key)
                    .map(|d| d.title)
                    .unwrap_or_default();
                ui.set_eq_title(text);
                ui.set_gains(
                    Rc::new(VecModel::from(
                        (0..5)
                            .map(|i| self.pref(&format!("{key}/{i}"), 0))
                            .collect::<Vec<_>>(),
                    ))
                    .into(),
                );
                self.go(ui, "eq")?
            }
            "gain" => ui
                .get_gains()
                .set_row_data(key.parse::<usize>().map_err(err)?, value),
            "save" => {
                for (i, v) in ui.get_gains().iter().enumerate() {
                    self.save(&format!("{}/{i}", self.eq), v)?
                }
                self.export_eq()?;
                ui.set_status(
                    "Профили обновлены. Подключите Orbit-EQ.txt через Include в Equalizer APO."
                        .into(),
                );
                let _ = std::process::Command::new("explorer.exe")
                    .arg(packages::root())
                    .spawn();
            }
            "prefer" => {
                let flow = if key.starts_with("out:") { "out" } else { "in" };
                if self
                    .db
                    .0
                    .execute("DELETE FROM preferred WHERE device=?", [key])
                    .map_err(err)?
                    == 0
                {
                    self.db
                        .0
                        .execute("INSERT OR REPLACE INTO preferred VALUES (?,?)", [flow, key])
                        .map_err(err)?;
                    self.request(
                        ui,
                        "audio",
                        Request {
                            action: "prefer".into(),
                            key: key.into(),
                            value: 0,
                        },
                    );
                } else {
                    self.request(ui, "audio", Request::default());
                }
            }
            "set" | "mute" | "screen" => self.request(
                ui,
                if action == "screen" {
                    "brightness"
                } else {
                    page.as_str()
                },
                Request {
                    action: if action == "mute" { "mute" } else { "set" }.into(),
                    key: key.into(),
                    value,
                },
            ),
            _ => {}
        }
        Ok(())
    }
    fn export_eq(&self) -> Status {
        let mut config = String::new();
        let mut q = self
            .db
            .0
            .prepare(
                "SELECT DISTINCT substr(id,1,length(id)-2) FROM settings WHERE id LIKE 'out:%/0'",
            )
            .map_err(err)?;
        for record in q.query_map([], |r| r.get::<_, String>(0)).map_err(err)? {
            let key = record.map_err(err)?;
            let Some(guid) = key.split(".{").last().and_then(|s| s.strip_suffix('}')) else {
                continue;
            };
            if guid.len() != 36 || !guid.chars().all(|c| c.is_ascii_hexdigit() || c == '-') {
                continue;
            }
            let gains: Vec<_> = (0..5)
                .map(|i| self.pref(&format!("{key}/{i}"), 0))
                .collect();
            config+=&format!("Device: {{{guid}}}\r\nPreamp: {} dB\r\nGraphicEQ: 60 {}; 250 {}; 1000 {}; 4000 {}; 12000 {}\r\n",-gains.iter().max().copied().unwrap_or(0).max(0),gains[0],gains[1],gains[2],gains[3],gains[4]);
        }
        if config.is_empty() {
            return Err("Нет идентификатора устройства для APO".into());
        }
        config += "Device: all\r\n";
        std::fs::write(packages::root().join("Orbit-EQ.txt"), config).map_err(err)
    }
    fn tick(&mut self, ui: &Hub) {
        self.tick += 1;
        while let Ok(event) = self.rx.try_recv() {
            match event {
                Event::Progress(n, total, name) => {
                    if ui.get_page().is_empty() || ui.get_page() == "active" {
                        ui.set_status(
                            format!("Установка {n} из {total} · {name} · проверка SHA-256").into(),
                        );
                    }
                }
                Event::Install(msg) => {
                    ui.set_downloading(false);
                    self.catalog(ui);
                    ui.set_status(msg.into());
                }
                Event::Read(id, res) => {
                    let mut pending = self.busy.remove(&id).unwrap_or_default();
                    if !self.active(&id) {
                        continue;
                    }
                    let msg = match res {
                        Ok(items) => {
                            let msg = if items.is_empty() {
                                match id.as_str() {
                                    "battery" => {
                                        "Нет показаний Bluetooth или поддерживаемых USB-приёмников."
                                    }
                                    "brightness" => "Мониторы недоступны. Проверьте DDC/CI.",
                                    _ => "Нет активных аудиоустройств.",
                                }
                            } else {
                                match id.as_str(){"battery"=>"Windows и HID · обновление каждые 30 с. Данные Bluetooth могут быть устаревшими.","brightness"=>"Выберите уровень на шкале. Правый клик по Orbit в трее открывает быстрое управление.",_=>"«Приоритет» выбирает стандартный вход или выход и возвращает его при подключении. Для звонков действует выбор Windows."}
                            };
                            if id == "battery" {
                                let alerts = low_batteries(&mut self.low, &items);
                                if !alerts.is_empty()
                                    && platform::low_battery(&alerts.join(", ")).is_err()
                                {
                                    ui.set_status(
                                        format!("Низкий заряд · {}", alerts.join(", ")).into(),
                                    );
                                }
                            }
                            if id == "audio" {
                                let old = self.cache.get("audio");
                                for item in &items {
                                    if (item.0.starts_with("out:") || item.0.starts_with("in:"))
                                        && !old.is_some_and(|v| v.iter().any(|d| d.0 == item.0))
                                        && self.db.0.query_row("SELECT EXISTS(SELECT 1 FROM preferred WHERE device=?)",[&item.0],|r|r.get::<_,bool>(0)).unwrap_or(false)
                                    {
                                        enqueue(&mut pending, Request {action:"prefer".into(),key:item.0.clone(),value:0});
                                    }
                                }
                            }
                            if ui.get_page() == id.as_str() {
                                rows(ui, &items, &self.db)
                            }
                            self.cache.insert(id.clone(), items);
                            msg.to_owned()
                        }
                        Err(e) => {
                            if id != "audio" {
                                self.cache.remove(&id);
                            }
                            if ui.get_page() == id.as_str() {
                                rows(ui, &[], &self.db)
                            }
                            e
                        }
                    };
                    if ui.get_page() == id.as_str() {
                        ui.set_status(msg.into())
                    }
                    for r in pending {
                        self.request(ui, &id, r)
                    }
                }
            }
        }
        if self.tick.is_multiple_of(10) {
            let dead: Vec<_> = self
                .workers
                .iter_mut()
                .filter_map(|(id, c)| matches!(c.try_wait(), Ok(Some(_))).then(|| id.clone()))
                .collect();
            for id in dead {
                self.workers.remove(&id);
                if id == "audio" {
                    ui.set_guarded(false);
                    let _ = self.save("auto", 0);
                } else {
                    let _ = self.db.set(&id, false);
                }
                self.catalog(ui);
                ui.set_status(
                    format!("Модуль {id} остановлен. Проверьте устройства и .NET Framework 4.8.")
                        .into(),
                );
            }
            for (id, period) in [("audio", 20), ("brightness", 60), ("battery", 300)] {
                if self.tick.is_multiple_of(period)
                    && (id != "audio"
                        || ui.get_page() == "audio" && ui.window().is_visible()
                        || self
                            .db
                            .0
                            .query_row("SELECT EXISTS(SELECT 1 FROM preferred)", [], |r| {
                                r.get::<_, bool>(0)
                            })
                            .unwrap_or(false))
                {
                    self.request(ui, id, Request::default())
                }
            }
        }
    }
}
fn main() -> Result<(), Box<dyn std::error::Error>> {
    if platform::existing() {
        return Ok(());
    }
    std::fs::create_dir_all(packages::root())?;
    let db = Store::init(rusqlite::Connection::open(
        packages::root().join("orbit-v2.db"),
    )?)?;
    db.0.execute_batch(
        "CREATE TABLE IF NOT EXISTS preferred(flow TEXT PRIMARY KEY,device TEXT NOT NULL)",
    )?;
    db.0.execute_batch(
        "CREATE TABLE IF NOT EXISTS settings(id TEXT PRIMARY KEY,value INTEGER NOT NULL)",
    )?;
    let ui = Hub::new()?;
    let (tx, rx) = channel();
    let mut s = State {
        db,
        workers: HashMap::new(),
        tx,
        rx,
        busy: HashMap::new(),
        low: HashSet::new(),
        cache: HashMap::new(),
        eq: String::new(),
        tick: 0,
    };
    ui.set_dark(s.pref("dark", 0) != 0);
    ui.set_ceiling(s.pref("limit", 50));
    s.go(&ui, "")?;
    let state = Rc::new(RefCell::new(s));
    let tray = platform::tray(&ui, state.clone());
    {
        let mut s = state.borrow_mut();
        for m in CATALOG {
            if s.active(m.0) {
                if let Err(e) = s.launch(&ui, m.0) {
                    ui.set_status(e.into());
                    s.db.set(m.0, false)?
                }
            }
        }
    }
    let weak = ui.as_weak();
    let app = state.clone();
    ui.on_nav(move |id| {
        if let Some(ui) = weak.upgrade() {
            if let Err(e) = app.borrow_mut().go(&ui, &id) {
                ui.set_status(e.into())
            }
        }
    });
    let weak = ui.as_weak();
    let app = state.clone();
    ui.on_action(move |a, k, v| {
        if let Some(ui) = weak.upgrade() {
            if let Err(e) = app.borrow_mut().action(&ui, &a, &k, v) {
                ui.set_status(e.into())
            }
        }
    });
    let weak = ui.as_weak();
    let app = state.clone();
    let timer = slint::Timer::default();
    timer.start(
        slint::TimerMode::Repeated,
        Duration::from_millis(100),
        move || {
            if let Some(ui) = weak.upgrade() {
                if let Ok(mut s) = app.try_borrow_mut() {
                    s.tick(&ui)
                }
            }
        },
    );
    if tray.is_ok() {
        ui.window()
            .on_close_requested(|| slint::CloseRequestResponse::HideWindow);
        ui.show()?;
        slint::run_event_loop_until_quit()?
    } else {
        ui.run()?
    }
    for (_, c) in state.borrow_mut().workers.drain() {
        packages::stop(c)
    }
    Ok(())
}

#[test]
fn separate_actions() {
    let mut q = VecDeque::new();
    for (key, value) in [("A", 20), ("B", 50), ("A", 80)] {
        enqueue(
            &mut q,
            Request {
                key: key.into(),
                action: "set".into(),
                value,
            },
        );
    }
    assert_eq!(q.len(), 2);
    assert_eq!((q[0].value, q[1].value), (50, 80));
}
#[test]
fn low_notified_once() {
    let mut state = HashSet::new();
    let mut check =
        |v| low_batteries(&mut state, &[Item("1".into(), "Mouse".into(), v, false)]).len();
    assert_eq!(
        [check(20), check(-1), check(15), check(36), check(19)],
        [1, 0, 0, 0, 1]
    );
}
