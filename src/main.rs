#![windows_subsystem = "windows"]
mod backup;
mod charge;
mod maintenance;
mod meters;
mod shortcuts;

use hub::core::*;
use slint::{ComponentHandle, Model, VecModel};
use std::{
    cell::RefCell,
    collections::{HashMap, HashSet, VecDeque},
    process::Child,
    rc::Rc,
    time::Duration,
};
mod displays;
mod effects;
mod packages;
mod platform;
mod webp;
slint::slint! {export {Hub,Card,Device,BrightPanel,Shortcut} from "src/app.slint";}
use packages::{installed, module};
use std::sync::mpsc::{channel, Receiver, Sender};
type Status = Result<(), String>;
enum Event {
    Update(Result<Option<maintenance::Update>, String>),
    OpenTimeout(String, u32),
    Hardware(String, Output),
    Stream(u64, Option<String>),
    Read(String, Output),
    Install(String),
    Progress(usize, usize, String),
}
struct State {
    update: Option<maintenance::Update>,
    tray_ok: bool,
    fly: BrightPanel,
    charge: Option<charge::Widget>,
    db: Store,
    workers: HashMap<String, Child>,
    tx: Sender<Event>,
    rx: Receiver<Event>,
    busy: HashMap<String, VecDeque<Request>>,
    low: HashSet<String>,
    manual: HashSet<String>,
    cache: HashMap<String, Vec<Item>>,
    eq: String,
    tick: u64,
    serial: u64,
    last_profile: Option<(String, String, std::time::Instant)>,
}
fn native(id: &str) -> bool {
    matches!(id, "audio" | "battery" | "brightness")
}
fn err(e: impl ToString) -> String {
    e.to_string()
}
fn rows(ui: &Hub, items: &[Item], db: &Store, manual: &HashSet<String>) {
    ui.set_has_sessions(items.iter().any(|d| d.0.starts_with("app:")));
    let data: Vec<_> = items
        .iter()
        .map(|Item(key, title, level, muted)| Device {
            key: key.as_str().into(),
            title: title.as_str().into(),
            level: *level,
            muted: *muted,
            manual: manual.contains(key),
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
    let sessions: Vec<_> = data.iter().filter(|d| d.session).cloned().collect();
    if !ui.get_sessions().iter().eq(sessions.iter().cloned()) {
        ui.set_sessions(Rc::new(VecModel::from(sessions)).into());
    }
    let current = ui.get_devices();
    if current.row_count() != data.len() {
        ui.set_devices(Rc::new(VecModel::from(data)).into());
    } else {
        for (i, d) in data.into_iter().enumerate() {
            if current.row_data(i).as_ref() != Some(&d) {
                current.set_row_data(i, d);
            }
        }
    }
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
                size: packages::size(m.0).into(),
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
            if id == "battery" {
                self.charge = Some(charge::Widget::new(&self.db)?);
            }
            if id == "audio" && self.pref("auto", 0) == 1 {
                self.guard(ui, true)?
            }
            if id == "audio" {
                let binding = shortcuts::audio(&self.db);
                ui.set_audio_key(binding.1 != 0 && platform::audio_hotkey(Some(binding)).is_ok());
            }
            self.request(ui, id, Request::default());
        } else {
            let c = packages::start(
                id,
                ui.get_dark(),
                0,
                self.active("audio"),
                &shortcuts::env(&self.db, id),
            )?;
            self.workers.insert(id.into(), c);
        }
        Ok(())
    }
    fn guard(&mut self, ui: &Hub, on: bool) -> Status {
        if let Some(c) = self.workers.remove("audio") {
            packages::stop(c)
        }
        ui.set_guarded(false);
        self.manual.clear();
        if on {
            let c = packages::start("audio", false, ui.get_ceiling(), false, "")?;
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
                let pid = self.workers.get(id).ok_or("Модуль ещё не запущен")?.id();
                if packages::show(pid).is_err() {
                    let tx = self.tx.clone();
                    let id = id.to_owned();
                    std::thread::spawn(move || {
                        for _ in 0..50 {
                            std::thread::sleep(Duration::from_millis(100));
                            if packages::show(pid).is_ok() {
                                return;
                            }
                        }
                        let _ = tx.send(Event::OpenTimeout(id, pid));
                    });
                }
                return Ok(());
            }
        }
        ui.set_passkey("".into());
        ui.set_confirm(false);
        ui.set_selected_key(-1);
        ui.set_page(id.into());
        ui.set_heading(
            m.map_or(
                match id {
                    "active" => "Включённые",
                    "about" => concat!("sTools   ", env!("CARGO_PKG_VERSION")),
                    "settings" => "Настройки",
                    "eq" => "Эквалайзер",
                    "display" => "Настройка экрана",
                    "hardware" => "Драйвер устройства",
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
            rows(
                ui,
                self.cache.get(id).map_or(&[], Vec::as_slice),
                &self.db,
                &self.manual,
            );
            if id == "brightness" && ui.get_devices().row_count() == 0 {
                rows(ui, &displays::inventory(ui), &self.db, &self.manual);
            }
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
            "key-edit" | "key-reset" | "key-save" => self.edit_key(ui, action, value)?,
            "autorun" => {
                maintenance::toggle_start(!ui.get_autostart())?;
                ui.set_autostart(maintenance::autostart());
            }
            "archive" => {
                self.flush_profile()?;
                ui.set_passkey(backup::export()?.into());
                ui.set_confirm(false);
                ui.set_status(
                    "Копия сохранена. Скопируйте ключ и храните отдельно от файла.".into(),
                );
            }
            "backup-folder" => maintenance::folder(&backup::directory())?,
            "restore" => {
                if !ui.get_confirm() {
                    ui.set_confirm(true);
                    ui.set_status("Текущие настройки будут заменены. После восстановления откройте sTools снова.".into());
                } else {
                    ui.set_confirm(false);
                    self.flush_profile()?;
                    self.stop_stream(ui);
                    std::thread::scope(|scope| {
                        for (_, c) in self.workers.drain() {
                            scope.spawn(move || packages::stop(c));
                        }
                    });
                    if let Err(e) = backup::restore(ui.get_passkey().trim()) {
                        for m in CATALOG {
                            if self.active(m.0) {
                                self.launch(ui, m.0)?
                            }
                        }
                        return Err(e);
                    }
                    slint::quit_event_loop().map_err(err)?;
                }
            }
            "update" => {
                if self.update.is_some() {
                    self.flush_profile()?;
                    self.update.as_ref().unwrap().replace()?;
                    slint::quit_event_loop().map_err(err)?
                } else if !ui.get_checking() {
                    ui.set_checking(true);
                    let tx = self.tx.clone();
                    std::thread::spawn(move || {
                        let _ = tx.send(Event::Update(maintenance::check()));
                    });
                }
            }
            "frame" => match value {
                0 => ui.window().set_minimized(true),
                1 => ui.window().set_maximized(!ui.window().is_maximized()),
                _ if self.tray_ok => ui.hide().map_err(err)?,
                _ => slint::quit_event_loop().map_err(err)?,
            },
            "drag" | "resize" => {
                use slint::winit_030::{winit::window::ResizeDirection, WinitWindowAccessor};
                ui.window().with_winit_window(|w| {
                    if action == "drag" {
                        w.drag_window()
                    } else {
                        w.drag_resize_window(ResizeDirection::SouthEast)
                    }
                });
            }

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
                if on && platform::old_version() {
                    return Err(
                        "Сначала выйдите из старой версии Orbit через её значок в трее.".into(),
                    );
                }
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
                        self.manual.clear();
                        self.stop_stream(ui);
                        if let Some(voice) = self.workers.remove("voice") {
                            packages::stop(voice);
                            self.launch(ui, "voice")?;
                        }
                        if ui.get_audio_key() {
                            let _ = platform::audio_hotkey(None);
                            ui.set_audio_key(false);
                        }
                        ui.set_guarded(false)
                    }
                    if key == "battery" {
                        if let Some(c) = self.charge.take() {
                            c.hide();
                        }
                    }
                    if key == "brightness" {
                        let _ = self.fly.hide();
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
 "preview"=>"Выделите файл в Проводнике. По умолчанию пробел открывает просмотр, Esc закрывает.",
 "capture"=>"Выберите тип снимка в окне модуля или назначьте сочетания в настройках.",
 "convert"=>"Перетащите файл с зажатым Ctrl на нужный формат.",
 "layout"=>"Выделите фразу и используйте сочетание из настроек.",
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
            "guard" if self.active("audio") && !platform::old_version() => {
                self.guard(ui, !ui.get_guarded())?
            }
            "manual" if ui.get_guarded() && key.starts_with("app:") => {
                use std::io::Write;
                let items = self
                    .cache
                    .get("audio")
                    .ok_or("Обновите список приложений")?;
                if !items.iter().any(|d| d.0 == key) {
                    return Err("Сеанс уже завершён".into());
                }
                let mut next = self.manual.clone();
                if !next.remove(key) {
                    next.insert(key.to_owned());
                }
                let command = serde_json::to_string(&next).map_err(err)?;
                let input = self
                    .workers
                    .get_mut("audio")
                    .and_then(|c| c.stdin.as_mut())
                    .ok_or("Автогромкость отключена")?;
                writeln!(input, "{command}").map_err(err)?;
                self.manual = next;
                rows(ui, items, &self.db, &self.manual);
            }
            "limit" => {
                ui.set_ceiling(value);
                self.save("limit", value)?;
                if ui.get_guarded() {
                    use std::io::Write;
                    let stdin = self
                        .workers
                        .get_mut("audio")
                        .and_then(|c| c.stdin.as_mut())
                        .ok_or("Автогромкость остановлена")?;
                    writeln!(stdin, "{value}").map_err(err)?;
                }
            }
            "panel" => self.panel(ui)?,
            "sync" => {
                ui.set_sync(!ui.get_sync());
                self.fly.set_sync(ui.get_sync());
                self.save("sync", ui.get_sync() as i32)?;
            }
            "display" => self.display_settings(ui, key)?,
            "apply-display" => self.apply_display(ui)?,
            "screen" | "set" if action == "screen" || page == "brightness" => {
                self.display_command(ui, key, value)
            }
            "widget" => {
                if let Some(c) = &self.charge {
                    let on = c.toggle(&self.db)?;
                    ui.set_status(
                        if on {
                            "Виджет включён · перетащите его в удобное место"
                        } else {
                            "Виджет скрыт"
                        }
                        .into(),
                    );
                }
            }
            "rename-battery" => {
                if let Some(c) = &self.charge {
                    let item = self
                        .cache
                        .get("battery")
                        .and_then(|v| v.iter().find(|d| d.0 == key))
                        .ok_or("Устройство отключено")?;
                    c.rename(&self.db, item, value == 1)?;
                }
            }
            "sound" => platform::settings(),
            "eq" => {
                self.edit(ui, key)?;
                ui.set_eq_details(value == 1);
            }
            "hardware" => self.hardware(ui, key, value)?,
            "back-eq" => {
                self.go(ui, "eq")?;
                self.eq_status(ui);
            }
            "gain" | "freq" | "width" | "preamp" | "compression" | "gate" | "noise" | "bypass"
            | "preset" => self.adjust(ui, action, key, value)?,
            "stream" => self.stream(ui, key)?,
            "licenses" => {
                let file = packages::root().join("ThirdParty-0.4.2.txt");
                let data = flate2::read::GzDecoder::new(
                    &include_bytes!("../assets/ThirdParty.txt.gz")[..],
                );
                std::io::copy(
                    &mut std::io::Read::take(data, 4_194_304),
                    &mut std::fs::File::create(&file).map_err(err)?,
                )
                .map_err(err)?;
                let system =
                    std::path::PathBuf::from(std::env::var_os("SystemRoot").ok_or("Нет Windows")?);
                let mut child = std::process::Command::new(system.join("System32/notepad.exe"))
                    .arg(file)
                    .spawn()
                    .map_err(err)?;
                std::thread::spawn(move || child.wait());
            }
            "recordings" => {
                let path = packages::root().join("Recordings");
                std::fs::create_dir_all(&path).map_err(err)?;
                std::process::Command::new("explorer.exe")
                    .arg(path)
                    .spawn()
                    .map_err(err)?;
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
            "set" | "mute" => self.request(
                ui,
                page.as_str(),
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
    fn tick(&mut self, ui: &Hub) {
        self.tick += 1;
        if self
            .last_profile
            .as_ref()
            .is_some_and(|x| x.2.elapsed() >= Duration::from_millis(220))
        {
            if let Err(e) = self.flush_profile() {
                ui.set_status(e.into());
            }
        }
        while let Ok(event) = self.rx.try_recv() {
            match event {
                Event::Hardware(key, res) => {
                    ui.set_driver_busy(false);
                    if self.eq != key || ui.get_page() != "hardware" {
                        continue;
                    }
                    match res {
                        Ok(items) if !items.is_empty() => {
                            rows(ui, &items, &self.db, &self.manual);
                            ui.set_status("Параметры записываются в драйвер и остаются после выхода из sTools.".into());
                        }
                        result => {
                            rows(ui, &[], &self.db, &self.manual);
                            let reason =
                                result.err().map(|e| format!(" · {e}")).unwrap_or_default();
                            ui.set_status(format!("Драйвер не предоставил этот регулятор{reason}. Доступна встроенная обработка sTools.").into());
                        }
                    }
                }
                Event::Stream(token, line) => {
                    if self.serial != token {
                        continue;
                    }
                    if let Some(text) = line {
                        ui.set_status(text.into());
                    } else {
                        self.stop_stream(ui);
                        if !ui.get_status().starts_with("Ошибка") {
                            ui.set_status("Обработка завершена".into());
                        }
                    }
                }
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
                Event::OpenTimeout(id, pid) => {
                    if self.workers.get(&id).is_some_and(|c| c.id() == pid) {
                        ui.set_status(format!("{id} · окно не ответило за 5 секунд.").into());
                    }
                }
                Event::Update(result) => {
                    ui.set_checking(false);
                    match result {
                        Ok(Some(u)) => {
                            ui.set_new_version(u.tag.clone().into());
                            self.update = Some(u);
                            ui.set_status(
                                "Новая версия загружена. После замены откройте sTools снова."
                                    .into(),
                            )
                        }
                        Ok(None) => ui.set_status("Установлена последняя версия".into()),
                        Err(e) => ui.set_status(e.into()),
                    }
                }
                Event::Read(id, res) => {
                    let mut pending = self.busy.remove(&id).unwrap_or_default();
                    if !self.active(&id) {
                        continue;
                    }
                    let mut display_error = None;
                    let res = if id == "brightness" && !matches!(&res,Ok(v) if !v.is_empty()) {
                        let fallback = displays::inventory(ui);
                        if !fallback.is_empty() {
                            display_error = res.err();
                            Ok(fallback)
                        } else {
                            res
                        }
                    } else {
                        res
                    };
                    let msg = match res {
                        Ok(mut items) => {
                            if id == "brightness" {
                                displays::names(&self.db, &mut items);
                            }
                            let msg = if items.is_empty() {
                                match id.as_str() {
                                    "battery" => {
                                        "Нет показаний Bluetooth или поддерживаемых USB-приёмников."
                                    }
                                    "brightness" => {
                                        "Windows не вернула ни одного активного экрана."
                                    }
                                    _ => "Нет активных аудиоустройств.",
                                }
                            } else {
                                match id.as_str(){"battery"=>"Windows и HID · обновление каждые 30 с. Данные Bluetooth могут быть устаревшими.","brightness"=>"Левый клик по sTools в трее открывает ползунки доступных экранов.",_=>"«Приоритет» выбирает стандартный вход или выход и возвращает его при подключении. Для звонков действует выбор Windows."}
                            };
                            if id == "battery" {
                                charge::names(&self.db, &mut items);
                                if let Some(c) = &self.charge {
                                    c.update(&self.db, &items);
                                }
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
                                self.manual.retain(|key| items.iter().any(|d| &d.0 == key));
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
                                rows(ui, &items, &self.db, &self.manual)
                            }
                            self.cache.insert(id.clone(), items);
                            display_error.unwrap_or_else(|| msg.to_owned())
                        }
                        Err(e) => {
                            if id == "battery" {
                                if let Some(c) = &self.charge {
                                    c.hide();
                                }
                            }
                            if id != "audio" {
                                self.cache.remove(&id);
                            }
                            if ui.get_page() == id.as_str() {
                                rows(ui, &[], &self.db, &self.manual)
                            }
                            e
                        }
                    };
                    if id == "brightness" {
                        self.fly.set_message(msg.as_str().into());
                        self.update_panel();
                    }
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
                .filter_map(|(id, c)| {
                    if id == "stream" {
                        None
                    } else {
                        c.try_wait()
                            .ok()
                            .flatten()
                            .map(|status| (id.clone(), status))
                    }
                })
                .collect();
            for (id, status) in dead {
                self.workers.remove(&id);
                if id == "audio" {
                    ui.set_guarded(false);
                    let _ = self.save("auto", 0);
                } else {
                    let _ = self.db.set(&id, false);
                }
                self.catalog(ui);
                ui.set_status(packages::exit_reason(&id, status).into());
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
    if std::env::args().nth(1).as_deref() == Some("--decode-webp") {
        return webp::decode();
    }
    if platform::existing() {
        return Ok(());
    }
    let software = std::env::args_os().any(|arg| arg == "--software");
    match run_ui(software) {
        Err(err) if !software && err.is::<slint::PlatformError>() => {
            // A platform can only be selected once per process.
            std::process::Command::new(std::env::current_exe()?)
                .arg("--software")
                .spawn()?;
            Ok(())
        }
        result => result,
    }
}
fn run_ui(software: bool) -> Result<(), Box<dyn std::error::Error>> {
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
    db.0.execute_batch(
        "CREATE TABLE IF NOT EXISTS profiles(device TEXT PRIMARY KEY,data TEXT NOT NULL)",
    )?;
    db.0.execute_batch(
        "CREATE TABLE IF NOT EXISTS names(device TEXT PRIMARY KEY,name TEXT NOT NULL)",
    )?;
    db.0.execute_batch(
        "CREATE TABLE IF NOT EXISTS hotkeys(action TEXT PRIMARY KEY,mods INTEGER,vk INTEGER)",
    )?;
    backup::recover()?;
    let mut backend = slint::BackendSelector::new().backend_name("winit".into());
    if software {
        backend = backend.renderer_name("software".into());
    }
    backend
        .with_winit_custom_application_handler(platform::IdleGuard::default())
        .with_winit_window_attributes_hook(|attrs| attrs.with_transparent(false))
        .select()?;
    let ui = Hub::new()?;
    ui.set_autostart(maintenance::autostart());
    shortcuts::refresh(&ui, &db);
    // The WGL surface can be allocated at the minimum size on the first frame.
    // Present again after the initial DPI and client-area resize have settled.
    if !software {
        let first = ui.as_weak();
        let pending = std::cell::Cell::new(true);
        let _ = ui.window().set_rendering_notifier(move |state, _| {
            if matches!(state, slint::RenderingState::AfterRendering) && pending.replace(false) {
                let first = first.clone();
                slint::Timer::single_shot(Duration::from_millis(32), move || {
                    if let Some(ui) = first.upgrade() {
                        ui.window().request_redraw();
                    }
                });
            }
        });
    }
    ui.set_offline(cfg!(feature = "offline"));
    let (tx, rx) = channel();
    let fly = BrightPanel::new()?;
    displays::connect(&ui, &fly);
    let mut s = State {
        update: None,
        tray_ok: false,
        fly,
        charge: None,
        db,
        workers: HashMap::new(),
        tx,
        rx,
        busy: HashMap::new(),
        low: HashSet::new(),
        manual: HashSet::new(),
        cache: HashMap::new(),
        eq: String::new(),
        tick: 0,
        serial: 0,
        last_profile: None,
    };
    ui.set_sync(s.pref("sync", 0) != 0);
    ui.set_step(s.pref("step", 5));
    ui.set_dark(s.pref("dark", 0) != 0);
    ui.set_ceiling(s.pref("limit", 50));
    // Carry installed modules across the first full-bundle launch. Never run or
    // copy binaries from the older version. The original settings DB stays in place.
    let migration = concat!("migrated/", env!("CARGO_PKG_VERSION"));
    if cfg!(feature = "offline") && s.pref(migration, 0) == 0 && !platform::old_version() {
        if let Some(previous) = ["v0.4.1", "v0.4.0", "v0.3.1", "v0.3.0"]
            .map(|v| packages::root().join(v))
            .into_iter()
            .find(|p| p.is_dir())
        {
            for m in CATALOG {
                if previous.join(format!("{}.exe", m.0)).is_file() && !installed(m.0) {
                    packages::install(m.0)?;
                }
            }
        }
        s.save(migration, 1)?;
    }
    s.go(&ui, "")?;
    if platform::old_version() {
        ui.set_status(
            "В трее запущена старая версия Orbit. Выйдите из неё перед включением модулей.".into(),
        );
    }
    let state = Rc::new(RefCell::new(s));
    let tray = platform::tray(&ui, state.clone());
    state.borrow_mut().tray_ok = tray.is_ok();
    {
        let mut s = state.borrow_mut();
        for m in CATALOG {
            if s.active(m.0) && !platform::old_version() {
                if let Err(e) = s.launch(&ui, m.0) {
                    ui.set_status(e.into());
                    s.db.set(m.0, false)?
                }
            }
        }
    }
    let weak = ui.as_weak();
    let app = state.clone();
    let history = Rc::new(RefCell::new((Vec::<String>::new(), Vec::<String>::new())));
    let stack = history.clone();
    ui.on_nav(move |id| {
        if let Some(ui) = weak.upgrade() {
            let from = ui.get_page();
            if let Err(e) = app.borrow_mut().go(&ui, &id) {
                ui.set_status(e.into())
            } else if from != ui.get_page()
                && !matches!(from.as_str(), "eq" | "hardware" | "display")
            {
                let mut h = stack.borrow_mut();
                if h.0.len() >= 64 {
                    h.0.remove(0);
                }
                h.0.push(from.to_string());
                h.1.clear();
            }
        }
    });
    use slint::winit_030::{
        winit::event::{ElementState, MouseButton, WindowEvent},
        EventResult, WinitWindowAccessor,
    };
    let weak = ui.as_weak();
    let app = state.clone();
    ui.window().on_winit_window_event(move |_, ev| {
        if let WindowEvent::MouseInput {
            state: ElementState::Pressed,
            button: button @ (MouseButton::Back | MouseButton::Forward),
            ..
        } = ev
        {
            if let Some(ui) = weak.upgrade() {
                let from = ui.get_page().to_string();
                let mut h = history.borrow_mut();
                let backward = *button == MouseButton::Back;
                let dest = match (backward, from.as_str()) {
                    (true, "eq" | "hardware") => Some("audio".to_string()),
                    (true, "display") => Some("brightness".to_string()),
                    (true, _) => h.0.pop(),
                    _ => h.1.pop(),
                };
                if let Some(page) = dest {
                    if let Err(e) = app.borrow_mut().go(&ui, &page) {
                        ui.set_status(e.into());
                    } else if !matches!(from.as_str(), "eq" | "hardware" | "display") {
                        if backward {
                            h.1.push(from);
                        } else {
                            h.0.push(from);
                        }
                    }
                }
            }
            return EventResult::PreventDefault;
        }
        EventResult::Propagate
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
    let mut peaks = meters::Peaks::default();
    timer.start(
        slint::TimerMode::Repeated,
        Duration::from_millis(100),
        move || {
            if let Some(ui) = weak.upgrade() {
                if let Ok(mut s) = app.try_borrow_mut() {
                    s.tick(&ui);
                    peaks.tick(&ui);
                }
            }
        },
    );
    let result = if tray.is_ok() {
        ui.window()
            .on_close_requested(|| slint::CloseRequestResponse::HideWindow);
        if std::env::args_os().any(|a| a == "--tray") {
            slint::run_event_loop_until_quit()
        } else {
            ui.show().and_then(|_| slint::run_event_loop_until_quit())
        }
    } else {
        ui.run()
    };
    let saved = state.borrow_mut().flush_profile();
    std::thread::scope(|scope| {
        for (_, c) in state.borrow_mut().workers.drain() {
            scope.spawn(move || packages::stop(c));
        }
    });
    saved?;
    result?;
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
