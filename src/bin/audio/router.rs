use super::*;
use hub::routes::{self, Report, Settings};
use std::io::{BufRead, Write};
use std::sync::mpsc::{channel, RecvTimeoutError};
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
    let mut mapper = policy::Mapper::default();
    let mut apps = policy::Apps::new();
    loop {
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
        match rx.recv_timeout(Duration::from_millis(1100)) {
            Ok(s) => {
                settings = rx.try_iter().last().unwrap_or(s);
            }
            Err(RecvTimeoutError::Disconnected) => break,
            Err(RecvTimeoutError::Timeout) => {}
        }
    }
    mapper.apply(&apps, &HashMap::new())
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
