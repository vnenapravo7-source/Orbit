use super::*;
use hub::routes::{self, Report, Settings};
use std::io::{BufRead, Write};
use std::sync::mpsc::{channel, Receiver, RecvTimeoutError};
use std::time::Instant;
use windows::Win32::System::WinRT::{RoInitialize, RoUninitialize, RO_INIT_MULTITHREADED};

fn applications(items: &[Item]) -> policy::Apps {
    let mut apps = policy::Apps::new();
    for row in items {
        let Some((_, pid)) = row.0.strip_prefix("app:").and_then(|k| k.rsplit_once('|')) else {
            continue;
        };
        let Ok(pid) = pid.parse::<u32>() else {
            continue;
        };
        if pid == 0 || pid == std::process::id() {
            continue;
        }
        if let Some(name) = routes::application(&row.1) {
            apps.entry(name).or_default().insert(pid);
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
    attached: bool,
) -> (Report, HashMap<String, String>) {
    let active = std::array::from_fn(|bus| settings.plan.target(bus, items).unwrap_or_default());
    let mut report = Report {
        active,
        attached,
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
        let target = if attached {
            virtual_key.map_or(physical, |d| &d.0)
        } else {
            physical
        };
        if let Some(key) = target.strip_prefix("out:") {
            targets.insert(app.clone(), key.to_string());
        }
    }
    if settings.plan.virtual_devices && !attached {
        report.message = "Виртуальные устройства не подключены. Действует прямой вывод.".into();
    }
    (report, targets)
}

fn microphone_targets(settings: &Settings, items: &[Item], report: &Report) -> HashMap<String, String> {
    let physical = report.active[2].as_str();
    let endpoint = if report.attached {
        routes::virtual_endpoint_keys(items).map_or(physical, |keys| keys[2])
    } else {
        physical
    };
    let Some(id) = endpoint.strip_prefix("in:") else { return HashMap::new() };
    settings.plan.microphone_apps.iter().map(|name| (name.clone(), id.to_owned())).collect()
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
    loop {
        let mut current_devices = None;
        let next = match snapshot(&e) {
            Ok((items, running)) => {
                apps = running;
                let (attached, reason) = buses.sync(&settings, &items);
                let (mut current, links) = targets(&settings, &items, attached);
                if !reason.is_empty() {
                    current.message = reason;
                }
                if let Err(error) = mapper.apply(&apps, &links) {
                    current.message = error;
                }
                if let Err(error) = microphone.apply(&apps, &microphone_targets(&settings, &items, &current)) {
                    current.message = error;
                }
                current_devices = Some(items);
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
            if let Some(items) = &current_devices {
                buses.sync(new, items);
            }
        }) {
            break;
        }
    }
    let playback = mapper.apply(&apps, &HashMap::new());
    let capture = microphone.apply(&apps, &HashMap::new());
    playback.and(capture)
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
    assert_eq!(targets(&s, &list, true).1["example.exe"], "chat");
    assert_eq!(targets(&s, &list, false).1["example.exe"], "speakers");
    assert!(targets(&s, &list[1..], true).1.is_empty());
}
