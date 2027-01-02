use super::*;
use hub::routes::{self, Report, Settings};
use std::io::{BufRead, Write};
use std::sync::mpsc::{channel, Receiver, RecvTimeoutError};
use std::time::Instant;
use windows::Win32::System::WinRT::{RoInitialize, RoUninitialize, RO_INIT_MULTITHREADED};

fn applications(items: &[Item]) -> policy::Apps {
    let mut apps = policy::Apps::new();
    for row in items {
        if !row.0.starts_with("app:") {
            continue;
        }
        let Some(name) = routes::application(&row.1) else { continue };
        for pid in routes::session_pids(&row.0, &row.1).filter(|pid| *pid != std::process::id()) {
            apps.entry(name.clone()).or_default().insert(pid);
        }
    }
    apps
}
unsafe fn snapshot(e: &IMMDeviceEnumerator) -> Result<(Vec<Item>, policy::Apps), String> {
    let items = enumerate(e, &Request::default()).map_err(|e| e.to_string())?;
    let apps = applications(&items);
    Ok((items, apps))
}

fn targets(
    settings: &Settings,
    items: &[Item],
    ready: [bool; 3],
) -> (Report, HashMap<String, String>) {
    let active = std::array::from_fn(|bus| settings.plan.target(bus, items).unwrap_or_default());
    let mut report = Report {
        active,
        attached: ready.iter().all(|value| *value),
        ready,
        ..Default::default()
    };
    let mut targets = HashMap::new();
    for (app, group) in &settings.plan.assignments {
        let bus = *group as usize - 1;
        let physical = &report.active[bus];
        if physical.is_empty() {
            continue;
        }
        let virtual_key = items
            .iter()
            .find(|r| r.0.starts_with("out:") && routes::virtual_id(&r.1) == Some(bus));
        let target = if ready[bus] {
            virtual_key.map_or(physical, |d| &d.0)
        } else {
            physical
        };
        if let Some(key) = target.strip_prefix("out:") {
            targets.insert(app.clone(), key.to_string());
        }
    }
    if settings.plan.virtual_devices && !report.attached {
        report.message = "Каналы без готового физического маршрута используют прямое подключение.".into();
    }
    (report, targets)
}

fn microphone_targets(settings: &Settings, items: &[Item], report: &Report) -> HashMap<String, String> {
    let physical = report.active[2].as_str();
    let endpoint = if report.ready[2] {
        routes::virtual_keys_by_bus(items)[2].unwrap_or(physical)
    } else {
        physical
    };
    let Some(id) = endpoint.strip_prefix("in:") else { return HashMap::new() };
    settings.plan.microphone_apps.iter().map(|name| (name.clone(), id.to_owned())).collect()
}
unsafe fn restore_unavailable_defaults(
    e: &IMMDeviceEnumerator,
    items: &[Item],
    current: &Report,
    unavailable: [bool; 3],
) -> Win<bool> {
    let virtuals = routes::virtual_keys_by_bus(items);
    let mut changes = Vec::new();
    for (flow, prefix) in [(eRender, "out"), (eCapture, "in")] {
        for role in [eConsole, eMultimedia, eCommunications] {
            let Ok(existing) = e.GetDefaultAudioEndpoint(flow, role).and_then(|d| d.GetId()) else {
                continue;
            };
            let original = owned(existing);
            let key = format!("{prefix}:{original}");
            let Some(bus) = virtuals.iter().position(|&id| id == Some(key.as_str())) else {
                continue;
            };
            if !unavailable[bus] {
                continue;
            }
            let active = current.active[bus].strip_prefix(prefix).and_then(|k| k.strip_prefix(':'));
            let physical = active.or_else(|| items.iter()
                .find(|row| row.0.starts_with(&format!("{prefix}:")) && routes::virtual_id(&row.1).is_none())
                .and_then(|row| row.0.split_once(':').map(|(_, id)| id)));
            if let Some(target) = physical {
                changes.push(((flow, role), original, target.to_owned()));
            }
        }
    }
    if changes.is_empty() {
        return Ok(false);
    }
    let policy = policy_config()?;
    apply_defaults(&changes, |(flow, role), expected, target, restoring| {
        let current = owned(e.GetDefaultAudioEndpoint(flow, role)?.GetId()?);
        if current == target || restoring && current != expected {
            return Ok(());
        }
        if current != expected {
            return Err(windows::core::Error::new(E_FAIL, "Устройство по умолчанию изменилось в Windows."));
        }
        let id = windows::core::HSTRING::from(target);
        (policy.vtable().set)(policy.as_raw(), windows::core::PCWSTR(id.as_ptr()), role).ok()?;
        if owned(e.GetDefaultAudioEndpoint(flow, role)?.GetId()?) != target {
            return Err(windows::core::Error::new(E_FAIL, "Windows не подтвердила возврат аудиоустройства."));
        }
        Ok(())
    })?;
    Ok(true)
}
fn report(data: &Report) -> bool {
    let out = std::io::stdout();
    writeln!(
        out.lock(),
        "{}",
        serde_json::to_string(data).unwrap_or_default()
    )
    .is_ok()
}
pub unsafe fn main() {
    if let Err(e) = RoInitialize(RO_INIT_MULTITHREADED) {
        report(&Report {
            message: e.to_string(),
            ..Default::default()
        });
        return;
    }
    if let Err(e) = serve() {
        report(&Report {
            message: e,
            ..Default::default()
        });
    }
    RoUninitialize();
}
unsafe fn serve() -> Result<(), String> {
    let e: IMMDeviceEnumerator =
        CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL).map_err(|e| e.to_string())?;
    let (tx, rx) = channel();
    std::thread::spawn(move || {
        for line in std::io::stdin().lock().lines().map_while(Result::ok) {
            let Ok(config) = serde_json::from_str::<Settings>(&line) else {
                break;
            };
            if !config.plan.valid() || tx.send(config).is_err() {
                break;
            }
        }
    });
    let mut settings = rx.recv().map_err(|e| e.to_string())?;
    let mut previous = None;
    let mut buses = virtualbus::Buses::default();
    let mut mapper = policy::Mapper::new(eRender);
    let mut microphone = policy::Mapper::new(eCapture);
    let mut apps = policy::Apps::new();
    let mut unavailable_since = [None; 3];
    let mut last_devices = Vec::new();
    loop {
        let mut current_devices = None;
        let next = match snapshot(&e) {
            Ok((items, running)) => {
                apps = running;
                let (ready, reason) = buses.sync(&settings, &items);
                let (mut current, links) = targets(&settings, &items, ready);
                if !reason.is_empty() {
                    current.message = reason;
                }
                let now = Instant::now();
                let unavailable = std::array::from_fn(|bus| {
                    if ready[bus] {
                        unavailable_since[bus] = None;
                        false
                    } else {
                        let since = unavailable_since[bus].get_or_insert(now);
                        now.duration_since(*since) >= Duration::from_secs(3)
                    }
                });
                if unavailable.iter().any(|value| *value) {
                    match restore_unavailable_defaults(&e, &items, &current, unavailable) {
                        Ok(true) => current.message = "Восстановлены физические устройства по умолчанию.".into(),
                        Ok(false) => {}
                        Err(error) => current.message = error.to_string(),
                    }
                }
                if let Err(error) = mapper.apply(&apps, &links) {
                    current.message = error;
                }
                if let Err(error) = microphone.apply(&apps, &microphone_targets(&settings, &items, &current)) {
                    current.message = error;
                }
                last_devices = items;
                current_devices = Some(&last_devices);
                current
            }
            Err(message) => Report {
                message,
                ..Default::default()
            },
        };
        if previous.as_ref() != Some(&next) {
            if !report(&next) {
                break;
            }
            previous = Some(next);
        }
        if !await_scan(&rx, &mut settings, Duration::from_millis(1100), |new| {
            if let Some(items) = current_devices {
                buses.sync(new, items);
            }
        }) {
            break;
        }
    }
    let playback = mapper.apply(&apps, &HashMap::new());
    let capture = microphone.apply(&apps, &HashMap::new());
    let fallback = if settings.plan.virtual_devices {
        restore_unavailable_defaults(&e, &last_devices, &targets(&settings, &last_devices, [false; 3]).0, [true; 3])
            .map(|_| ()).map_err(|error| error.to_string())
    } else {
        Ok(())
    };
    playback.and(capture).and(fallback)
}
// A fader should only change the signal. Preserve the regular hot-plug
// deadline during long drags and rescan immediately after a routing change.
fn await_scan(
    rx: &Receiver<Settings>,
    settings: &mut Settings,
    maximum: Duration,
    mut dsp: impl FnMut(&Settings),
) -> bool {
    let now = Instant::now();
    while now.elapsed() < maximum {
        match rx.recv_timeout(maximum.saturating_sub(now.elapsed())) {
            Ok(s) => {
                let new = rx.try_iter().last().unwrap_or(s);
                let reroute = new.plan != settings.plan;
                let update = new.plan.virtual_devices && new != *settings;
                *settings = new;
                if reroute {
                    return true;
                }
                if update {
                    dsp(settings);
                }
            }
            Err(RecvTimeoutError::Disconnected) => return false,
            Err(RecvTimeoutError::Timeout) => return true,
        }
    }
    true
}
#[test]
fn rapid_eq_edits_update_the_stream_without_reenumerating_windows_sessions() {
    let (tx, rx) = channel();
    let mut current = Settings::default();
    current.plan.virtual_devices = true;
    for gain in 20..45 {
        tx.send(Settings {
            ceiling: Some(gain),
            ..current.clone()
        })
        .unwrap();
    }
    let mut updates = vec![];
    let timeout = Duration::from_secs(2);
    assert!(await_scan(&rx, &mut current, timeout, |live| {
        updates.push(live.ceiling);
        let mut next = live.clone();
        next.plan.priority[0].push("out:test".into());
        tx.send(next).unwrap();
    }));
    assert_eq!(updates, [Some(44)]);
    assert_eq!(current.plan.priority[0], ["out:test"]);
    assert!(await_scan(&rx, &mut current, Duration::ZERO, |_| panic!()));
    drop(tx);
    assert!(!await_scan(&rx, &mut current, timeout, |_| panic!()));
}
#[test]
fn all_rendering_processes_are_routed_once() {
    let list = vec![
        Item("app:first|21".into(), "CALL.exe\nHeadset".into(), 40, false),
        Item(
            "app:second|21".into(),
            "CALL.exe\nSpeakers".into(),
            40,
            false,
        ),
        Item("app:third|22".into(), "Call.exe\nChat".into(), 50, false),
        Item("out:default|23".into(), "call.exe".into(), 40, false),
        Item("app:system|0".into(), "system.exe".into(), 40, false),
    ];
    let apps = applications(&list);
    assert_eq!(apps.len(), 1);
    assert_eq!(apps["call.exe"], [21, 22].into_iter().collect());
}
#[test]
fn assigned_app_prefers_live_bus_and_falls_back_to_real_device() {
    let mut s = Settings::default();
    s.plan.assignments.insert("example.exe".into(), 2);
    let list = vec![
        Item(
            "out:speakers".into(),
            "Выход • основной · Speakers".into(),
            10,
            false,
        ),
        Item("out:chat".into(), "Выход · sTools Chat".into(), 20, false),
    ];
    assert_eq!(targets(&s, &list, [false, true, false]).1["example.exe"], "chat");
    assert_eq!(targets(&s, &list, [true, false, true]).1["example.exe"], "speakers");
    assert!(targets(&s, &list[1..], [true; 3]).1.is_empty());
}
