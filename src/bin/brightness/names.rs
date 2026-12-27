// Some display drivers expose an EDID name only via the WinRT
// DisplayMonitor object. This optional source is never used for identity or
// serial numbers, so delaying or disabling it cannot change saved settings.
use super::identity::{generic, model_name, Screen};
use std::sync::mpsc;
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
    let unknown = screens
        .iter()
        .enumerate()
        .filter(|(_, screen)| !screen.id.is_empty() && generic(&screen.model))
        .map(|(index, screen)| (index, screen.id.clone(), screen.interface.clone()))
        .collect::<Vec<_>>();
    if unknown.is_empty() || Instant::now() >= deadline {
        return;
    }
    let end = deadline.min(Instant::now() + Duration::from_millis(380));
    let (tx, rx) = mpsc::channel();
    if let Err(e) = std::thread::Builder::new().spawn(move || {
        if unsafe { RoInitialize(RO_INIT_MULTITHREADED) }.is_err() {
            return;
        }
        for (index, id, path) in unknown {
            if Instant::now() >= end {
                break;
            }
            if let Some((model, connector)) = info(&id, &path) {
                if tx.send((index, model, connector)).is_err() {
                    break;
                }
            }
        }
        unsafe { RoUninitialize() }
    }) {
        eprintln!("Не удалось получить названия экранов: {e}");
        return;
    }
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
