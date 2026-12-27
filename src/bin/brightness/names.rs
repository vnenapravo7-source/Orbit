// Some display drivers expose an EDID name only via the WinRT
// DisplayMonitor object. This optional source is never used for identity or
// serial numbers, so delaying or disabling it cannot change saved settings.
use super::identity::{generic, model_name, Screen};
use std::sync::{mpsc, Arc, Mutex};
use std::time::{Duration, Instant};
use windows::{
    core::HSTRING,
    Devices::Display::{
        DisplayMonitor, DisplayMonitorDescriptorKind, DisplayMonitorPhysicalConnectorKind as Plug,
    },
    Win32::System::WinRT::{RoInitialize, RoUninitialize, RO_INIT_MULTITHREADED},
};

fn info(id: &str, path: &str) -> Option<(String, &'static str)> {
    let display = if path.is_empty() {
        None
    } else {
        DisplayMonitor::FromInterfaceIdAsync(&HSTRING::from(path))
            .and_then(|op| op.get())
            .ok()
    }
    .or_else(|| {
        DisplayMonitor::FromIdAsync(&HSTRING::from(id))
            .and_then(|op| op.get())
            .ok()
    })?;
    let mut name = display
        .DisplayName()
        .map(|name| name.to_string_lossy().trim().to_string())
        .unwrap_or_default();
    if generic(&name) {
        name = display
            .GetDescriptor(DisplayMonitorDescriptorKind::Edid)
            .ok()
            .and_then(|block| model_name(&block))
            .unwrap_or_default()
    }
    let connector = match display.PhysicalConnector().ok() {
        Some(Plug::Hdmi) => "HDMI",
        Some(Plug::DisplayPort) => "DP",
        Some(Plug::Dvi) => "DVI",
        Some(Plug::HD15) => "VGA",
        Some(Plug::Lvds) => "LVDS",
        _ => "",
    };
    Some((name, connector))
}

pub fn enrich(screens: &mut [Screen], deadline: Instant) {
    enrich_with(screens, deadline, |id, path| {
        unsafe { RoInitialize(RO_INIT_MULTITHREADED) }.ok()?;
        let result = info(id, path);
        unsafe { RoUninitialize() };
        result
    });
}

fn enrich_with<F>(screens: &mut [Screen], deadline: Instant, get: F)
where
    F: Fn(&str, &str) -> Option<(String, &'static str)> + Send + Sync + 'static,
{
    let unknown = screens
        .iter()
        .enumerate()
        .filter(|(_, screen)| !screen.id.is_empty() && generic(&screen.model))
        .map(|(index, screen)| (index, screen.id.clone(), screen.interface.clone()))
        .collect::<std::collections::VecDeque<_>>();
    if unknown.is_empty() || Instant::now() >= deadline {
        return;
    }
    let end = deadline.min(Instant::now() + Duration::from_millis(380));
    let (tx, rx) = mpsc::channel();
    // An unplugged dock can leave a single WinRT request waiting long after
    // its source disappears. Use distinct jobs with one shared time budget
    // so the remaining screens still get their names and connector types.
    let workers = unknown.len().min(4);
    let queue = Arc::new(Mutex::new(unknown));
    let lookup = Arc::new(get);
    for _ in 0..workers {
        let tasks = Arc::clone(&queue);
        let get = Arc::clone(&lookup);
        let results = tx.clone();
        if let Err(e) = std::thread::Builder::new().spawn(move || {
            while Instant::now() < end {
                let Some((index, id, path)) = tasks.lock().ok().and_then(|mut q| q.pop_front())
                else {
                    break;
                };
                let Some((model, connector)) = get(&id, &path) else {
                    continue;
                };
                if results.send((index, model, connector)).is_err() {
                    break;
                }
            }
        }) {
            eprintln!("Не удалось получить названия экранов: {e}");
        }
    }
    drop(tx);
    while let Ok((index, model, connector)) =
        rx.recv_timeout(end.saturating_duration_since(Instant::now()))
    {
        let screen = &mut screens[index];
        if !generic(&model) {
            screen.model = model
        }
        if screen.connector.is_empty() {
            screen.connector = connector
        }
    }
}

#[test]
fn slow_lookup_does_not_hide_other_names_or_change_identities() {
    let mut monitors = [
        Screen {
            id: "missing".into(),
            ..Default::default()
        },
        Screen {
            id: "working".into(),
            interface: "monitor".into(),
            ..Default::default()
        },
        Screen {
            id: "known".into(),
            model: "G7c".into(),
            ..Default::default()
        },
    ];
    let ready = Arc::new((Mutex::new(false), std::sync::Condvar::new()));
    let release = Arc::clone(&ready);
    enrich_with(
        &mut monitors,
        Instant::now() + Duration::from_secs(2),
        move |id, interface| {
            if id == "missing" {
                let (flag, signal) = &*release;
                let _guard = signal
                    .wait_timeout_while(flag.lock().unwrap(), Duration::from_secs(2), |done| !*done)
                    .unwrap();
                return Some(("Old dock".into(), "HDMI"));
            }
            (id == "working" && interface == "monitor").then(|| ("MO34WQC36".into(), "DP"))
        },
    );
    *ready.0.lock().unwrap() = true;
    ready.1.notify_all();
    assert!(monitors[0].model.is_empty());
    assert_eq!(monitors[1].model, "MO34WQC36");
    assert_eq!(monitors[1].connector, "DP");
    assert_eq!(monitors[1].id, "working");
    assert_eq!(monitors[2].model, "G7c");
}
