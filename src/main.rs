#![windows_subsystem = "windows"]
mod backup;
mod charge;
mod chrome;
mod dashboard;
mod maintenance;
mod meters;
mod module_faults;
mod navigation;
mod quick;
mod quick_camera;
mod route_notice;
mod routing;
mod shade;
mod shortcuts;
mod storage;
mod theme_transition;

use hub::core::*;
use slint::{ComponentHandle, Model, VecModel};
use std::{
    cell::RefCell,
    collections::{HashMap, HashSet, VecDeque},
    process::Child,
    rc::Rc,
    time::Duration,
};
mod display_refresh;
mod displays;
mod app_icon;
mod clicker_settings;
mod effects;
mod lighting;
mod packages;
mod pets_runtime;
mod platform;
mod poll;
mod webp;
slint::slint! {export {Hub,BrightPanel,StorageRow} from "src/app.slint"; export {Card,Device,DisplayTile,RouteColumn,RouteRow,Shortcut,Theme} from "src/controls.slint";}
use packages::{installed, module};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    mpsc::{channel, Receiver, Sender},
    Arc,
};
type Status = Result<(), String>;
enum Event {
    ChargeChanged,
    Radial(u32, String),
    CardReading(String, u32, i32),
    Driver(u64, Status),
    Routing(u64, hub::routes::Report),
    Update(Result<Option<maintenance::Update>, String>),
    OpenTimeout(String, u32),
    Stream(u64, Option<String>),
    Read(String, Arc<AtomicBool>, poll::ReadKind, Result<Output, String>),
    Install(String),
    Installed(String, bool, bool),
    Progress(usize, usize, String),
}
struct Removal {
    id: String,
    whole: bool,
    task: std::thread::JoinHandle<Status>,
}
struct State {
    theme: packages::LiveTheme,
    theme_transition: theme_transition::Transition,
    quick: quick::Snapshot,
    panel: dashboard::Panel,
    removal: Option<Removal>,
    router: routing::Manager,
    audio_defaults_pending: bool,
    update: Option<maintenance::Update>,
    checking: Option<maintenance::Request>,
    last_check: i32,
    tray_ok: bool,
    fly: BrightPanel,
    panel_layout: displays::Placement,
    shades: shade::Shades,
    display_mode: Option<displays::ModeChange>,
    charge: Option<charge::Widget>,
    db: Store,
    workers: HashMap<String, Child>,
    stopping: HashMap<String, std::thread::JoinHandle<()>>,
    installing: HashSet<String>,
    failures: module_faults::Failures,
    display_refresh: display_refresh::DisplayRefresh,
    module_errors: HashMap<String, String>,
    tx: Sender<Event>,
    rx: Receiver<Event>,
    busy: HashMap<String, VecDeque<Request>>,
    polling: HashMap<String, Arc<AtomicBool>>,
    probes: poll::Pool,
    low: HashSet<String>,
    manual: HashSet<String>,
    cache: HashMap<String, Vec<Item>>,
    eq: String,
    eq_saved: Vec<(String, Profile)>,
    tick: u64,
    serial: u64,
    last_profile: Option<(String, String, std::time::Instant)>,
}
fn starts_in_background(id: &str) -> bool {
    !matches!(id, "tasks" | "trace" | "desktop" | "cat" | "pets" | "wall")
}

fn native(id: &str) -> bool {
    matches!(id, "audio" | "battery" | "brightness")
}
// A manual retry must never inherit an enabled bit from a failed upgrade.
// Only this startup's successful automatic installs can resume missing tools.
fn pending_upgrades(
    db: &Store,
    upgrading: bool,
    present: impl Fn(&str) -> bool,
) -> rusqlite::Result<HashSet<&'static str>> {
    let mut resume = HashSet::new();
    for m in CATALOG {
        if !present(m.0) && db.enabled(m.0)? {
            db.set(m.0, false)?;
            if upgrading {
                resume.insert(m.0);
            }
        }
    }
    Ok(resume)
}
fn err(e: impl ToString) -> String {
    e.to_string()
}
fn sync_devices(current: slint::ModelRc<Device>, next: &[Device]) -> bool {
    if current.row_count()!=next.len() || !current.iter().zip(next).all(|(a,b)| a.key==b.key) {
        return false;
    }
    for (index, item) in next.iter().enumerate() {
        if current.row_data(index).as_ref()!=Some(item) {
            current.set_row_data(index,item.clone());
        }
    }
    true
}

fn rows(ui: &Hub, items: &[Item], db: &Store, manual: &HashSet<String>) {
    let battery = ui.get_page() == "battery";
    if battery {
        ui.set_widget_enabled(charge::enabled(db));
        ui.set_widget_pinned(charge::pinned(db));
        let editing = ui.get_battery_edit();
        if !editing.is_empty() && !items.iter().any(|d| d.0 == editing.as_str()) {
            ui.set_battery_edit("".into());
        }
    }
    ui.set_has_sessions(items.iter().any(|d| d.0.starts_with("app:")));
    let plan = if ui.get_page() == "audio" || items.iter().any(|d| d.0.starts_with("app:")) {
        routing::load(&db.0).unwrap_or_default()
    } else {
        Default::default()
    };
    let mut data: Vec<_> = items
        .iter()
        .map(|Item(key, title, level, muted)| {
            let endpoint=title.lines().nth(2).unwrap_or("");
            let session=key.starts_with("app:");
            let pids: Vec<_> = if session { hub::routes::session_pids(key, title).collect() } else { Vec::new() };
            let icon = if ui.get_page() == "audio" { pids.iter().find_map(|&pid| app_icon::for_process(pid)) } else { None };
            let app=hub::routes::application(title);
            let mic=endpoint.starts_with("in:");
            let group=app.as_ref().and_then(|name|plan.assignments.get(name).copied());
            let channel=if mic { 2 } else if let Some(group)=group { i32::from(group)-1 }
                else if items.iter().any(|d| d.0==endpoint && hub::routes::virtual_id(&d.1)==Some(1)) { 1 }
                else { 0 };
            Device {
            key: key.as_str().into(),
            title: if battery {
                charge::title(&db.0, key, title).into()
            } else {
                title.as_str().into()
            },
            symbol: if battery { charge::icon(&db.0, key) } else { 0 },
            virtual_endpoint: !session && hub::routes::virtual_id(title).is_some(),
            included: battery && charge::included(&db.0, key),
            name: if key.starts_with("app:") {
                title.lines().next().unwrap_or(title)
            } else {
                hub::routes::endpoint_name(title)
            }
            .into(),
            detail: if session {
                let name = title.lines().next().unwrap_or(title);
                match pids.as_slice() {
                    [] => "".into(),
                    [pid] if name != format!("PID {pid}") => format!("PID {pid}").into(),
                    [_] => "".into(),
                    [first, rest @ ..] => format!("PID {first} +{}", rest.len()).into(),
                }
            } else {
                title.lines().nth(1).unwrap_or("").into()
            },
            endpoint: endpoint.into(),
            has_icon: icon.is_some(),
            icon: icon.unwrap_or_default(),
            channel,
            mapped: session && app.is_some(),
            assigned: app.as_ref().is_some_and(|name| {
                if mic {plan.microphone_apps.contains(name)} else {group.is_some()}
            }),
            primary: if hub::routes::virtual_id(title)==Some(1) {
                title.starts_with("Выход • связь") || title.starts_with("Выход • основной и связь")
            } else {
                title.starts_with("Выход • основной") || title.starts_with("Вход • основной")
            },
            level: *level,
            muted: *muted,
            manual: manual.contains(key),
            session,
            output: key.starts_with("out:") || session && !mic,
            preferred: title.starts_with("Выход • основной")
                || title.starts_with("Вход • основной"),
        }})
        .collect();
    let mut sessions: Vec<_> = data.iter().filter(|d| d.session).cloned().collect();
    if ui.get_page() == "audio" {
        for name in &plan.microphone_apps {
            if !sessions.iter().any(|row| row.channel == 2 &&
                hub::routes::application(&row.name).as_deref() == Some(name)) {
                sessions.push(Device {
                    key: format!("mic-preference:{name}").into(),
                    name: name.as_str().into(),
                    channel: 2,
                    level: -1,
                    mapped: true,
                    assigned: true,
                    session: true,
                    ..Device::default()
                });
            }
        }
    }

    sessions.sort_by(|a,b| a.name.cmp(&b.name).then(a.key.cmp(&b.key)));
    if !sync_devices(ui.get_sessions(), &sessions) {
        ui.set_sessions(Rc::new(VecModel::from(sessions)).into());
    }
    data.retain(|d| !d.session);
    if ui.get_page() == "audio" {
        data.sort_by_key(|d| (!d.output, !d.primary));
    }
    ui.set_output_count(data.iter().filter(|d| d.output).count() as i32);
    if ui.get_page() == "brightness" {
        let options: Vec<_> = data.iter().map(|d| d.title.clone()).collect();
        if !ui.get_monitor_options().iter().eq(options.iter().cloned()) {
            ui.set_monitor_options(Rc::new(VecModel::from(options)).into());
        }
    }
    if !sync_devices(ui.get_devices(), &data) {
        ui.set_devices(Rc::new(VecModel::from(data)).into());
    }
}

fn preview_volume(ui: &Hub,key: &str,value: i32) {
    for model in [ui.get_devices(),ui.get_sessions()] {
        if let Some((index,mut row))=model.iter().enumerate().find(|(_,row)|row.key==key) {
            row.level=value;
            model.set_row_data(index,row);
            return;
        }
    }
}
fn enqueue(q: &mut VecDeque<Request>, r: Request) {
    if matches!(r.action.as_str(), "set" | "prefer" | "contrast-set" | "scan") {
        q.retain(|v| v.action != r.action || v.key != r.key);
    }
    q.push_back(r)
}
#[test]
fn repeated_manual_scans_run_once_after_pending_display_writes() {
    let mut pending = VecDeque::new();
    for (action, key, value) in [("scan", "", 0), ("contrast-set", "ddc:test", 30),
        ("contrast-set", "ddc:test", 70), ("scan", "", 0)]
    {
        enqueue(&mut pending, Request { action: action.into(), key: key.into(), value });
    }
    assert_eq!(pending.len(), 2);
    assert_eq!(pending[0].action, "contrast-set");
    assert_eq!(pending[0].value, 70);
    assert_eq!(pending[1].action, "scan");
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
    fn check_updates(&mut self, ui: &Hub, background: bool) -> Status {
        if self.update.is_some() || self.checking.is_some() {
            return Ok(());
        }
        self.checking = Some(maintenance::Request::start(self.tx.clone(), background)?);
        self.last_check = maintenance::minutes();
        ui.set_checking(true);
        Ok(())
    }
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
    // Keep ownership until the module has saved its settings, released
    // devices and unregistered hotkeys. Never wait for it in the UI thread.
    fn reap_stops(&mut self, ui: &Hub) {
        let finished: Vec<_> = self
            .stopping
            .iter()
            .filter(|(_, job)| job.is_finished())
            .map(|(key, _)| key.clone())
            .collect();
        if finished.is_empty() {
            return;
        }
        for key in finished {
            if self
                .stopping
                .remove(&key)
                .is_some_and(|job| job.join().is_err())
            {
                ui.set_status(format!("Ошибка при выключении · {key}").into());
            }
        }
        self.catalog(ui);
        if ui.get_page() == "settings" && ui.get_tab() == 3 {
            storage::refresh(self, ui);
        }
    }
    fn launch(&mut self, ui: &Hub, id: &str) -> Status {
        if !starts_in_background(id) && self.workers.contains_key(id) { return Ok(()); }
        if native(id) {
            if id == "battery" {
                let tx = self.tx.clone();
                self.charge = Some(charge::Widget::new(&self.db, move || {
                    let _ = tx.send(Event::ChargeChanged);
                })?);
            }
            if id == "audio" && self.pref("auto", 0) == 1 {
                self.guard(ui, true)?
            }
            if id == "audio" {
                self.audio_defaults_pending = self.pref("audio.default_after_install", 0) == 1;
                shortcuts::register(&self.db, ui);
                match routing::load(&self.db.0) {
                    Ok(plan) => {
                        self.router.plan = plan;
                        if let Err(e) = self.sync_routing(ui) {
                            ui.set_status(e.into());
                        }
                    }
                    Err(e) => ui.set_status(e.into()),
                }
            }
            if id != "brightness" { self.request(ui, id, Request::default()); }
        } else {
            let mut c = packages::start(
                id,
                &self.theme,
                0,
                self.active("audio"),
                &shortcuts::env(&self.db, id),
                ui.get_smooth_full(),
            )?;
            if let Err(e) = self.panel.attach(id, &mut c) {
                drop(c.stdin.take());
                self.stopping
                    .insert(id.into(), std::thread::spawn(move || packages::stop(c)));
                return Err(e);
            }
            if matches!(id, "radial" | "history" | "voice" | "clicker" | "weather") {
                use std::io::{BufRead, BufReader, Read};
                let output = c.stdout.take().expect("piped module updates");
                let pid = c.id();
                let id = id.to_owned();
                let tx = self.tx.clone();
                std::thread::spawn(move || {
                    let mut reader = BufReader::new(output);
                    loop {
                        let mut line = String::new();
                        match reader.by_ref().take(48).read_line(&mut line) {
                            Ok(size) if size > 0 && line.ends_with('\n') => {
                                let event = if id == "radial" {
                                    Event::Radial(pid, line.trim().into())
                                } else {
                                    let Some(value) = line.trim().strip_prefix("card ").and_then(|v| v.parse::<i32>().ok()) else { continue; };
                                    Event::CardReading(id.clone(), pid, value)
                                };
                                if tx.send(event).is_err() { break; }
                            }
                            _ => break,
                        }
                    }
                });
            }
            self.workers.insert(id.into(), c);
        }
        Ok(())
    }
    fn card_reading(ui: &Hub, id: &str, value: i32) {
        match id {
            "history" => ui.set_history_reading(value.clamp(-1, 100)),
            "voice" => ui.set_voice_reading(value.clamp(-1, 100)),
            "clicker" if value == -2 || value == -3 => ui.set_clicker_point(value == -2),
            "clicker" => ui.set_clicker_reading(value.max(-1)),
            "weather" => ui.set_weather_reading(value.clamp(-1, 180)),
            _ => {}
        }
    }
    fn guard(&mut self, ui: &Hub, on: bool) -> Status {
        if let Some(c) = self.workers.remove("audio") {
            packages::stop(c)
        }
        ui.set_guarded(false);
        self.manual.clear();
        if on {
            let c = packages::start("audio", &self.theme, ui.get_ceiling(), false, "", false)?;
            self.workers.insert("audio".into(), c);
            ui.set_guarded(true);
        }
        self.save("auto", on as i32)?;
        self.refresh_routes()
    }
    fn refresh_displays_on_open(&mut self, ui: &Hub) {
        if self.display_refresh.scan_on_open(std::time::Instant::now()) {
            self.request(ui, "brightness", Request::default());
        }
    }

    fn request(&mut self, ui: &Hub, id: &str, mut r: Request) {
        if !self.active(id) || self.failures.blocked(id, std::time::Instant::now()) {
            return;
        }
        if id == "brightness" && r.action.is_empty() {
            r.action = "scan".into();
        }
        if let Some(pending) = self.busy.get_mut(id) {
            if !r.action.is_empty() {
                enqueue(pending, r);
            }
            return;
        }
        if id == "audio" && matches!(r.action.as_str(), "prefer" | "prefer-calls" | "prefer-virtual") {
            let items = self.cache.get("audio").map_or(&[][..], Vec::as_slice);
            let keys = hub::routes::virtual_keys_by_bus(items);
            let ready = |bus: usize| {
                self.router.plan.virtual_devices && self.router.status.ready[bus]
                    && self.router.plan.target(bus, items).as_deref() == Some(self.router.status.active[bus].as_str())
            };
            if r.action == "prefer-virtual" && !(0..3).all(|bus| keys[bus].is_some() && ready(bus)) {
                self.audio_defaults_pending = self.router.plan.virtual_devices;
                return;
            }
            if keys.iter().position(|key| *key == Some(r.key.as_str())).is_some_and(|bus| !ready(bus)) {
                ui.set_status("Физический маршрут аудиоканала изменился. Дождитесь его готовности.".into());
                return;
            }
        }
        let display_scan = id == "brightness" && r.action == "scan";
        if !self.cache.contains_key(id) && ui.get_page() == id {
            ui.set_status("Поиск устройств…  До 8 секунд".into())
        }
        let cancel = Arc::new(AtomicBool::new(false));
        self.polling.insert(id.into(), cancel.clone());
        self.busy.insert(id.into(), VecDeque::new());
        if let Err(e) = self.probes.submit(id, r, cancel, self.tx.clone()) {
            self.polling.remove(id);
            self.busy.remove(id);
            ui.set_status(format!("Не удалось опросить устройства · {e}").into());
        } else if display_scan {
            self.display_refresh.started(std::time::Instant::now());
        }
    }
    fn cleanup(&mut self, ui: &Hub, key: &str, component: bool) -> Status {
        let id = if component {
            storage::owner(key).ok_or("Неизвестный компонент")?
        } else {
            key
        };
        let whole = !component || storage::bundled_program(id);
        let shared = matches!(id, "tasks" | "history") && (!component || key == "argus");
        let other = if id == "tasks" { "history" } else { "tasks" };
        if id != "retired" && !available(id) {
            return Err("Неизвестный модуль".into());
        }
        let busy = |module: &str| {
            self.active(module)
                || self.stopping.contains_key(module)
                || self.busy.contains_key(module)
                || self.workers.contains_key(module)
        };
        if self.removal.is_some()
            || ui.get_downloading()
            || busy(id)
            || (shared && component && busy("history"))
        {
            return Err("Выключите модуль и дождитесь завершения операции.".into());
        }
        if whole
            && matches!(id, "tasks" | "history")
            && packages::root().join("tasks-blocks.json").exists()
        {
            return Err(
                "Откройте «Процессы и история» и снимите ограничения перед удалением.".into(),
            );
        }
        let keep_argus = id == "tasks" && shared && !component && (installed(other) || busy(other));
        let id = id.to_owned();
        let selection = component.then(|| key.to_owned());
        // Keep a disabled row until the cleanup transaction commits. A
        // missing ZIP or launcher must not make a failed uninstall invisible.
        if whole {
            self.db.set(&id, false).map_err(err)?;
        }
        let target = id.clone();
        let task = std::thread::Builder::new()
            .name("remove-module".into())
            .spawn(move || {
                if target == "history" && selection.is_none() {
                    storage::remove("tasks", None, true)?;
                }
                storage::remove(&target, selection.as_deref(), keep_argus)
            })
            .map_err(err)?;
        self.removal = Some(Removal {
            id: id.clone(),
            whole,
            task,
        });
        ui.set_removal("".into());
        ui.set_downloading(true);
        ui.set_cleaning(true);
        self.installing.insert(id.clone());
        if shared && !keep_argus {
            self.installing.insert(other.into());
        }
        ui.set_status("Проверка и удаление компонентов…".into());
        self.catalog(ui);
        Ok(())
    }
    fn install(&mut self, ui: &Hub, key: &str, resume: HashSet<&'static str>) {
        if ui.get_downloading() {
            return;
        }
        if self.stopping.contains_key(key) || (key == "all" && !self.stopping.is_empty()) {
            ui.set_status("Дождитесь выключения модулей.".into());
            return;
        }
        let previous = if key == "existing" {
            match maintenance::previous_install(&packages::root(), env!("CARGO_PKG_VERSION")) {
                Ok(Some((path, _))) => Some(path),
                Ok(None) => return,
                Err(e) => {
                    ui.set_status(err(e).into());
                    return;
                }
            }
        } else {
            None
        };
        let upgrading = previous.is_some();
        let ids: Vec<_> = CATALOG
            .iter()
            .filter(|m| {
                m.0 != "tasks"
                    && (key == "all" && !installed(m.0)
                        || key == m.0
                        || previous.as_ref().is_some_and(|p| {
                            (p.join(format!("{}.exe", m.0)).is_file()
                                || (m.0 == "history" && p.join("tasks.exe").is_file()))
                                && (!storage::bundled_program(m.0) || storage::ready(m.0))
                        }))
                    && packages::expected(m.0).is_some()
                    && !self.active(m.0)
                    && !packages::built_in(m.0)
            })
            .map(|m| (m.0, m.1))
            .collect();
        if ids.is_empty() {
            if !upgrading {
                ui.set_status("Все модули установлены.".into());
            }
            return;
        }
        self.installing = ids.iter().map(|(id, _)| id.to_string()).collect();
        ui.set_downloading(true);
        self.catalog(ui);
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
                let success = match packages::install_from_catalog(id) {
                    Ok(()) => true,
                    Err(e) => {
                        failed.push(format!("{id} · {e}"));
                        false
                    }
                };
                if tx
                    .send(Event::Installed(
                        id.into(),
                        success && resume.contains(id),
                        success,
                    ))
                    .is_err()
                {
                    return;
                }
            }
            let msg = if failed.is_empty() && upgrading {
                "Выбранные модули обновлены.".to_owned()
            } else if failed.is_empty() {
                "Установка завершена.".to_owned()
            } else {
                format!("Ошибок: {}. {}", failed.len(), failed[0])
            };
            let _ = tx.send(Event::Install(msg));
        });
    }
    fn disable_module(&mut self, ui: &Hub, key: &str) -> Status {
        Self::card_reading(ui, key, -1);
        if key == "clicker" {
            ui.set_clicker_point(false);
        }
        self.db.set(key, false).map_err(err)?;
        self.panel.detach(ui, key);
        if let Some(c) = self.workers.remove(key) {
            self.stopping.insert(
                key.to_owned(),
                std::thread::spawn(move || packages::stop(c)),
            );
        }
        if key == "audio" {
            self.manual.clear();
            self.stop_stream(ui);
            if let Some(voice) = self.workers.remove("voice") {
                self.panel.detach(ui, "voice");
                packages::stop(voice);
                self.launch(ui, "voice")?;
            }
            self.stop_routing(ui);
            shortcuts::unregister(ui);
            ui.set_priorities(Default::default());
            ui.set_assigned(Default::default());
            ui.set_guarded(false)
        }
        if key == "battery" {
            if let Some(c) = self.charge.take() {
                c.hide();
            }
        }
        if key == "brightness" {
            self.display_refresh = Default::default();
            self.shades.clear();
            let _ = self.fly.hide();
        }
        self.cache.remove(key);
        if let Some(token) = self.polling.remove(key) {
            token.store(true, Ordering::Release);
        }
        self.busy.remove(key);
        if let Some(probe) = self.probes.detach(key) {
            // The hardware supervisor still owns the worker EXE
            // until the in-flight system call and stop have ended.
            let stop = match self.stopping.remove(key) {
                None => probe,
                Some(adapter) => std::thread::spawn(move || {
                    let both = adapter.join().and(probe.join());
                    if let Err(e) = both {
                        std::panic::resume_unwind(e);
                    }
                }),
            };
            self.stopping.insert(key.to_owned(), stop);
        }
        if key == "battery" {
            self.low.clear();
        }
        if key == "brightness" {
            self.fly.set_screens(Default::default());
        }
        if native(key) && ui.get_page() == key {
            rows(ui, &[], &self.db, &self.manual);
        }
        if key == "audio" {
            self.eq.clear();
            self.eq_saved.clear();
            ui.set_peaks(Default::default());
        }
        self.catalog(ui);
        if ui.get_page() == "settings" && ui.get_tab() == 3 {
            storage::refresh(self, ui);
        }
        Ok(())
    }

    fn module_error(&mut self, ui: &Hub, id: &str, message: String) {
        self.module_errors.insert(id.into(), message.clone());
        if let Err(e) = self.db.0.execute(
            "INSERT OR REPLACE INTO module_errors VALUES (?,?)",
            rusqlite::params![id, message],
        ) {
            eprintln!("{id}: {e}");
        }
        if let Err(e) = self.disable_module(ui, id) {
            ui.set_status(format!("{message} · {e}").into());
        } else {
            ui.set_status(message.into());
        }
        self.catalog(ui);
    }

    fn enable_module(&mut self, ui: &Hub, id: &str) -> Status {
        if self.active(id) {
            return Ok(());
        }
        if self.stopping.contains_key(id) || self.installing.contains(id) {
            return Err("Дождитесь завершения операции.".into());
        }
        if !installed(id) {
            return Err("Сначала скачайте модуль из каталога.".into());
        }
        if platform::old_version() {
            return Err("Сначала выйдите из старой версии Orbit через её значок в трее.".into());
        }
        self.db.0.execute("DELETE FROM module_errors WHERE id=?", [id]).map_err(err)?;
        self.module_errors.remove(id);
        self.failures.reset(id);
        self.db.set(id, true).map_err(err)?;
        if let Err(e) = self.launch(ui, id) {
            self.module_error(ui, id, e.clone());
            return Err(e);
        }
        self.catalog(ui);
        if id == "audio" && packages::built_in(id) && self.pref("audio.first-install", 0) == 0 {
            self.save("audio.first-install", 1)?;
            self.action(ui, "driver-install", "", 0)?;
        }
        Ok(())
    }

    fn show_camera(&mut self, ui: &Hub) -> Status {
        if installed("camera") {
            return self.open_module(ui, "camera");
        }
        chrome::show(ui).map_err(err)?;
        ui.window().set_minimized(false);
        self.go(ui, "camera")
    }

    fn open_module(&mut self, ui: &Hub, id: &str) -> Status {
        if !available(id) {
            return Err("Модуль недоступен".into());
        }
        if native(id) {
            return self.go(ui, id);
        }
        if id=="clicker" {
            self.go(ui, "")?;
            return self.select_card(ui, id);
        }
        self.enable_module(ui, id)?;
        if !starts_in_background(id) && !self.workers.contains_key(id) {
            if let Err(e) = self.launch(ui, id) {
                self.module_error(ui, id, e.clone());
                return Err(e);
            }
        }
        if id == "capture" {
            return self.panel.send(ui, id, "region");
        }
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
        Ok(())
    }
    fn go(&mut self, ui: &Hub, id: &str) -> Status {
        let id = match id { "tasks" | "trace" => "history", "routing" => "audio", id => id };
        if id=="camera" && installed(id) {
            return self.show_camera(ui);
        }
        if matches!(id,"battery"|"brightness") {
            if !matches!(ui.get_page().as_str(),""|"active") { self.go(ui,"")?; }
            if installed(id) { self.enable_module(ui,id)?; }
            return self.select_card(ui,id);
        }
        let m = CATALOG.iter().find(|m| m.0 == id);
        if m.is_some() && !dashboard::workspace(id) {
            return self.open_module(ui, id);
        }
        if m.is_some() && installed(id) {
            self.enable_module(ui, id)?;
        }
        if id != "eq" && self.workers.contains_key("stream") {
            self.stop_stream(ui);
        }
        self.close_card(ui);
        ui.set_category(0);
        ui.set_scroll_y(0.0);
        ui.set_removal("".into());
        if id == "settings" {
            ui.set_autostart(maintenance::autostart());
            if ui.get_tab() == 3 {
                storage::refresh(self, ui);
            }
            self.read_capture_folder(ui);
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
                    _ => "Каталог",
                },
                |m| match m.0 {
                    "brightness" => "Мониторы",
                    _ => m.1,
                },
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
                let screens = displays::inventory(ui);
                displays::topology(ui, &screens);
                rows(ui, &screens, &self.db, &self.manual);
            }
            self.request(ui, id, Request::default())
        }
        self.catalog(ui);
        Ok(())
    }
    fn read_capture_folder(&self, ui: &Hub) {
        let path = std::fs::read_to_string(packages::root().join("capture-folder.txt"))
            .ok()
            .map(|s| s.trim_start_matches('\u{feff}').trim().to_owned())
            .filter(|s| !s.is_empty())
            .unwrap_or_else(|| "Изображения\\sTools".to_owned());
        if ui.get_capture_folder() != path.as_str() {
            ui.set_capture_folder(path.into());
        }
    }
    fn module_keys(&mut self, ui: &Hub, id: &str) -> Status {
        let bindings = shortcuts::for_card(&self.db, id);
        if bindings.is_empty() { return Err("Для этого модуля нет назначаемых клавиш".into()); }
        ui.set_module_bindings(Rc::new(VecModel::from(bindings)).into());
        ui.set_binding_module(id.into());
        ui.set_selected_key(-1);
        Ok(())
    }
    fn action(&mut self, ui: &Hub, action: &str, key: &str, value: i32) -> Status {
        let page = ui.get_page();
        match action {
            "inspect" => self.select_card(ui, key)?,
            "display-environment-changed" if self.active("brightness") => {
                self.display_refresh.invalidate(std::time::Instant::now());
            }
            "monitor-rescan" => self.request(ui, "brightness", Request { action: "scan".into(), ..Default::default() }),
            "module-keys" => self.module_keys(ui, key)?,
            "module-keys-pid" => {
                let id = self.workers.iter().find(|(_, worker)| worker.id() == value as u32)
                    .map(|(id, _)| id.clone()).ok_or("Модуль завершился")?;
                chrome::show(ui).map_err(err)?;
                ui.window().set_minimized(false);
                self.module_keys(ui, &id)?;
            }
            "module-open" => self.open_module(ui, key)?,
            "timer-action" => {
                self.enable_module(ui, "timer")?;
                self.panel.send(ui, "timer", key)?;
            }
            "quick-camera" => self.panel.change(ui, key, value)?,
            "quick-action" => self.panel.send(ui, ui.get_selection().id.as_str(), key)?,
            "clicker-setting" if ui.get_selection().id=="clicker" => clicker_settings::set(ui,key,value)?,
            "home-favorite" if ui.get_selection().id == "home" => {
                self.panel.home_command(key, value)?
            }
            "home-auth" if ui.get_selection().id == "home" => self.panel.home_auth(key, value == 1)?,
            "quick-set" | "quick-mute" | "quick-screen" | "quick-widget" => {
                self.quick_command(ui, action, key, value)?
            }
            "typeface" => {
                self.save("matrix", i32::from(value == 1))?;
                self.appearance(ui);
                ui.set_status("".into());
            }
            "overview" => {
                self.save("overview", i32::from(!ui.get_overview()))?;
                ui.set_overview(!ui.get_overview());
            }
            "settings-tab" => {
                ui.set_tab(value.clamp(0, 4));
                self.go(ui, "settings")?;
            }
            "show-camera" => self.show_camera(ui)?,
            "key-edit" | "key-reset" | "key-save" => self.edit_key(ui, action, value)?,
            "autorun" => {
                let enabled = !ui.get_autostart();
                maintenance::toggle_start(enabled)?;
                ui.set_autostart(maintenance::autostart());
                ui.set_status(if enabled {
                    "При входе в Windows sTools запустится в трее.".into()
                } else {
                    "Автозапуск sTools отключён.".into()
                });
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
            "data-folder" => maintenance::folder(&packages::root())?,
            "storage" => {
                ui.set_removal("".into());
                storage::refresh(self, ui);
            }
            "purge" => self.cleanup(ui, key, true)?,
            "restore" => {
                if ui.get_downloading() || !self.stopping.is_empty() {
                    return Err("Дождитесь завершения работы с модулями.".into());
                }
                if !ui.get_confirm() {
                    ui.set_confirm(true);
                    ui.set_status("Текущие настройки будут заменены. После восстановления откройте sTools снова.".into());
                } else {
                    ui.set_confirm(false);
                    self.flush_profile()?;
                    self.stop_stream(ui);
                    self.router.control = None;
                    self.close_card(ui);
                    self.panel = dashboard::Panel::default();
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
            "background-updates" => {
                let enabled = !ui.get_background_updates();
                self.save(action, i32::from(enabled))?;
                ui.set_background_updates(enabled);
                if enabled {
                    self.check_updates(ui, true)?;
                    ui.set_status("Установка и перезапуск только по вашей команде.".into());
                } else {
                    if let Some(job) = self.checking.as_ref().filter(|job| job.background) {
                        job.cancel();
                    }
                    ui.set_status("Фоновая загрузка выключена.".into());
                }
            }
            "update" => {
                if self.update.is_some() {
                    self.flush_profile()?;
                    if ui.get_downloading() {
                        return Err("Дождитесь установки модулей.".into());
                    }
                    if let Err(e) = self.update.as_ref().unwrap().replace() {
                        // The file may have been cleared or damaged since the check.
                        // Let the next click verify a fresh manifest instead of looping.
                        self.update = None;
                        ui.set_new_version("".into());
                        return Err(e);
                    }
                    slint::quit_event_loop().map_err(err)?
                } else {
                    self.check_updates(ui, false)?;
                }
            }
            "frame" => {
                if value != 1 {
                    self.panel.stop_preview(ui);
                }
                match value {
                    0 => ui.window().set_minimized(true),
                    1 => ui.window().set_maximized(!ui.window().is_maximized()),
                    _ if self.tray_ok => ui.hide().map_err(err)?,
                    _ => slint::quit_event_loop().map_err(err)?,
                }
            }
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
            "filter" | "category" | "sort" => {
                if action == "category" {
                    ui.set_category(value.clamp(0, 5));
                }
                if action == "sort" {
                    ui.set_sort_order(value.clamp(0, 2));
                } else {
                    self.close_card(ui);
                }
                ui.set_scroll_y(0.0);
                ui.set_removal("".into());
                ui.set_status("".into());
                self.catalog(ui)
            }
            "columns" => {
                self.save(
                    if ui.get_mint() {
                        "mint-columns"
                    } else {
                        action
                    },
                    value.clamp(2, 4),
                )?;
                ui.set_columns(value.clamp(2, 4));
            }
            "smooth-mode" => {
                self.save("smooth-full", i32::from(!ui.get_smooth_full()))?;
                ui.set_smooth_full(!ui.get_smooth_full());
                ui.set_status("Режим применяется при следующем включении панели Smooth.".into());
            }
            "widget-scale" => {
                let scale = value.clamp(75, 200);
                self.save("battery.scale", scale)?;
                ui.set_widget_scale(scale);
                if let Some(c) = &self.charge {
                    c.update(
                        &self.db,
                        self.cache.get("battery").map_or(&[], Vec::as_slice),
                    );
                }
            }
            "capture-folder" => {
                let pid = self
                    .workers
                    .get("capture")
                    .ok_or("Включите «Снимки экрана»")?
                    .id();
                packages::signal(pid, "folder")?;
            }
            "theme" => {
                self.save("dark", i32::from(!ui.get_dark()))?;
                self.theme_transition.begin(ui);
                self.appearance(ui);
            }
            "install" => self.install(ui, key, HashSet::new()),
            "toggle" => {
                if self.stopping.contains_key(key) || self.installing.contains(key) {
                    return Err("Дождитесь завершения операции.".into());
                }
                if !installed(key) {
                    return Err("Пакет не установлен".into());
                }
                let on = !self.active(key);
                if on {
                    self.enable_module(ui, key)?;
                } else {
                    self.disable_module(ui, key)?;
                }
                self.catalog(ui);
                ui.set_status(
                    if on {
                        match key{
 "preview"=>"Выделите файл в Проводнике. Пробел открывает и закрывает быстрый просмотр.",
 "capture"=>"Откройте для снимка области. Клавиши снимка окна, монитора и всех экранов доступны в настройках.",
 "desktop"=>"Smooth запущена. Её настройки открываются шестерёнкой на карточке «Панель».",
 "convert"=>"Перетащите файл с зажатым Ctrl на нужный формат.",
 "voice"=>"Диктовка, автосмена раскладки и перевод доступны в одном окне.",
 "cat"=>"Сфинкс · сидячий и мультяшный варианты доступны в гардеробе KuroCat.",
 "wall"=>"Обои · галерея AsciiLive запущена.",
 "pets"=>"Codex Pets · ПКМ по питомцу открывает меню, темы находятся в настройках уведомлений.",
 _=>"Модуль включён"}
                    } else {
                        "Модуль выключен"
                    }
                    .into(),
                );
            }
            "storage-disable" => {
                if self.active(key) {
                    self.disable_module(ui, key)?;
                }
            }
            "remove" if !self.active(key) && available(key) => self.cleanup(ui, key, false)?,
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
                let value = value.clamp(5, 100);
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
                    self.router.dsp_changed = self.router.plan.virtual_devices;
                }
            }
            "panel" => self.panel(ui)?,
            "panel-drag" => self.drag_panel(value)?,
            "panel-scale" => self.adjust_panel(value)?,
            "sync" => {
                ui.set_sync(!ui.get_sync());
                self.fly.set_sync(ui.get_sync());
                self.save("sync", ui.get_sync() as i32)?;
            }
            "display" => self.display_settings(ui, key)?,
            "apply-display" => self.apply_display(ui)?,
            "screen" | "set" if action == "screen" || page == "brightness" => {
                self.display_command(ui, key, value)?
            }
            "widget" => {
                if let Some(c) = &self.charge {
                    let on = c.toggle(&self.db)?;
                    ui.set_widget_enabled(on);
                    ui.set_status(
                        if on && !ui.get_devices().iter().any(|v| v.included) {
                            "Включите показ нужных устройств кнопкой в каждой строке"
                        } else if on {
                            "Виджет включён · перетащите его в удобное место"
                        } else {
                            "Виджет скрыт"
                        }
                        .into(),
                    );
                }
            }
            "battery-name" | "battery-name-save" | "battery-visible" | "battery-icon"
            | "widget-pinned" => {
                let items = self.cache.get("battery").map_or(&[][..], Vec::as_slice);
                if action == "widget-pinned" {
                    self.save(charge::PINNED, i32::from(!charge::pinned(&self.db)))?;
                } else {
                    if !items.iter().any(|d| d.0 == key) {
                        return Err("Устройство отключено".into());
                    }
                    match action {
                        "battery-name" => {
                            ui.set_battery_draft(
                                charge::alias(&self.db.0, key)
                                    .map_err(err)?
                                    .unwrap_or_default()
                                    .into(),
                            );
                            ui.set_battery_edit(key.into());
                            return Ok(());
                        }
                        "battery-name-save" => {
                            if ui.get_battery_edit().as_str() != key {
                                return Ok(());
                            }
                            charge::update_profile(
                                &self.db.0,
                                key,
                                Some(ui.get_battery_draft().as_str()),
                                None,
                                None,
                            )?;
                            ui.set_battery_edit("".into());
                        }
                        "battery-visible" => charge::update_profile(
                            &self.db.0,
                            key,
                            None,
                            Some(!charge::included(&self.db.0, key)),
                            None,
                        )?,
                        _ => charge::update_profile(&self.db.0, key, None, None, Some(value))?,
                    }
                }
                if let Some(widget) = &self.charge {
                    widget.update(&self.db, items);
                }
                self.refresh_quick(ui);
                if ui.get_page() == "battery" {
                    rows(ui, items, &self.db, &self.manual);
                }
            }
            "driver-install" if installed("audio") && !ui.get_installing_driver() => {
                ui.set_installing_driver(true);
                let generation = self.router.generation;
                let tx = self.tx.clone();
                std::thread::spawn(move || {
                    let result = routing::install_virtual();
                    let _ = tx.send(Event::Driver(generation, result));
                });
            }
            "route-defaults" if self.active("audio") => {
                self.audio_defaults_pending = true;
                self.request(ui, "audio", Request::default());
            }
            "route-tab" | "route-app" | "route-cycle" | "route-cycle-all" | "route-move"
            | "route-forget" | "route-drop" | "route-virtual" => {
                self.routing_action(ui, action, key, value)?
            }
            "sound" => platform::settings(),
            "eq" => {
                self.edit(ui, key)?;
                ui.set_eq_details(value == 1);
            }
            "gain" | "freq" | "width" | "preamp" | "compression" | "gate" | "noise" | "bypass"
            | "preset" | "preset-save" | "shape" | "point-add" | "point-move" | "point-del"
            | "quick" => self.adjust(ui, action, key, value)?,
            "stream" => self.stream(ui, key)?,
            "licenses" => {
                let file = packages::root().join(concat!(
                    "ThirdParty-",
                    env!("CARGO_PKG_VERSION"),
                    ".txt"
                ));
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
            "monitor-select" => {
                if let Some((i, _)) = ui
                    .get_devices()
                    .iter()
                    .enumerate()
                    .find(|(_, d)| d.key == key)
                {
                    ui.set_monitor_index(i as i32);
                }
            }
            "display-mode" => self.test_display_mode(ui, key)?,
            "display-contrast" => {
                let key = ui.get_display_id();
                if key.starts_with("ddc:") && ui.get_display_contrast() >= 0 {
                    self.request(ui, "brightness", Request { key: key.to_string(), value: value.clamp(0,100), action: "contrast-set".into() });
                }
            }
            "display-resolution" | "display-refresh" => self.select_display_mode(ui, key, action=="display-resolution")?,
            "display-move" => self.move_display(ui,key,value)?,
            "display-depth" => self.test_display_depth(ui, key)?,
            "display-mode-confirm" => self.end_display_mode(ui, value == 1)?,
            "route-default" => {
                let bus = (value.unsigned_abs() as usize).saturating_sub(1).min(2);
                let items = self.cache.get("audio").ok_or("Список устройств ещё загружается")?;
                let endpoint = if value > 0 {
                    let current_target = self.router.plan.target(bus, items);
                    if !self.router.plan.virtual_devices || !self.router.status.ready[bus]
                        || current_target.as_deref() != Some(self.router.status.active[bus].as_str())
                        || hub::routes::virtual_keys_by_bus(items)[bus] != Some(key) {
                        return Err("Выберите физическое устройство и дождитесь готовности канала.".into());
                    }
                    key.to_owned()
                }
                    else { self.router.plan.target(bus, items).ok_or("Выберите физическое устройство")? };
                self.request(ui, "audio", Request {
                    action: if bus == 1 { "prefer-calls" } else { "prefer" }.into(),
                    key: endpoint,
                    ..Default::default()
                });
            }
            "prefer" if key.starts_with("out:") || key.starts_with("in:") => {
                self.request(
                    ui,
                    "audio",
                    Request {
                        action: "prefer".into(),
                        key: key.into(),
                        value: 0,
                    },
                );
            }
            "set" | "mute" => {
                if page=="audio" && action=="set" {preview_volume(ui,key,value);}
                self.request(
                ui,
                page.as_str(),
                Request {
                    action: if action == "mute" { "mute" } else { "set" }.into(),
                    key: key.into(),
                    value,
                },
                );
            }
            _ => {}
        }
        Ok(())
    }
    fn complete_removal(&mut self, ui: &Hub, exiting: bool) {
        if !self
            .removal
            .as_ref()
            .is_some_and(|job| exiting || job.task.is_finished())
        {
            return;
        }
        let Some(Removal { id, whole, task }) = self.removal.take() else {
            return;
        };
        let result = task
            .join()
            .unwrap_or_else(|_| Err("Удаление прервано. Повторите операцию в каталоге.".into()));
        self.installing.clear();
        ui.set_downloading(false);
        ui.set_cleaning(false);
        let status = match result {
            Err(e) => e,
            Ok(()) if whole => match storage::forget(&self.db.0, &id) {
                Ok(()) => {
                    self.module_errors.remove(&id);
                    self.failures.reset(&id);
                    shortcuts::refresh(ui, &self.db);
                    if id == "capture" {
                        self.read_capture_folder(ui);
                    }
                    if id == "brightness" {
                        self.panel_layout = displays::Placement::default();
                        ui.set_sync(false);
                        ui.set_step(5);
                    }
                    if id == "battery" {
                        ui.set_widget_scale(100);
                        ui.set_widget_enabled(charge::enabled(&self.db));
                    }
                    if id == "audio" {
                        self.eq.clear();
                        self.eq_saved.clear();
                        self.last_profile = None;
                        self.router.plan = Default::default();
                        self.router.status = Default::default();
                        ui.set_ceiling(50);
                        ui.set_guarded(false);
                    }
                    if id == "desktop" {
                        ui.set_smooth_full(false);
                    }
                    "Модуль, его настройки и загрузки удалены.".into()
                }
                Err(e) => err(e),
            },
            Ok(()) => "Компонент удалён. Настройки сохранены.".into(),
        };
        self.catalog(ui);
        storage::refresh(self, ui);
        ui.set_status(status.into());
    }
    fn tick(&mut self, ui: &Hub) {
        self.panel.tick(ui, self.tick);
        if let Some(mode) = &self.display_mode {
            let time = mode.remaining();
            ui.set_display_seconds(time);
            if time <= 0 {
                if let Err(e) = self.end_display_mode(ui, false) {
                    ui.set_status(e.into());
                }
            }
        }
        self.complete_removal(ui, false);
        self.reap_stops(ui);
        if self.tick.is_multiple_of(10) && self.fly.window().is_visible() {
            self.refresh_panel();
        }
        if (self.tick == 120 || self.tick > 0 && self.tick.is_multiple_of(600))
            && ui.get_background_updates()
            && maintenance::due(self.last_check, maintenance::minutes())
            && !ui.get_downloading()
            && !platform::old_version()
        {
            if let Err(e) = self.check_updates(ui, true) {
                ui.set_status(e.into());
            }
        }
        // Coalesce EQ/ceiling drags without reopening the audio devices.
        if std::mem::take(&mut self.router.dsp_changed) {
            if let Err(e) = self.refresh_routes() {
                ui.set_status(e.into());
            }
        }
        if self.tick.is_multiple_of(10)
            && ui.get_page() == "settings"
            && ui.get_tab() == 0
            && ui.window().is_visible()
        {
            self.read_capture_folder(ui);
        }
        if self.workers.contains_key("stream")
            && (!ui.window().is_visible() || ui.window().is_minimized())
        {
            self.stop_stream(ui);
        }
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
                Event::ChargeChanged => {
                    if let (Some(c), Some(items)) = (&self.charge, self.cache.get("battery")) {
                        c.update(&self.db, items);
                        self.refresh_quick(ui);
                        if ui.get_page() == "battery" {
                            rows(ui, items, &self.db, &self.manual);
                        }
                    }
                }
                Event::Driver(generation, result) => {
                    ui.set_installing_driver(false);
                    if generation == self.router.generation && installed("audio") {
                        if let Err(message) = result.and_then(|_| {
                            if !self.active("audio") {
                                let mut plan = routing::load(&self.db.0)?;
                                plan.virtual_devices = true;
                                routing::save(&self.db.0, &plan)
                            } else {
                                self.routing_action(ui, "route-virtual", "", 1)
                            }
                        }) {
                            ui.set_status(message.into());
                        }
                    }
                }
                Event::Routing(generation, report) => {
                    if self.router.generation == generation && self.active("audio") {
                        self.router.status = report;
                        if self.audio_defaults_pending && self.router.status.attached {
                            self.request(ui, "audio", Request::default());
                        }
                        if ui.get_page() == "eq" && ui.get_mic_phase() == 0 {
                            self.eq_status(ui);
                        }
                        if !self.router.status.message.is_empty() && ui.get_page() == "audio" {
                            ui.set_status(self.router.status.message.as_str().into());
                        }
                        self.route_view(ui);
                    }
                }
                Event::Stream(token, line) => {
                    if self.serial != token {
                        continue;
                    }
                    if let Some(text) = line {
                        self.sample_message(ui, &text);
                    } else {
                        self.stop_stream(ui);
                        if !ui.get_status().starts_with("Ошибка") {
                            self.eq_status(ui);
                        }
                    }
                }
                Event::Progress(n, total, name) => {
                    if dashboard::workspace(ui.get_page().as_str())
                        || matches!(ui.get_page().as_str(), "" | "active")
                    {
                        ui.set_status(
                            format!("Установка {n} из {total} · {name} · проверка SHA-256").into(),
                        );
                    }
                }
                Event::CardReading(id, pid, value) => {
                    if self.workers.get(&id).is_some_and(|child| child.id() == pid) {
                        Self::card_reading(ui, &id, value);
                    }
                }
                Event::Radial(pid, command) => {
                    if self.workers.get("radial").is_none_or(|child| child.id() != pid) { continue; }
                    let action = match command.as_str() {
                        "keys" => chrome::show(ui).map_err(err).and_then(|_| {
                            self.edit_key(ui, "key-edit", shortcuts::first("radial").expect("radial shortcut"))
                        }),
                        "audio" | "camera" | "timer" | "capture" | "brightness" | "battery" | "studio" => {
                            if native(&command) {
                                let _ = chrome::show(ui);
                                ui.window().set_minimized(false);
                            }
                            self.open_module(ui, &command)
                        }
                        "capture-window" | "capture-screen" => self.enable_module(ui, "capture").and_then(|_| {
                            self.panel.send(ui, "capture", if command == "capture-window" { "window" } else { "screen" })
                        }),
                        _ => Err("Действие sTools недоступно.".into()),
                    };
                    if let Err(message) = action { ui.set_status(message.into()); }
                }
                Event::Installed(id, restart, success) => {
                    self.installing.remove(&id);
                    if restart && installed(&id) && !self.workers.contains_key(&id) {
                        let start = self
                            .db
                            .set(&id, true)
                            .map_err(err)
                            .and_then(|_| if starts_in_background(&id) { self.launch(ui, &id) } else { Ok(()) });
                        if let Err(e) = start {
                            if let Err(db_err) = self.db.set(&id, false) {
                                eprintln!("Отключение модуля · {db_err}");
                            }
                            ui.set_status(e.into());
                        }
                    }
                    self.catalog(ui);
                    if id == "audio" && success && !restart {
                        if let Err(e) = self.action(ui, "driver-install", "", 0) {
                            ui.set_status(e.into());
                        }
                    }
                }
                Event::Install(msg) => {
                    self.installing.clear();
                    ui.set_downloading(false);
                    self.catalog(ui);
                    if ui.get_page() == "settings" && ui.get_tab() == 3 {
                        storage::refresh(self, ui);
                    }
                    ui.set_status(msg.into());
                }
                Event::OpenTimeout(id, pid) => {
                    if self.workers.get(&id).is_some_and(|c| c.id() == pid) {
                        if id == "camera" {
                            let _ = chrome::show(ui);
                            ui.window().set_minimized(false);
                        }
                        ui.set_status(format!("{id} · окно не ответило за 5 секунд.").into());
                    }
                }
                Event::Update(result) => {
                    ui.set_checking(false);
                    let Some(job) = self.checking.take() else {
                        continue;
                    };
                    if job.cancelled() {
                        if ui.get_background_updates() {
                            if let Err(e) = self.check_updates(ui, true) {
                                ui.set_status(e.into());
                            }
                        }
                        continue;
                    }
                    let report = !job.background || ui.get_page() == "settings";
                    match result {
                        Ok(Some(u)) => {
                            ui.set_new_version(u.tag.clone().into());
                            self.update = Some(u);
                            if report {
                                ui.set_status(
                                    "Обновление готово. После установки sTools перезапустится."
                                        .into(),
                                )
                            }
                        }
                        Ok(None) => {
                            if let Err(e) = self.save("last-update-check", self.last_check) {
                                ui.set_status(e.into());
                            } else if report {
                                ui.set_status("Установлена последняя версия".into());
                            }
                        }
                        Err(e) if report => ui.set_status(e.into()),
                        Err(e) => eprintln!("Фоновая проверка sTools. {e}"),
                    }
                }
                Event::Read(id, cancel, kind, res) => {
                    // Ignore late replies from a disabled/replaced worker. A stale
                    // response must never clear the queue for its successor.
                    if !self
                        .polling
                        .get(&id)
                        .is_some_and(|job| Arc::ptr_eq(&cancel, job))
                    {
                        continue;
                    }
                    self.polling.remove(&id);
                    let mut pending = self.busy.remove(&id).unwrap_or_default();
                    if !self.active(&id) {
                        continue;
                    }
                    let res = match res {
                        Ok(reply) => {
                            self.failures.reset(&id);
                            reply
                        }
                        Err(message) => {
                            if self.failures.record_probe(&id, std::time::Instant::now()) {
                                self.module_error(ui, &id, format!("Модуль отключён после трёх сбоев. {message}"));
                                continue;
                            }
                            pending.clear();
                            Err(message)
                        }
                    };
                    if kind == poll::ReadKind::DisplayContrast {
                        match res {
                            Ok(items) => {
                                if let Some(item) = items.iter().find(|item| item.0 == ui.get_display_id().as_str()) {
                                    ui.set_display_contrast(item.2);
                                }
                            }
                            Err(message) if ui.get_display_edit_open() => ui.set_status(message.into()),
                            Err(_) => {}
                        }
                        for request in pending { self.request(ui, &id, request); }
                        continue;
                    }
                    let scan = kind == poll::ReadKind::DisplayScan;
                    if kind == poll::ReadKind::AudioDefaults && res.is_ok() {
                        if let Err(e) = self.save("audio.default_after_install", 0) {
                            eprintln!("{e}");
                        }
                    }
                    let mut display_error = None;
                    if id == "brightness" && !scan {
                        // A write may only return a subset of the topology.
                        // Preserve other monitors and refresh on an isolated failure.
                        match &res {
                            Err(e) if self.cache.contains_key("brightness") => {
                                self.fly.set_message(e.as_str().into());
                                self.panel_warning(true);
                                self.update_panel_pending(&pending);
                                if ui.get_page() == "brightness"
                                    || ui.get_selection().id == "brightness"
                                {
                                    ui.set_status(e.as_str().into());
                                }
                                if let Some(r) = pending.pop_front() {
                                    self.request(ui, &id, r);
                                    if let Some(q) = self.busy.get_mut(&id) {
                                        q.extend(pending);
                                    }
                                }
                                self.quick_received(ui, &id, false);
                                continue;
                            }
                            _ => {}
                        }
                    }
                    let res = if id == "battery" && res.is_err() {
                        display_error = res.as_ref().err().map(|e| {
                            format!("{e} Показаны последние значения до следующего опроса.")
                        });
                        charge::recover(res, self.cache.get("battery").map(Vec::as_slice))
                    } else if id == "brightness" && !matches!(&res,Ok(v) if !v.is_empty()) {
                        let fallback = displays::inventory(ui);
                        if !fallback.is_empty() {
                            display_error = res
                                .err()
                                .map(|e| format!("{e} Доступно программное затемнение."));
                            Ok(fallback)
                        } else {
                            res
                        }
                    } else {
                        res
                    };
                    let success = res.is_ok();
                    let msg = match res {
                        Ok(mut items) => {
                            if id == "brightness" {
                                if !scan {
                                    if let Some(cached) = self.cache.get("brightness") {
                                        let mut complete = cached.clone();
                                        for row in &mut complete {
                                            if let Some(v) = items.iter().find(|r| r.0 == row.0) {
                                                row.2 = v.2;
                                            }
                                        }
                                        items = complete;
                                    }
                                }
                                self.shades.reconcile(&mut items);
                                if scan || ui.get_display_tiles().row_count() == 0 {
                                    displays::topology(ui, &items);
                                }
                                displays::names(&self.db, &mut items);
                                for item in &mut items {
                                    if item.0.starts_with("shade:")
                                        && !item.1.ends_with(" · Затемнение")
                                    {
                                        item.1.push_str(" · Затемнение");
                                    }
                                }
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
                                match id.as_str(){"battery"=>"Windows и HID · обновление каждые 30 с. Данные Bluetooth могут быть устаревшими.","brightness"=>if items.iter().any(|d|d.0.starts_with("shade:")){"Затемнение меняет изображение программно. Для управления подсветкой включите DDC/CI на мониторе."}else{"Управление подсветкой мониторов. Левый клик по значку в трее открывает ползунки."},_=>""}
                            };
                            if id == "battery" {
                                // Cache the original labels so clearing an alias is instant.
                                let mut labels = items.clone();
                                charge::names(&self.db, &mut labels);
                                if let Some(c) = &self.charge {
                                    c.update(&self.db, &items);
                                }
                                let alerts = low_batteries(&mut self.low, &labels);
                                if !alerts.is_empty()
                                    && platform::low_battery(&alerts.join(", ")).is_err()
                                {
                                    ui.set_status(
                                        format!("Низкий заряд · {}", alerts.join(", ")).into(),
                                    );
                                }
                            }
                            if id == "audio" {
                                if self.audio_defaults_pending
                                    && self.router.status.attached
                                    && hub::routes::virtual_endpoint_keys(&items).is_some()
                                {
                                    pending.push_back(Request {
                                        action: "prefer-virtual".into(),
                                        ..Default::default()
                                    });
                                    self.audio_defaults_pending = false;
                                }
                                self.manual.retain(|key| items.iter().any(|d| &d.0 == key));
                            }
                            if ui.get_page() == id.as_str() {
                                if matches!(id.as_str(),"brightness"|"audio") && !pending.is_empty() {
                                    let mut displayed = items.clone();
                                    for item in &mut displayed {
                                        item.2 = displays::pending_level(item, &pending);
                                    }
                                    rows(ui, &displayed, &self.db, &self.manual);
                                } else {
                                    rows(ui, &items, &self.db, &self.manual);
                                }
                            }
                            self.cache.insert(id.clone(), items);
                            if id == "audio" {
                                self.route_view(ui);
                            }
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
                        self.update_panel_pending(&pending);
                    }
                    if kind == poll::ReadKind::AudioDefaults {
                        ui.set_status(if success {
                            "Gaming, Chat и микрофон назначены в настройках Windows.".into()
                        } else {
                            msg.into()
                        });
                    } else if ui.get_page() == id.as_str()
                        || (!success && ui.get_selection().id == id.as_str())
                    {
                        ui.set_status(msg.into())
                    }
                    for r in pending {
                        self.request(ui, &id, r)
                    }
                    self.quick_received(ui, &id, success);
                }
            }
        }
        if self.tick.is_multiple_of(10) {
            self.probes.reap();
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
                self.panel.detach(ui, &id);
                self.workers.remove(&id);
                if id == "router" {
                    self.router.control = None;
                    self.router.status.attached = false;
                    self.router.status.ready = [false; 3];
                    self.route_view(ui);
                    if !status.success() {
                        ui.set_status(
                            "Остановлена маршрутизация звука. Повторно выберите канал.".into(),
                        );
                    }
                    continue;
                }
                let message = packages::exit_reason(&id, status);
                if id == "audio" && status.success() {
                    ui.set_guarded(false);
                    let _ = self.save("auto", 0);
                    self.router.dsp_changed = true;
                } else if status.success() {
                    if let Err(e) = self.disable_module(ui, &id) {
                        ui.set_status(e.into());
                    }
                } else {
                    if id == "audio" {
                        let _ = self.save("auto", 0);
                    }
                    self.module_error(ui, &id, message);
                    continue;
                }
                ui.set_status(message.into());
            }
            let display_controls_visible = self.fly.window().is_visible()
                || ui.window().is_visible() && !ui.window().is_minimized()
                    && (ui.get_selection().id == "brightness" || ui.get_page() == "brightness");
            if display_controls_visible && self.display_refresh.event_due(std::time::Instant::now()) {
                self.request(ui, "brightness", Request::default());
            }
            for (id, period) in [("audio", 20), ("battery", 300)] {
                if self.tick.is_multiple_of(period)
                    && (id != "audio"
                        || (matches!(ui.get_page().as_str(), "audio" | "routing")
                            || matches!(ui.get_page().as_str(), "" | "active")
                                && (ui.get_overview() || ui.get_selection().id == "audio"))
                            && ui.window().is_visible()
                            && !ui.window().is_minimized()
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
    if std::env::args().nth(1).as_deref() == Some("--decode-pets-runtime") {
        return pets_runtime::decode().map_err(Into::into);
    }
    if std::env::args().nth(1).as_deref() == Some("--decode-webp") {
        return webp::decode();
    }
    if std::env::args().nth(1).as_deref() == Some("--lighting") {
        return lighting::run();
    }
    if std::env::args_os()
        .nth(1)
        .is_some_and(|arg| arg == "--apply-update")
    {
        return maintenance::apply_update().map_err(Into::into);
    }
    if std::env::args_os()
        .nth(1)
        .is_some_and(|arg| arg == "--after-update")
    {
        let pid = std::env::args()
            .nth(2)
            .ok_or("Пропущен номер процесса")?
            .parse()?;
        maintenance::wait_for_previous(pid)?;
        if let Err(e) = maintenance::cleanup_update() {
            eprintln!("Очистка обновления · {e}");
        }
    }
    let camera = std::env::args_os().any(|arg| arg == "--camera");
    if platform::existing(camera) {
        return Ok(());
    }
    let software = std::env::args_os().any(|arg| arg == "--software");
    match run_ui(software, camera) {
        Err(err) if !software && err.is::<slint::PlatformError>() => {
            // A platform can only be selected once per process.
            let mut fallback = std::process::Command::new(std::env::current_exe()?);
            if camera {
                fallback.arg("--camera");
            }
            if std::env::args_os().any(|arg| arg == "--tray") {
                fallback.arg("--tray");
            }
            fallback.arg("--software").spawn()?;
            Ok(())
        }
        result => result,
    }
}
fn run_ui(software: bool, camera: bool) -> Result<(), Box<dyn std::error::Error>> {
    packages::prepare_root()?;
    let db = Store::init(rusqlite::Connection::open(
        packages::root().join("sTools.db"),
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
    db.0.execute_batch("CREATE TABLE IF NOT EXISTS module_errors(id TEXT PRIMARY KEY, message TEXT NOT NULL)")?;
    backup::recover()?;
    let module_errors = {
        let mut statement = db.0.prepare("SELECT id,message FROM module_errors")?;
        let records = statement.query_map([], |row| Ok((row.get(0)?, row.get(1)?)))?;
        records.collect::<rusqlite::Result<HashMap<String, String>>>()?
    };
    let mut backend = slint::BackendSelector::new().backend_name("winit".into());
    if software {
        backend = backend.renderer_name("software".into());
    }
    backend
        .with_winit_custom_application_handler(platform::IdleGuard::default())
        .with_winit_window_attributes_hook(|attrs| {
            attrs.with_transparent(false).with_decorations(false)
        })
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
    let (tx, rx) = channel();
    let fly = BrightPanel::new()?;
    displays::connect(&ui, &fly);
    let mut s = State {
        theme: packages::LiveTheme::new(),
        theme_transition: Default::default(),
        quick: Default::default(),
        panel: Default::default(),
        removal: None,
        router: routing::Manager::default(),
        audio_defaults_pending: false,
        update: None,
        checking: None,
        last_check: 0,
        tray_ok: false,
        fly,
        panel_layout: displays::Placement::default(),
        shades: shade::Shades::default(),
        display_mode: None,
        charge: None,
        db,
        workers: HashMap::new(),
        stopping: HashMap::new(),
        installing: HashSet::new(),
        failures: module_faults::Failures::default(),
        display_refresh: display_refresh::DisplayRefresh::default(),
        module_errors,
        tx,
        rx,
        busy: HashMap::new(),
        polling: HashMap::new(),
        probes: poll::Pool::default(),
        low: HashSet::new(),
        manual: HashSet::new(),
        cache: HashMap::new(),
        eq: String::new(),
        eq_saved: Vec::new(),
        tick: 0,
        serial: 0,
        last_profile: None,
    };
    ui.set_version(env!("CARGO_PKG_VERSION").into());
    ui.set_background_updates(s.pref("background-updates", 0) != 0);
    s.last_check = s.pref("last-update-check", 0);
    s.appearance(&ui);
    let previous_mode = std::fs::read_to_string(packages::root().join("Smooth/mode.txt"))
        .is_ok_and(|s| s.trim() == "full");
    ui.set_smooth_full(s.pref("smooth-full", i32::from(previous_mode)) != 0);
    ui.set_widget_scale(s.pref("battery.scale", 100).clamp(75, 200));
    ui.set_sync(s.pref("sync", 0) != 0);
    ui.set_step(s.pref("step", 5));
    ui.set_ceiling(s.pref("limit", 50).clamp(5, 100));
    // Manual installation starts with no packages. An in-app upgrade may
    // fetch updated adapters for the modules the user installed previously.
    let upgrading = std::env::args_os()
        .nth(1)
        .is_some_and(|arg| arg == "--after-update")
        && !platform::old_version();
    let mut resume = pending_upgrades(&s.db, upgrading, installed)?;
    if upgrading && s.db.enabled("tasks").unwrap_or(false) {
        resume.insert("history");
    }
    if s.db.enabled("tasks").unwrap_or(false) {
        s.db.set("tasks", false)?;
    }
    s.go(&ui, "")?;
    if let Err(e) = storage::retire(&packages::root()) {
        ui.set_status(e.into());
    }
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
            if starts_in_background(m.0) && s.active(m.0) && !platform::old_version() {
                if let Err(e) = s.launch(&ui, m.0) {
                    s.module_error(&ui, m.0, e);
                }
            }
        }
    }
    if upgrading {
        state.borrow_mut().install(&ui, "existing", resume);
    }
    navigation::connect(&ui, state.clone());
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
        if camera {
            if let Err(e) = state.borrow_mut().show_camera(&ui) {
                ui.set_status(e.into());
            }
            slint::run_event_loop_until_quit()
        } else if std::env::args_os().any(|a| a == "--tray") {
            slint::run_event_loop_until_quit()
        } else {
            chrome::show(&ui).and_then(|_| slint::run_event_loop_until_quit())
        }
    } else {
        if camera {
            let _ = state.borrow_mut().show_camera(&ui);
        }
        chrome::show(&ui).and_then(|_| slint::run_event_loop())
    };
    // Tray exit can race a cleanup. Finish it (including SQL) before the
    // process drops its database connection and background workers.
    state.borrow_mut().complete_removal(&ui, true);
    state.borrow_mut().checking.take();
    for token in state.borrow_mut().polling.drain().map(|(_, cancel)| cancel) {
        token.store(true, Ordering::Release);
    }
    state.borrow_mut().probes.shutdown();
    state.borrow_mut().close_card(&ui);
    state.borrow_mut().panel = Default::default();
    let saved = state.borrow_mut().flush_profile();
    state.borrow_mut().router.control = None;
    std::thread::scope(|scope| {
        for (_, c) in state.borrow_mut().workers.drain() {
            scope.spawn(move || packages::stop(c));
        }
        for (key, job) in state.borrow_mut().stopping.drain() {
            if job.join().is_err() {
                eprintln!("Ошибка при выключении {key}");
            }
        }
    });
    saved?;
    result?;
    Ok(())
}

#[test]
fn only_successful_upgrades_may_resume_missing_workers() {
    let db = Store::init(rusqlite::Connection::open_in_memory().unwrap()).unwrap();
    for upgrading in [false, true] {
        db.set("audio", true).unwrap();
        db.set("voice", true).unwrap();
        let resume = pending_upgrades(&db, upgrading, |id| id == "audio").unwrap();
        assert_eq!(resume.contains("voice"), upgrading);
        assert!(!resume.contains("audio"));
        assert!(!resume.contains("studio"));
        assert!(db.enabled("audio").unwrap());
        // A failed download followed by a manual install isn't permission to start.
        assert!(!db.enabled("voice").unwrap());
    }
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
