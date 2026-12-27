use hub::core::*;
#[path = "brightness/identity.rs"]
mod identity;
#[path = "brightness/panels.rs"]
mod panels;
use identity::*;
use std::{
    sync::{mpsc, Arc},
    time::{Duration, Instant},
};
use windows::Win32::UI::WindowsAndMessaging::EDD_GET_DEVICE_INTERFACE_NAME;
use windows::{
    core::BOOL,
    Win32::{Devices::Display::*, Foundation::*, Graphics::Gdi::*},
};
unsafe extern "system" fn collect(h: HMONITOR, _: HDC, _: *mut RECT, p: LPARAM) -> BOOL {
    (*(p.0 as *mut Vec<HMONITOR>)).push(h);
    BOOL(1)
}
unsafe fn screens(req: &Request, all: Vec<Screen>, internal: Vec<String>) -> Output {
    let mut handles: Vec<HMONITOR> = vec![];
    EnumDisplayMonitors(
        None,
        None,
        Some(collect),
        LPARAM(std::ptr::addr_of_mut!(handles) as isize),
    )
    .ok()
    .map_err(|e| e.to_string())?;
    let n = handles.len();
    let (tx, rx) = mpsc::channel();
    let shared = Arc::new((req.clone(), all, internal));
    let end = Instant::now() + Duration::from_millis(1800);
    for (index, h) in handles.into_iter().enumerate() {
        // HMONITOR is a desktop identifier. Recheck it with GetMonitorInfoW
        // inside its worker before acquiring any physical monitor handles.
        let raw = h.0 as usize;
        let shared = shared.clone();
        let reply = tx.clone();
        std::thread::Builder::new()
            .spawn(move || {
                let (request, topology, panels) = &*shared;
                let response =
                    unsafe { read_source(HMONITOR(raw as _), request, topology, panels) };
                let _ = reply.send((index, response));
            })
            .map_err(|e| e.to_string())?;
    }
    drop(tx);
    gather(rx, n, end)
}

fn gather(rx: mpsc::Receiver<(usize, Output)>, count: usize, end: Instant) -> Output {
    let mut replies = vec![];
    for _ in 0..count {
        match rx.recv_timeout(end.saturating_duration_since(Instant::now())) {
            Ok((i, rows)) => match rows {
                Ok(items) => replies.push((i, items)),
                Err(error) => eprintln!("{error}"),
            },
            Err(_) => break,
        }
    }
    if replies.len() != count {
        if replies.iter().all(|(_, rows)| rows.is_empty()) {
            return Err("Монитор не ответил на запрос DDC/CI".into());
        }
        eprintln!("Не все мониторы ответили на запрос DDC/CI");
    }
    replies.sort_by_key(|r| r.0);
    Ok(replies.into_iter().flat_map(|(_, rows)| rows).collect())
}

unsafe fn read_source(h: HMONITOR, req: &Request, all: &[Screen], internal: &[String]) -> Output {
    let mut list = vec![];

    let mut info = MONITORINFOEXW::default();
    info.monitorInfo.cbSize = std::mem::size_of::<MONITORINFOEXW>() as u32;
    if !GetMonitorInfoW(h, &mut info.monitorInfo).as_bool() {
        return Ok(list);
    }
    let source = wide(&info.szDevice);
    let mut count = 0;
    if GetNumberOfPhysicalMonitorsFromHMONITOR(h, &mut count).is_err() || count == 0 {
        if !all
            .iter()
            .any(|screen| screen.source.eq_ignore_ascii_case(&source))
        {
            let display = Screen::new(source.clone(), String::new(), String::new());
            list.push(Item(
                format!("ddc:{source}:0"),
                display.label("Монитор"),
                -1,
                false,
            ));
        }
        return Ok(list);
    }
    let mut monitors = vec![PHYSICAL_MONITOR::default(); count as usize];
    if GetPhysicalMonitorsFromHMONITOR(h, &mut monitors).is_err() {
        return Ok(list);
    }
    let mut failed = false;
    for (i, m) in monitors.iter().enumerate() {
        let desc = m.szPhysicalMonitorDescription;
        let name = wide(&desc);
        let mut d = DISPLAY_DEVICEW {
            cb: std::mem::size_of::<DISPLAY_DEVICEW>() as u32,
            ..Default::default()
        };
        let id = if EnumDisplayDevicesW(
            windows::core::PCWSTR(info.szDevice.as_ptr()),
            i as u32,
            &mut d,
            EDD_GET_DEVICE_INTERFACE_NAME,
        )
        .as_bool()
        {
            instance(&wide(&d.DeviceID))
        } else {
            String::new()
        };
        let fallback;
        let screen = if let Some(s) = resolve(all, &source, &id, count) {
            s
        } else {
            // An unmatched target cannot establish serial uniqueness across the topology.
            fallback = Screen {
                serial: None,
                ..Screen::new(source.clone(), id, String::new())
            };
            &fallback
        };
        if !screen.id.is_empty() && internal.contains(&screen.id) {
            continue;
        }
        let key = if screen.id.is_empty() {
            format!("ddc:{source}:{i}")
        } else {
            screen.key(all)
        };
        let mut label = screen.label(if name.is_empty() {
            "Монитор"
        } else {
            &name
        });
        if count > 1 {
            label.push_str(&format!(" · {}", i + 1))
        }
        let (mut low, mut cur, mut high) = (0, 0, 0);
        let dev = m.hPhysicalMonitor;
        let native = GetMonitorBrightness(dev, &mut low, &mut cur, &mut high) != 0
            && high > low
            && (low..=high).contains(&cur);
        if !native {
            low = 0;
            if GetVCPFeatureAndVCPFeatureReply(dev, 0x10, None, &mut cur, Some(&mut high)) == 0
                || high == 0
                || cur > high
            {
                list.push(Item(key, label, -1, false));
                continue;
            }
        }
        if req.key == key && req.action == "set" {
            let target = low
                + (((high - low) as f64 * req.value.clamp(0, 100) as f64 / 100.).round() as u32);
            let accepted = if native {
                SetMonitorBrightness(dev, target) != 0
                    && GetMonitorBrightness(dev, &mut low, &mut cur, &mut high) != 0
            } else {
                SetVCPFeature(dev, 0x10, target) != 0
                    && GetVCPFeatureAndVCPFeatureReply(dev, 0x10, None, &mut cur, Some(&mut high))
                        != 0
            };
            if !accepted || high <= low || !(low..=high).contains(&cur) {
                failed = true;
                continue;
            }
        }
        let pct = (cur.saturating_sub(low) as f64 * 100. / (high - low) as f64).round() as i32;
        list.push(Item(key, label, pct, false))
    }
    if let Err(error) = DestroyPhysicalMonitors(&monitors) {
        eprintln!("{error}");
    }
    if failed {
        return Err("Монитор не подтвердил изменение".into());
    }
    Ok(list)
}

fn resolve<'a>(all: &'a [Screen], source: &str, id: &str, count: u32) -> Option<&'a Screen> {
    let mut matching = all.iter().filter(|s| s.source.eq_ignore_ascii_case(source));
    if !id.is_empty() {
        return matching.find(|s| s.id == id);
    }
    let only = matching.next()?;
    (count == 1 && matching.next().is_none()).then_some(only)
}

fn panel_id(instance: &str) -> String {
    instance
        .rsplit_once('_')
        .filter(|(_, suffix)| suffix.parse::<u32>().is_ok())
        .map_or(instance, |(id, _)| id)
        .to_ascii_uppercase()
}

fn brightness(req: &Request) -> Output {
    let mut all = unsafe { topology() };
    if let Some(local) = std::env::var_os("LOCALAPPDATA") {
        let folder = std::path::PathBuf::from(local).join("OrbitHub/duplicate-edid");
        if let Err(e) = remember_duplicates(&mut all, &folder) {
            eprintln!("Не удалось проверить повторяющиеся EDID: {e}");
            // Fail closed on ambiguous identities if the cache cannot be read.
            for screen in &mut all {
                screen.serial = None;
            }
        }
    }
    let (tx, rx) = mpsc::sync_channel(1);
    let request = req.clone();
    std::thread::Builder::new()
        .spawn(move || {
            let _ = tx.send(panels::read(&request));
        })
        .map_err(|e| e.to_string())?;
    let panels = rx
        .recv_timeout(Duration::from_millis(2400))
        .unwrap_or_else(|_| {
            Err(windows::core::Error::new(
                ERROR_TIMEOUT.to_hresult(),
                "Встроенный экран не ответил на запрос WMI",
            ))
        });
    let mut rows = vec![];
    let mut internal = vec![];
    if let Ok(entries) = &panels {
        for (instance, value) in entries {
            let id = panel_id(instance);
            let label = all.iter().find(|s| s.id == id).map_or_else(
                || {
                    format!(
                        "Встроенный экран · {}",
                        id.split('\\').nth(1).unwrap_or("LCD")
                    )
                },
                |s| s.label("Встроенный экран"),
            );
            internal.push(id);
            rows.push(Item(format!("panel:{instance}"), label, *value, false));
        }
    }
    let external = match unsafe { screens(req, all.clone(), internal.clone()) } {
        Ok(data) => data,
        Err(e) if req.action != "set" || req.key.starts_with("panel:") => {
            eprintln!("{e}");
            vec![]
        }
        Err(e) => return Err(e),
    };
    if let Err(e) = panels {
        use windows::Win32::System::Wmi::{WBEM_E_INVALID_CLASS, WBEM_E_NOT_SUPPORTED};
        let missing_provider =
            [WBEM_E_INVALID_CLASS.0, WBEM_E_NOT_SUPPORTED.0].contains(&e.code().0);
        if (external.is_empty() && all.is_empty() && !missing_provider)
            || (req.action == "set" && req.key.starts_with("panel:"))
        {
            return Err(e.to_string());
        }
    }
    rows.extend(external);
    if req.action != "set" {
        for screen in &all {
            let key = screen.key(&all);
            if !internal.contains(&screen.id) && !rows.iter().any(|r| r.0 == key) {
                rows.push(Item(key, screen.label("Монитор"), -1, false));
            }
        }
    }
    if req.action == "set" && !rows.iter().any(|r| r.0 == req.key && r.2 >= 0) {
        return Err("Монитор отключён или не поддерживает регулировку яркости".into());
    }
    Ok(rows)
}

fn main() {
    worker(|req| brightness(&req))
}

#[cfg(test)]
mod tests {
    use super::*;
    fn screen(port: u8, serial: &str) -> Screen {
        Screen {
            source: format!(r"\\.\DISPLAY{port}"),
            id: format!(r"DISPLAY\DEL1234\{port}"),
            model: "DELL U2723QE".into(),
            serial: Some(serial.into()),
            connector: "",
        }
    }
    #[test]
    fn matching_uses_complete_instance_including_uid() {
        let path = instance(r"\\?\DISPLAY#del1234#5&c&0&UID1#{abc}");
        assert_eq!(path, panel_id(r"DISPLAY\DEL1234\5&C&0&UID1_0"));
        assert_ne!(path, panel_id(r"DISPLAY\DEL1234\5&C&0&UID10_0"));
    }
    #[test]
    fn cloned_sources_require_exact_target() {
        let mut all = [screen(1, "AB"), screen(2, "CD")];
        all[1].source = all[0].source.clone();
        let source = &all[0].source;
        assert_eq!(
            resolve(&all, source, &all[1].id, 2)
                .unwrap()
                .serial
                .as_deref(),
            Some("CD")
        );
        assert!(resolve(&all, source, "", 2).is_none());
        assert!(resolve(&all, source, "wrong", 1).is_none());
    }
    #[test]
    fn identical_models_keep_identity_when_moved() {
        let all = [screen(1, "AB"), screen(2, "CD")];
        let moved = [screen(3, "CD"), screen(4, "AB")];
        assert_eq!(all[0].key(&all), moved[1].key(&moved));
        assert_ne!(all[0].key(&all), all[1].key(&all));
        assert_ne!(all[0].label(""), all[1].label(""));
    }
    #[test]
    fn duplicate_serial_uses_device_path() {
        let all = [screen(1, "AB"), screen(2, "AB")];
        assert_ne!(all[0].key(&all), all[1].key(&all));
    }

    #[test]
    fn same_edid_keeps_key_after_unplug_rename_and_reorder() {
        let dir = std::env::temp_dir().join(format!(
            "orbit-edid-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .unwrap()
                .as_nanos()
        ));
        let mut both = [screen(1, "AB"), screen(2, "AB")];
        remember_duplicates(&mut both, &dir).unwrap();
        let key = both[1].key(&both);
        assert_ne!(key, both[0].key(&both));
        let mut remaining = [screen(2, "AB")];
        remaining[0].model = "Renamed".into();
        remaining[0].source = r"\\.\DISPLAY1".into();
        remember_duplicates(&mut remaining, &dir).unwrap();
        assert_eq!(key, remaining[0].key(&remaining));
        assert_ne!(both[1].label(""), remaining[0].label(""));
        let mut reconnected = [screen(2, "AB"), screen(1, "AB"), screen(3, "CD")];
        remember_duplicates(&mut reconnected, &dir).unwrap();
        assert_eq!(key, reconnected[0].key(&reconnected));
        assert_eq!(reconnected[2].key(&reconnected), "ddc:DEL1234:CD");
        std::fs::remove_dir_all(dir).unwrap();
    }
    #[test]
    fn model_and_source_are_not_stable_ids() {
        let mut all = [screen(1, "AB")];
        let key = all[0].key(&all);
        all[0].model = "Office".into();
        all[0].source = r"\\.\DISPLAY9".into();
        assert_eq!(all[0].key(&all), key);
        assert_eq!(all[0].label(""), "Office · Экран 9");
    }

    #[test]
    fn slow_monitor_does_not_remove_other_sources_or_reorder_them() {
        let (tx, rx) = mpsc::channel();
        let row = |id: &str| Ok(vec![Item(id.to_owned(), id.to_owned(), 55, false)]);
        tx.send((2, row("c"))).unwrap();
        tx.send((0, row("a"))).unwrap();
        tx.send((1, Err("Ошибка драйвера".into()))).unwrap();
        let items = gather(rx, 4, Instant::now() + Duration::from_millis(10)).unwrap();
        assert_eq!(
            items.iter().map(|r| r.0.as_str()).collect::<Vec<_>>(),
            ["a", "c"]
        );
    }
    #[test]
    fn no_ddc_response_is_an_error() {
        let (_tx, rx) = mpsc::channel();
        assert!(gather(rx, 1, Instant::now()).is_err());
    }
    #[test]
    fn connector_is_display_only() {
        let mut panel = screen(3, "123");
        let old = panel.key(std::slice::from_ref(&panel));
        panel.connector = "HDMI";
        panel.model = "MO34WQC36".into();
        assert_eq!(panel.label(""), "MO34WQC36 · HDMI · Экран 3");
        assert_eq!(panel.key(std::slice::from_ref(&panel)), old);
    }
}
