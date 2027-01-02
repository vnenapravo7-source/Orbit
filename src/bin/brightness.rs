use hub::core::*;
#[path = "brightness/ddc.rs"]
mod ddc;
#[path = "brightness/identity.rs"]
mod identity;
#[path = "brightness/names.rs"]
mod names;
#[path = "brightness/panels.rs"]
mod panels;
use identity::*;
use std::{
    collections::HashSet,
    sync::{mpsc, Arc},
    time::{Duration, Instant},
};
use windows::{
    core::BOOL,
    Win32::{Devices::Display::*, Foundation::*, Graphics::Gdi::*},
};

unsafe extern "system" fn collect(h: HMONITOR, _: HDC, _: *mut RECT, p: LPARAM) -> BOOL {
    (*(p.0 as *mut Vec<HMONITOR>)).push(h);
    BOOL(1)
}
unsafe fn source_name(h: HMONITOR) -> Option<String> {
    let mut info = MONITORINFOEXW::default();
    info.monitorInfo.cbSize = std::mem::size_of::<MONITORINFOEXW>() as u32;
    if !GetMonitorInfoW(h, std::ptr::addr_of_mut!(info).cast()).as_bool() {
        return None;
    }
    let name = wide(&info.szDevice);
    (!name.is_empty()).then_some(name)
}
unsafe fn desktop() -> Result<Vec<(usize, String)>, String> {
    let mut handles = Vec::<HMONITOR>::new();
    EnumDisplayMonitors(
        None,
        None,
        Some(collect),
        LPARAM(std::ptr::addr_of_mut!(handles) as isize),
    )
    .ok()
    .map_err(|e| e.to_string())?;
    // HMONITOR is a desktop identifier. Each worker verifies the association
    // again before acquiring physical handles and immediately before a write.
    Ok(handles
        .into_iter()
        .filter_map(|h| source_name(h).map(|name| (h.0 as usize, name)))
        .collect())
}

type Reply = (usize, Output);
struct Context {
    req: Request,
    all: Vec<Screen>,
    covered: HashSet<String>,
    end: Instant,
}

fn screens(desktop: Vec<(usize, String)>, context: Arc<Context>) -> Output {
    let count = desktop.len();
    let (tx, rx) = mpsc::channel();
    for (index, (raw, source)) in desktop.into_iter().enumerate() {
        let data = Arc::clone(&context);
        let reply = tx.clone();
        let launch = std::thread::Builder::new().spawn(move || {
            let send = |row| reply.send((index, Ok(vec![row]))).is_ok();
            let result = unsafe { read_source(HMONITOR(raw as _), &source, &data, send) };
            let _ = reply.send((index, result.map(|()| vec![])));
        });
        if let Err(e) = launch {
            let _ = tx.send((index, Err(e.to_string())));
        }
    }
    drop(tx);
    gather(rx, count, context.end)
}

// Deliver each successful physical result as it arrives, even if a different
// clone on the same display later stalls. Empty replies mark completion.
fn gather(rx: mpsc::Receiver<Reply>, count: usize, end: Instant) -> Output {
    let mut replies = vec![];
    let mut done = 0;
    let mut failure = None;
    while done < count {
        match rx.recv_timeout(end.saturating_duration_since(Instant::now())) {
            Ok((_, Ok(rows))) if rows.is_empty() => done += 1,
            Ok((index, Ok(rows))) => replies.push((index, rows)),
            Ok((_, Err(e))) => {
                done += 1;
                eprintln!("{e}");
                failure = Some(e);
            }
            Err(_) => break,
        }
    }
    if done < count {
        failure = Some("Не все мониторы ответили на запрос DDC/CI".into());
    }
    if let Some(message) = failure {
        if replies.is_empty() {
            return Err(message);
        }
        eprintln!("{message}");
    }
    replies.sort_by_key(|r| r.0);
    Ok(replies.into_iter().flat_map(|(_, items)| items).collect())
}

struct Handles(Vec<PHYSICAL_MONITOR>);
impl Handles {
    unsafe fn open(h: HMONITOR) -> Option<Self> {
        let mut count = 0;
        GetNumberOfPhysicalMonitorsFromHMONITOR(h, &mut count).ok()?;
        if !(1..=32).contains(&count) {
            return None;
        }
        let mut monitors = vec![PHYSICAL_MONITOR::default(); count as usize];
        GetPhysicalMonitorsFromHMONITOR(h, &mut monitors).ok()?;
        Some(Self(monitors))
    }
}
impl Drop for Handles {
    fn drop(&mut self) {
        if let Err(error) = unsafe { DestroyPhysicalMonitors(&self.0) } {
            eprintln!("{error}")
        }
    }
}

fn target<'a>(
    active: &'a [Target],
    index: usize,
    count: usize,
    description: &str,
) -> Option<&'a Target> {
    if count == 1 && active.len() == 1 {
        return active.first();
    }
    // For cloned outputs the active ordinal plus the DXVA description is
    // the same mapping used by Monitorian. When a driver changes order,
    // a unique physical description can still identify a single target.
    if active.len() == count {
        if let Some(item) = active.get(index) {
            if !description.is_empty() && item.description.eq_ignore_ascii_case(description) {
                return Some(item);
            }
        }
    }
    if generic(description) {
        return None;
    }
    let mut matching = active
        .iter()
        .filter(|v| friendly(&v.description).eq_ignore_ascii_case(friendly(description)));
    let one = matching.next()?;
    matching.next().is_none().then_some(one)
}
fn resolve<'a>(all: &'a [Screen], source: &str, id: &str, count: u32) -> Option<&'a Screen> {
    let mut matching = all.iter().filter(|s| s.source.eq_ignore_ascii_case(source));
    if !id.is_empty() {
        return matching.find(|s| s.id.eq_ignore_ascii_case(id));
    }
    let only = matching.next()?;
    (count == 1 && matching.next().is_none()).then_some(only)
}

unsafe fn read_source(
    h: HMONITOR,
    source: &str,
    context: &Context,
    mut emit: impl FnMut(Item) -> bool,
) -> Result<(), String> {
    let Context {
        req,
        all,
        covered,
        end,
    } = context;
    let contrast = matches!(req.action.as_str(), "contrast-read" | "contrast-set");
    let writing = matches!(req.action.as_str(), "set" | "contrast-set");
    let targeted = writing || contrast;
    let skip = |screen: &Screen| {
        covered.contains(&screen.key(all))
            || (targeted && screen.key(all) != req.key && !screen.id.is_empty())
    };
    let mut known = all
        .iter()
        .filter(|s| s.source.eq_ignore_ascii_case(source))
        .peekable();
    if known.peek().is_some() && known.all(skip) {
        return Ok(());
    }
    if source_name(h).as_deref() != Some(source) {
        return Ok(());
    }
    let active = targets(source);
    let Some(handles) = Handles::open(h) else {
        return Ok(());
    };
    let count = handles.0.len();
    let mut sent = HashSet::new();
    for (index, physical) in handles.0.iter().enumerate() {
        if Instant::now() >= *end {
            break;
        }
        let desc = physical.szPhysicalMonitorDescription;
        let description = wide(&desc);
        let selection = target(&active, index, count, &description);
        if selection.is_none() && (count > 1 || active.len() > 1) {
            continue;
        }
        let id = selection.map_or("", |t| t.id.as_str());
        let fallback;
        let selected = resolve(all, source, id, count as u32)
            .or_else(|| resolve(all, source, "", count as u32).filter(|s| s.id.is_empty()));
        let screen = if let Some(display) = selected {
            display
        } else {
            // The currently attached target may have changed during the scan.
            // Never route a write to an unmatched path on an occupied source.
            if all
                .iter()
                .any(|d| d.source.eq_ignore_ascii_case(source) && !d.id.is_empty())
            {
                continue;
            }
            fallback = Screen {
                serial: None,
                ..Screen::new(source.into(), id.into(), String::new())
            };
            &fallback
        };
        let key = if screen.id.is_empty() {
            format!("ddc:{source}:{index}")
        } else {
            screen.key(all)
        };
        if skip(screen) || (targeted && req.key != key) || !sent.insert(key.clone()) {
            continue;
        }
        let mut label = screen.label(&description);
        if count > 1 {
            label.push_str(&format!(" · {}", index + 1))
        }
        let is_current = || source_name(h).as_deref() == Some(source) && targets(source) == active;
        let value = ddc::level(
            physical.hPhysicalMonitor,
            if contrast { ddc::Feature::Contrast } else { ddc::Feature::Brightness },
            writing.then_some(req.value),
            *end,
            is_current,
        )?;
        if let Some(pct) = value {
            if !emit(Item(key, label, pct, false)) {
                break;
            }
        } else if !targeted && !emit(Item(format!("shade:{source}|{key}"), label, -1, false)) {
            break;
        }
    }
    Ok(())
}

fn panel_id(instance: &str) -> String {
    instance
        .rsplit_once('_')
        .filter(|(_, suffix)| suffix.parse::<u32>().is_ok())
        .map_or(instance, |(id, _)| id)
        .to_ascii_uppercase()
}

// The CCD and GDI APIs can fail independently, including while a dock
// changes modes. A failed monitor must not erase the other three.
fn inventory(direct: bool, end: Instant) -> Vec<Screen> {
    let (send, recv) = mpsc::channel();
    for use_ccd in [false, true] {
        if direct && use_ccd {
            continue;
        }
        let tx = send.clone();
        if let Err(e) = std::thread::Builder::new().spawn(move || {
            let rows = unsafe {
                if use_ccd {
                    topology()
                } else {
                    gdi_topology()
                }
            };
            let _ = tx.send((use_ccd, rows));
        }) {
            eprintln!("Опрос экранов: {e}")
        }
    }
    drop(send);
    let (mut ccd, mut gdi) = (vec![], vec![]);
    while let Ok((use_ccd, items)) =
        recv.recv_timeout(end.saturating_duration_since(Instant::now()))
    {
        if use_ccd {
            ccd = items
        } else {
            gdi = items
        }
    }
    merge(ccd, gdi)
}

fn panel_rows(entries: Vec<(String, i32)>, all: &[Screen]) -> (Vec<Item>, HashSet<String>) {
    let mut rows = vec![];
    let mut covered = HashSet::new();
    let mut seen = HashSet::new();
    let mut unknown = all
        .iter()
        .filter(|s| (s.internal || all.len() == 1) && s.id.is_empty());
    let only = unknown
        .next()
        .filter(|_| unknown.next().is_none() && entries.len() == 1);
    for (instance, level) in entries {
        let id = panel_id(&instance);
        if id.is_empty() || !(0..=100).contains(&level) || !seen.insert(id.clone()) {
            continue;
        }
        let display = all.iter().find(|s| s.id == id).or(only);
        if !all.is_empty() && display.is_none() && all.iter().all(|s| !s.id.is_empty()) {
            continue;
        }
        let label = if let Some(screen) = display {
            covered.insert(screen.key(all));
            screen.label("Встроенный экран")
        } else {
            format!(
                "Встроенный экран · {}",
                id.split('\\').nth(1).unwrap_or("LCD")
            )
        };
        rows.push(Item(format!("panel:{instance}"), label, level, false));
    }
    (rows, covered)
}

fn fallback(rows: &mut Vec<Item>, all: &[Screen], covered: &HashSet<String>) {
    // A mirrored desktop can only have one software shade. Never stack two
    // overlays, and prefer real hardware for a panel whenever it responds.
    for screen in all {
        let key = screen.key(all);
        let software = format!("shade:{}|{key}", screen.source);
        if covered.contains(&key) || rows.iter().any(|r| r.0 == key || r.0 == software) {
            continue;
        }
        rows.push(Item(software, screen.label("Монитор"), -1, false));
    }
    let mut seen = HashSet::new();
    rows.retain(|r| {
        r.0.strip_prefix("shade:")
            .and_then(|v| v.split_once('|'))
            .is_none_or(|(src, _)| seen.insert(src.to_ascii_uppercase()))
    });
}

fn brightness(req: &Request) -> Output {
    let start = Instant::now();
    let direct = req.action == "direct";
    let contrast = matches!(req.action.as_str(), "contrast-read" | "contrast-set");
    let writing = matches!(req.action.as_str(), "set" | "contrast-set");
    let panel_write = writing && !contrast && req.key.starts_with("panel:");
    if (writing || contrast) && !panel_write && !req.key.starts_with("ddc:") {
        return Err("Не указан экран для аппаратной регулировки".into());
    }
    let deadline = start + Duration::from_millis(if direct { 1750 } else { 6000 });
    let panel_end = start + Duration::from_millis(2400);
    let desktop = if panel_write {
        Ok(vec![])
    } else {
        unsafe { desktop() }
    }
    .unwrap_or_else(|e| {
        eprintln!("Перечисление экранов: {e}");
        vec![]
    });
    let (sender, receiver) = mpsc::channel();
    if !contrast && !direct && (!writing || panel_write) {
        let request = req.clone();
        let reply = sender.clone();
        if let Err(e) = std::thread::Builder::new().spawn(move || {
            let _ = reply.send(panels::read(&request, panel_end).map_err(|e| e.to_string()));
        }) {
            eprintln!("Опрос WMI: {e}")
        }
    }
    drop(sender);
    if panel_write {
        let entries = receiver
            .recv_timeout(panel_end.saturating_duration_since(Instant::now()))
            .map_err(|_| "Встроенный экран не ответил на запрос WMI")??;
        return Ok(entries
            .into_iter()
            .map(|(id, v)| Item(format!("panel:{id}"), "Встроенный экран".into(), v, false))
            .collect());
    }
    let mut all = inventory(
        direct,
        start + Duration::from_millis(if direct { 450 } else { 1150 }),
    );
    if !desktop.is_empty() {
        all.retain(|screen| {
            desktop
                .iter()
                .any(|(_, name)| screen.source.eq_ignore_ascii_case(name))
        });
        for (_, name) in &desktop {
            if !all.iter().any(|s| s.source.eq_ignore_ascii_case(name)) {
                all.push(Screen {
                    source: name.clone(),
                    ..Default::default()
                });
            }
        }
    }
    if !contrast && !direct && !writing {
        names::enrich(&mut all, panel_end)
    }
    if let Some(local) = std::env::var_os("LOCALAPPDATA") {
        let folder = std::path::PathBuf::from(local).join("sTools/duplicate-edid");
        if let Err(e) = remember_duplicates(&mut all, &folder) {
            eprintln!("Не удалось проверить повторяющиеся EDID: {e}");
            for screen in &mut all {
                screen.serial = None
            }
        }
    }
    let entries = match receiver.recv_timeout(panel_end.saturating_duration_since(Instant::now())) {
        Ok(Ok(entries)) => entries,
        Ok(Err(e)) => {
            eprintln!("Опрос WMI: {e}");
            vec![]
        }
        Err(mpsc::RecvTimeoutError::Disconnected) => vec![],
        Err(mpsc::RecvTimeoutError::Timeout) => {
            eprintln!("Встроенный экран не ответил на запрос WMI");
            vec![]
        }
    };
    let (mut rows, covered) = panel_rows(entries, &all);
    let context = Arc::new(Context {
        req: req.clone(),
        all,
        covered,
        end: deadline.min(Instant::now() + Duration::from_millis(4400)),
    });
    match screens(desktop, Arc::clone(&context)) {
        Ok(data) => rows.extend(data),
        Err(e) if writing || contrast => return Err(e),
        Err(e) => eprintln!("{e}"),
    }
    if contrast {
        if writing && !rows.iter().any(|row| row.0 == req.key && row.2 >= 0) {
            return Err("Монитор отключён или не поддерживает регулировку контрастности".into());
        }
        return Ok(rows);
    }
    if writing {
        if !rows.iter().any(|r| r.0 == req.key && r.2 >= 0) {
            return Err("Монитор отключён или не поддерживает регулировку яркости".into());
        }
    } else {
        fallback(&mut rows, &context.all, &context.covered);
    }
    Ok(rows)
}

fn main() {
    worker(|req| brightness(&req))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn contrast_cannot_write_panel_brightness() {
        let request = Request { action: "contrast-set".into(), key: "panel:internal".into(), value: 30 };
        assert!(brightness(&request).is_err());
    }
    fn screen(port: u8, serial: &str) -> Screen {
        Screen {
            source: format!(r"\\.\DISPLAY{port}"),
            id: format!(r"DISPLAY\DEL1234\{port}"),
            model: "DELL U2723QE".into(),
            serial: Some(serial.into()),
            ..Default::default()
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
        let all = [screen(1, "Ab"), screen(2, "aB")];
        assert_eq!(all[0].key(&all), format!("ddc:{}", all[0].id));
        assert_eq!(all[1].key(&all), format!("ddc:{}", all[1].id));
    }

    #[test]
    fn ambiguous_gdi_clones_do_not_inherit_the_first_unmatched_record() {
        let first = screen(1, "AB");
        let mut second = screen(2, "CD");
        second.source = first.source.clone();
        let unknown = Screen {
            source: first.source.clone(),
            connector: "HDMI",
            internal: true,
            model: "Unmapped".into(),
            ..Default::default()
        };
        for pair in [
            vec![first.clone(), second.clone()],
            vec![second, first.clone()],
        ] {
            let all = merge(vec![unknown.clone()], pair);
            assert_eq!(all.len(), 2);
            assert!(all
                .iter()
                .all(|s| !s.internal && s.connector.is_empty() && s.model == "DELL U2723QE"));
        }
        let known = merge(vec![unknown], vec![first]);
        assert_eq!(known.len(), 1);
        assert_eq!(known[0].connector, "HDMI");
    }

    #[test]
    fn drivers_can_wrap_names_but_model_specific_parentheses_are_kept() {
        let mut panel = screen(1, "AB");
        panel.connector = "HDMI";
        for raw in ["Generic Monitor (G7c)", "Универсальный монитор PnP (G7c)"]
        {
            panel.model = raw.into();
            assert_eq!(panel.label(""), "G7c · HDMI · Экран 1");
        }
        panel.model = "Generic Monitor (Unknown)".into();
        assert_eq!(panel.label("Монитор"), "HDMI · Экран 1");
        assert_eq!(
            panel.label("Generic Monitor (MO34WQC36)"),
            "MO34WQC36 · HDMI · Экран 1"
        );
        assert_eq!(friendly("G7c (HDR)"), "G7c (HDR)");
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
    #[test]
    fn four_desktops_match_current_hardware_and_keep_software_for_virtual() {
        let mut first = screen(2, "A");
        first.model = "MO34WQC36".into();
        first.connector = "DP";
        let mut second = screen(1, "B");
        second.model = "G7c".into();
        second.connector = "HDMI";
        let mut third = screen(3, "C");
        third.model = "Generic PnP Monitor".into();
        third.connector = "HDMI";
        let mut virtual_screen = screen(4, "D");
        virtual_screen.model = r"\\.\DISPLAY4".into();
        virtual_screen.connector = "Виртуальный экран";
        let mut gdi_second = second.clone();
        gdi_second.model = "Универсальный монитор PnP".into();
        let data = merge(
            vec![first.clone(), second.clone()],
            vec![gdi_second, third.clone(), virtual_screen],
        );
        assert_eq!(data.len(), 4);
        let mut rows = vec![];
        for (screen, value) in [(&first, 38), (&second, 30), (&third, 45)] {
            rows.push(Item(
                screen.key(&data),
                screen.label("Монитор"),
                value,
                false,
            ));
        }
        let empty = HashSet::new();
        fallback(&mut rows, &data, &empty);
        assert_eq!(rows.len(), 4);
        assert_eq!(rows[0].1, "MO34WQC36 · DP · Экран 2");
        assert_eq!(rows[1].1, "G7c · HDMI · Экран 1");
        assert_eq!(rows[2].1, "HDMI · Экран 3");
        assert!(rows[3].0.starts_with(r"shade:\\.\DISPLAY4|ddc:"));
        assert!(!rows[3].1.contains("DISPLAY4"));
        let mut missing = vec![];
        fallback(&mut missing, &data, &empty);
        assert_eq!(missing.len(), 4);
        assert!(missing.iter().all(|row| row.0.starts_with("shade:")));
    }
    #[test]
    fn duplicate_wmi_instances_and_disconnected_devices_are_filtered() {
        let mut expected = screen(1, "A");
        expected.internal = true;
        let entries = [
            (format!("{}_0", expected.id), 50),
            (format!("{}_1", expected.id), 90),
            (format!("{}_0", screen(2, "B").id), 25),
        ];
        let all = [expected];
        let (mut items, covered) = panel_rows(entries.into(), &all);
        fallback(&mut items, &all, &covered);
        assert_eq!(items.len(), 1);
        assert_eq!(items[0].0, format!("panel:{}_0", all[0].id));
        assert_eq!(items[0].2, 50);
        let unknown = Screen {
            internal: true,
            source: r"\\.\DISPLAY3".into(),
            ..Default::default()
        };
        let all = [unknown];
        let (mut items, covered) = panel_rows(vec![(r"DISPLAY\ABC\UID32_0".into(), 70)], &all);
        fallback(&mut items, &all, &covered);
        assert_eq!(items.len(), 1);
        assert_eq!(items[0].1, "Встроенный экран 3");
    }
    #[test]
    fn clone_ordinal_or_unambiguous_description_only() {
        let monitor = |id: &str, description: &str| Target {
            id: id.into(),
            interface: String::new(),
            description: description.into(),
        };
        let twins = [
            monitor("A", "Generic PnP Monitor"),
            monitor("B", "Generic PnP Monitor"),
        ];
        assert_eq!(target(&twins, 1, 2, "Generic PnP Monitor").unwrap().id, "B");
        assert!(target(&twins, 0, 1, "Generic PnP Monitor").is_none());
        let pair = [monitor("A", "G7c"), monitor("B", "MO34WQC36")];
        assert_eq!(target(&pair, 0, 2, "MO34WQC36").unwrap().id, "B");
        assert_eq!(
            target(&pair, 0, 2, "Generic Monitor (MO34WQC36)")
                .unwrap()
                .id,
            "B"
        );
        assert!(target(&pair, 0, 2, "changed").is_none());
        let mut all = [screen(1, "A"), screen(2, "B")];
        all[1].source = all[0].source.clone();
        let mut rows = vec![];
        fallback(&mut rows, &all, &HashSet::new());
        assert_eq!(rows.len(), 1);
    }
    #[test]
    fn partial_response_before_a_stalled_clone_is_retained() {
        let (tx, rx) = mpsc::channel();
        tx.send((0, Ok(vec![Item("A".into(), "G7c".into(), 30, false)])))
            .unwrap();
        tx.send((1, Ok(vec![]))).unwrap();
        let rows = gather(rx, 2, Instant::now() + Duration::from_millis(5)).unwrap();
        assert_eq!(rows.len(), 1);
        assert_eq!(rows[0].2, 30);
    }
}
