use super::*;
use hub::routes::{application, endpoint_name, Plan, Report, Settings, CHANNELS};
use rusqlite::{Connection, OptionalExtension};
use std::io::{BufRead, Write};

#[derive(Default)]
pub struct Manager {
    pub plan: Plan,
    pub status: Report,
    pub control: Option<Sender<String>>,
    pub generation: u64,
    pub dsp_changed: bool,
}

pub fn load(db: &Connection) -> Result<Plan, String> {
    db.execute_batch(
        "CREATE TABLE IF NOT EXISTS audio_routing(id INTEGER PRIMARY KEY, data TEXT NOT NULL)",
    )
    .map_err(err)?;
    let raw: Option<String> = db
        .query_row("SELECT data FROM audio_routing WHERE id=1", [], |row| {
            row.get(0)
        })
        .optional()
        .map_err(err)?;
    let Some(raw) = raw else {
        return Ok(Plan::default());
    };
    let plan: Plan = serde_json::from_str(&raw).map_err(err)?;
    if !plan.valid() {
        return Err("Проверьте правила звуковых каналов".into());
    }
    Ok(plan)
}
pub fn save(db: &Connection, plan: &Plan) -> Status {
    if !plan.valid() {
        return Err("Достигнут предел списка или недопустимое имя приложения".into());
    }
    db.execute_batch(
        "CREATE TABLE IF NOT EXISTS audio_routing(id INTEGER PRIMARY KEY, data TEXT NOT NULL)",
    )
    .map_err(err)?;
    db.execute(
        "INSERT OR REPLACE INTO audio_routing VALUES(1,?)",
        [serde_json::to_string(plan).map_err(err)?],
    )
    .map_err(err)?;
    Ok(())
}
fn read_profiles(
    db: &Connection,
    settings: &mut Settings,
    pending: Option<(&str, &str)>,
) -> Status {
    if !settings.plan.virtual_devices {
        return Ok(());
    }
    let mut query = db
        .prepare("SELECT device,data FROM profiles")
        .map_err(err)?;
    let pairs = query
        .query_map([], |r| Ok((r.get::<_, String>(0)?, r.get::<_, String>(1)?)))
        .map_err(err)?;
    for pair in pairs {
        let (k, v) = pair.map_err(err)?;
        if k == "global" || k.starts_with("in:") || k.starts_with("out:") {
            settings
                .profiles
                .insert(k, serde_json::from_str(&v).map_err(err)?);
        }
    }
    if let Some((id, raw)) = pending {
        settings
            .profiles
            .insert(id.to_owned(), serde_json::from_str(raw).map_err(err)?);
    }
    Ok(())
}
#[test]
fn live_eq_precedes_saved_profiles_but_never_selects_a_saved_preset() {
    let db = Connection::open_in_memory().unwrap();
    db.execute_batch("CREATE TABLE profiles(device TEXT PRIMARY KEY,data TEXT)")
        .unwrap();
    for (key, gain) in [
        ("global", 1),
        ("user:global", 2),
        ("in:mic", 3),
        ("out:usb", 4),
    ] {
        let p = Profile {
            preamp: gain,
            ..Default::default()
        };
        db.execute(
            "INSERT INTO profiles VALUES(?,?)",
            [key, &serde_json::to_string(&p).unwrap()],
        )
        .unwrap();
    }
    let pending = serde_json::to_string(&Profile {
        preamp: -8,
        ..Default::default()
    })
    .unwrap();
    let mut settings = Settings::default();
    read_profiles(&db, &mut settings, Some(("global", &pending))).unwrap();
    assert!(settings.profiles.is_empty());
    settings.plan.virtual_devices = true;
    read_profiles(&db, &mut settings, Some(("global", &pending))).unwrap();
    assert_eq!(settings.profiles.len(), 3);
    assert_eq!(settings.profiles["global"].preamp, -8);
    assert_eq!(settings.profiles["in:mic"].preamp, 3);
    assert_eq!(settings.profiles["out:usb"].preamp, 4);
    read_profiles(&db, &mut settings, None).unwrap();
    assert_eq!(settings.profiles["global"].preamp, 1);
}
impl State {
    pub fn route_settings(&self) -> Result<Settings, String> {
        let mut settings = Settings {
            plan: self.router.plan.clone(),
            ceiling: self
                .workers
                .contains_key("audio")
                .then(|| self.pref("limit", 50).clamp(5, 100) as u8),
            ..Default::default()
        };
        let pending = self
            .last_profile
            .as_ref()
            .map(|(key, json, _)| (key.as_str(), json.as_str()));
        read_profiles(&self.db.0, &mut settings, pending)?;
        Ok(settings)
    }
    pub fn stop_routing(&mut self, ui: &Hub) {
        self.router.dsp_changed = false;
        self.router.control = None;
        self.router.generation = self.router.generation.wrapping_add(1);
        self.router.status = Report::default();
        ui.set_bus_ready(false);
        if let Some(worker) = self.workers.remove("router") {
            packages::stop(worker);
        }
    }
    pub fn sync_routing(&mut self, ui: &Hub) -> Status {
        if !self.router.plan.needs_worker() || !self.active("audio") {
            self.stop_routing(ui);
            return Ok(());
        }
        if self.router.control.is_none() {
            let mut worker = packages::command("audio")?
                .arg("router")
                .stdin(std::process::Stdio::piped())
                .stdout(std::process::Stdio::piped())
                .spawn()
                .map_err(err)?;
            let out = worker.stdout.take().ok_or("Недоступен ответ модуля «Звук»")?;
            let mut input = worker.stdin.take().ok_or("Недоступны команды модуля «Звук»")?;
            self.router.generation = self.router.generation.wrapping_add(1);
            let generation = self.router.generation;
            let tx = self.tx.clone();
            std::thread::spawn(move || {
                for line in std::io::BufReader::new(out).lines().map_while(Result::ok) {
                    if let Ok(status) = serde_json::from_str::<Report>(&line) {
                        if tx.send(Event::Routing(generation, status)).is_err() {
                            break;
                        }
                    }
                }
            });
            let (sender, rx) = channel::<String>();
            std::thread::spawn(move || {
                while let Ok(update) = rx.recv() {
                    let latest = rx.try_iter().last().unwrap_or(update);
                    if writeln!(input, "{latest}").is_err() {
                        break;
                    }
                }
            });
            self.router.control = Some(sender);
            self.workers.insert("router".into(), worker);
        }
        self.refresh_routes()
    }
    pub fn refresh_routes(&self) -> Status {
        let Some(control) = &self.router.control else {
            return Ok(());
        };
        let line = serde_json::to_string(&self.route_settings()?).map_err(err)?;
        control
            .send(line)
            .map_err(|_| "Аудиоканалы остановлены".into())
    }
    pub fn route_view(&self, ui: &Hub) {
        let page = ui.get_page();
        if !matches!(page.as_str(), "routing" | "audio" | "eq") {
            return;
        }
        let items = self.cache.get("audio").map_or(&[][..], Vec::as_slice);
        let plan = &self.router.plan;
        ui.set_virtual_audio(plan.virtual_devices);
        ui.set_bus_ready(self.router.status.attached);
        if page == "eq" {
            return;
        }
        let virtual_keys = hub::routes::virtual_keys_by_bus(items);
        let endpoints: Vec<slint::SharedString> = (0..3).map(|bus| {
            virtual_keys[bus].filter(|_| plan.virtual_devices).map(str::to_owned)
                .or_else(||plan.target(bus,items)).unwrap_or_default().into()
        }).collect();
        let ready = self.router.status.ready.iter().enumerate().map(|(bus, value)|
            *value && plan.target(bus, items).as_deref() == Some(self.router.status.active[bus].as_str())
        ).collect::<Vec<_>>();
        if !ui.get_audio_ready().iter().eq(ready.iter().copied()) {
            ui.set_audio_ready(Rc::new(VecModel::from(ready)).into());
        }
        if !ui.get_audio_endpoints().iter().eq(endpoints.iter().cloned()) {
            ui.set_audio_endpoints(Rc::new(VecModel::from(endpoints)).into());
        }
        let columns = std::array::from_fn::<_, 3, _>(|bus| {
            let active = plan.target(bus, items);
            let mut primary = Vec::new();
            let mut excluded = Vec::new();
            for id in plan.list(bus, items) {
                let item = items.iter().find(|r| r.0 == id);
                let name = item
                    .map(|r| endpoint_name(&r.1))
                    .or_else(|| plan.labels.get(&id).map(String::as_str))
                    .unwrap_or("Неизвестное устройство");
                let hidden = plan.is_excluded(bus, &id);
                let selected = active.as_ref() == Some(&id);
                let row = RouteRow {
                    key: id.into(),
                    title: name.into(),
                    online: item.is_some(),
                    selected,
                    excluded: hidden,
                };
                if hidden {
                    excluded.push(row);
                } else {
                    primary.push(row);
                }
            }
            RouteColumn {
                primary: Rc::new(VecModel::from(primary)).into(),
                excluded: Rc::new(VecModel::from(excluded)).into(),
            }
        });
        let old = ui.get_route_columns();
        if old.row_count() != 3
            || !old.iter().zip(&columns).all(|(a, b)| {
                a.primary.iter().eq(b.primary.iter()) && a.excluded.iter().eq(b.excluded.iter())
            })
        {
            ui.set_route_columns(Rc::new(VecModel::from(columns.to_vec())).into());
        }
        ui.set_cycle_all_key(shortcuts::label(shortcuts::cycle_all(&self.db)).into());
        ui.set_routing_note(self.router.status.message.as_str().into());
    }
    pub fn routing_action(&mut self, ui: &Hub, action: &str, key: &str, value: i32) -> Status {
        if !self.active("audio") {
            return Err("Включите «Звук» в каталоге".into());
        }
        let mut next = self.router.plan.clone();
        let items = self.cache.get("audio").map_or(&[][..], Vec::as_slice);
        let all_outputs = action == "route-cycle-all";
        let bus = if all_outputs {
            0
        } else if action == "route-drop" {
            (value / 10000).clamp(0, 2) as usize
        } else if action == "route-cycle" {
            value.clamp(0, 2) as usize
        } else {
            ui.get_bus().clamp(0, 2) as usize
        };
        match action {
            "route-tab" => {
                ui.set_bus(value.clamp(0, 2));
                ui.set_scroll_y(0.);
                self.route_view(ui);
                return Ok(());
            }
            "route-app" => {
                let name = application(key).ok_or("Системный звук использует настройки Windows")?;
                if value == 3 {
                    next.microphone_apps.insert(name);
                } else if value == -1 {
                    next.microphone_apps.remove(&name);
                } else if matches!(value, 1 | 2) {
                    next.assignments.insert(name, value as u8);
                } else {
                    next.assignments.remove(&name);
                }
            }
            "route-cycle" => {
                if !next.cycle(bus, items) {
                    return Err(
                        "Для переключения нужны два доступных устройства вне исключений".into(),
                    );
                }
            }
            "route-cycle-all" => {
                if !next.cycle_outputs(items) {
                    return Err("Нет другого выхода, разрешённого для обоих каналов".into());
                }
            }
            "route-drop" => {
                let list = next.list(bus, items);
                if !list.iter().any(|id| id == key) {
                    return Err("Устройство отключено".into());
                }
                let hidden = value % 10000 >= 5000;
                let index = (value % 5000).max(0) as usize;
                let (mut included, mut excluded): (Vec<_>, Vec<_>) = list
                    .into_iter()
                    .filter(|id| id != key)
                    .partition(|id| !next.is_excluded(bus, id));
                let lane = if hidden { &mut excluded } else { &mut included };
                lane.insert(index.min(lane.len()), key.to_owned());
                next.excluded[bus] = excluded.clone();
                included.extend(excluded);
                next.priority[bus] = included;
            }
            "route-forget" => {
                next.priority[bus].retain(|k| k != key);
                next.excluded[bus].retain(|k| k != key);
            }
            "route-virtual" => {
                next.virtual_devices = value != 0;
            }
            _ => return Err("Неизвестная команда канала".into()),
        }
        next.remember(items);
        save(&self.db.0, &next)?;
        self.router.plan = next;
        let label = self
            .router
            .plan
            .target(bus, items)
            .and_then(|id| items.iter().find(|r| r.0 == id))
            .map(|d| endpoint_name(&d.1))
            .unwrap_or("Нет устройств")
            .to_owned();
        let channel = if all_outputs {
            "Gaming и Chat"
        } else {
            CHANNELS[bus]
        };
        ui.set_status(if action == "route-app" {
            "Назначение сохранено. Если устройство приложения не сменилось, перезапустите его звуковой поток.".into()
        } else {
            format!("{channel} · {label}").into()
        });
        if ui.get_page() == "audio" {
            rows(ui, items, &self.db, &self.manual);
        }
        self.sync_routing(ui)?;
        self.route_view(ui);
        if matches!(action, "route-cycle" | "route-cycle-all") {
            if let Err(e) = crate::route_notice::show(channel, &label, ui.get_dark(), ui.get_mint())
            {
                eprintln!("Уведомление модуля «Звук»: {e}");
            }
        }
        Ok(())
    }
}
#[test]
fn route_snapshot() {
    let db = Connection::open_in_memory().unwrap();
    let mut plan = load(&db).unwrap();
    plan.assignments.insert("example.exe".into(), 1);
    plan.priority[1].push("out:usb".into());
    save(&db, &plan).unwrap();
    assert_eq!(load(&db).unwrap(), plan);
    plan.priority[1].push("in:wrong".into());
    assert!(save(&db, &plan).is_err());
    assert_eq!(load(&db).unwrap().priority[1], ["out:usb"]);
}

/// Probe without elevation first. UAC is used only after the user chose
/// "Подключить устройства" and only for this verified, locked audio binary.
pub fn install_virtual() -> Status {
    use std::os::windows::fs::OpenOptionsExt;
    use windows::core::{w, HSTRING, PCWSTR};
    use windows::Win32::{
        Foundation::*,
        System::{Com::*, Threading::*},
        UI::{Shell::*, WindowsAndMessaging::SW_HIDE},
    };
    let path = module("audio");
    let _locked = std::fs::OpenOptions::new()
        .read(true)
        .share_mode(1)
        .open(&path)
        .map_err(err)?;
    let probe = packages::command("audio")?
        .arg("--probe-virtual-audio")
        .status()
        .map_err(err)?;
    match probe.code() {
        Some(0) => return Ok(()),
        Some(2) => {}
        _ => return Err("Проверьте доступ к контроллеру USB/IP в диспетчере устройств.".into()),
    }
    let file = HSTRING::from(path.as_os_str());
    unsafe {
        CoInitializeEx(None, COINIT_APARTMENTTHREADED)
            .ok()
            .map_err(err)?;
        let mut launch = SHELLEXECUTEINFOW {
            cbSize: std::mem::size_of::<SHELLEXECUTEINFOW>() as u32,
            fMask: SEE_MASK_NOCLOSEPROCESS | SEE_MASK_NOASYNC,
            lpVerb: w!("runas"),
            lpFile: PCWSTR(file.as_ptr()),
            lpParameters: w!("--install-virtual-audio"),
            nShow: SW_HIDE.0,
            ..Default::default()
        };
        let res = ShellExecuteExW(&mut launch);
        CoUninitialize();
        res.map_err(|e| {
            if e.code() == ERROR_CANCELLED.to_hresult() {
                "Установка отменена".to_owned()
            } else {
                format!("Не удалось открыть установку USB/IP ({e})")
            }
        })?;
        let waited = WaitForSingleObject(launch.hProcess, 180000);
        let mut code = 0;
        let result = GetExitCodeProcess(launch.hProcess, &mut code);
        let _ = CloseHandle(launch.hProcess);
        if waited != WAIT_OBJECT_0 {
            return Err(
                "Windows ещё устанавливает драйвер. Повторите подключение после завершения.".into(),
            );
        }
        result.map_err(err)?;
        match code {
            0 => Ok(()),
            3010 => Err("Драйвер установлен. Перезагрузите Windows перед подключением.".into()),
            4 => Err(
                "Контроллер USB/IP уже установлен. Проверьте его в диспетчере устройств.".into(),
            ),
            _ => Err(format!(
                "Windows не установила USB/IP (0x{code:08X}). Доступны прямые маршруты."
            )),
        }
    }
}
