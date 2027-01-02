use super::*;
use slint::{PhysicalPosition, PhysicalSize};
use windows::Win32::{
    Foundation::{POINT, RECT},
    Graphics::Gdi::*,
    UI::{HiDpi::*, WindowsAndMessaging::GetCursorPos},
};
mod nvidia;

fn identity(key: &str) -> &str {
    key.strip_prefix("shade:")
        .and_then(|v| v.split_once('|'))
        .and_then(|(_, id)| id.starts_with("ddc:").then_some(id))
        .unwrap_or(key)
}
fn alias(db: &Store, key: &str) -> rusqlite::Result<Option<String>> {
    use rusqlite::OptionalExtension;
    let direct =
        db.0.query_row(
            "SELECT name FROM names WHERE device IN (?1,?2) ORDER BY device=?1 DESC LIMIT 1",
            [identity(key), key],
            |r| r.get(0),
        )
        .optional()?;
    if direct.is_some() || !identity(key).starts_with("ddc:") {
        return Ok(direct);
    }
    // Older versions saved a separate alias for a software shade. Only
    // recover it for the exact target and when the saved ports agree.
    db.0.query_row(
        "SELECT min(name) FROM names WHERE device GLOB 'shade:*|ddc:*'
         AND substr(device,instr(device,'|')+1)=?1 HAVING count(DISTINCT name)=1",
        [identity(key)],
        |r| r.get(0),
    )
    .optional()
}
pub fn names(db: &Store, items: &mut [Item]) {
    let mut counts = HashMap::<String, usize>::new();
    let mut ports = Vec::with_capacity(items.len());
    for item in items.iter_mut() {
        let label = item.1.trim_end_matches(" · Затемнение");
        ports.push(label.rfind("Экран ").map(|i| label[i..].to_string()));
        match alias(db, &item.0) {
            Ok(Some(name)) => item.1 = name,
            Ok(None) => {}
            Err(e) => eprintln!("Имя монитора: {e}"),
        }
        *counts.entry(item.1.trim().to_lowercase()).or_default() += 1;
    }
    // User aliases may be identical, including after a monitor reconnects.
    // Leave the stored alias untouched and disambiguate only the visible rows.
    let mut used = HashSet::new();
    for (i, (item, port)) in items.iter_mut().zip(ports).enumerate() {
        if counts[&item.1.trim().to_lowercase()] > 1 {
            let label = port.unwrap_or_else(|| format!("Экран {}", i + 1));
            item.1.push_str(" · ");
            item.1.push_str(&label);
        }
        if !used.insert(item.1.to_lowercase()) {
            item.1.push_str(&format!(" · {}", i + 1));
        }
    }
}
// The zoom preference is independent of the current monitor's system DPI.
// All coordinates saved in settings and supplied by GetCursorPos are physical.
const ZOOM: &str = "brightness.panel.scale";
const LEFT: &str = "brightness.panel.x";
const TOP: &str = "brightness.panel.y";
const WIDTH: f32 = 372.;
const ROW: f32 = 84.;
const SHELL: f32 = 98.;
const WARNING: f32 = 27.;

#[derive(Default)]
pub struct Placement {
    tray: POINT,
    saved: Option<POINT>,
    grab: Option<Grab>,
}

#[derive(Clone, Copy)]
struct Grab {
    start: POINT,
    // Both header dimensions scale with panel width. Don't use the overall
    // height as it changes when the inventory finishes in mid-drag.
    x: f32,
    y: f32,
    moved: bool,
}
impl Grab {
    fn new(start: POINT, pos: PhysicalPosition, width: u32) -> Self {
        let span = width.max(1) as f32;
        Self {
            start,
            x: ((start.x - pos.x) as f32 / span).clamp(0., 1.),
            y: ((start.y - pos.y) as f32 / span).clamp(0., 1.),
            moved: false,
        }
    }

    fn advanced(&mut self, cursor: POINT) -> bool {
        self.moved |= cursor.x.abs_diff(self.start.x) >= 3 || cursor.y.abs_diff(self.start.y) >= 3;
        self.moved
    }
}

#[derive(Clone, Copy)]
enum Anchor {
    Tray(POINT),
    Manual(POINT),
    Drag(POINT, Grab),
}

struct Frame {
    pos: PhysicalPosition,
    size: PhysicalSize,
    factor: f32,
}

fn zoom(value: i32) -> i32 {
    (value.clamp(75, 175) + 12) / 25 * 25
}

fn saved(x: i32, y: i32) -> Option<POINT> {
    ((-100_000..=100_000).contains(&x) && (-100_000..=100_000).contains(&y))
        .then_some(POINT { x, y })
}

fn save_position(db: &Store, point: POINT) -> Status {
    db.0.execute(
        "INSERT OR REPLACE INTO settings(id,value) VALUES(?1,?2),(?3,?4)",
        rusqlite::params![LEFT, point.x, TOP, point.y],
    )
    .map_err(err)?;
    Ok(())
}

fn forget_position(db: &Store) -> Status {
    db.0.execute(
        "DELETE FROM settings WHERE id IN (?1,?2,?3)",
        [LEFT, TOP, ZOOM],
    )
    .map_err(err)?;
    Ok(())
}

fn cursor() -> Option<POINT> {
    let mut point = POINT::default();
    unsafe { GetCursorPos(&mut point).ok()? };
    Some(point)
}

fn monitor(point: POINT) -> Option<(MONITORINFO, f32)> {
    let mut info = MONITORINFO {
        cbSize: std::mem::size_of::<MONITORINFO>() as u32,
        ..Default::default()
    };
    unsafe {
        let screen = MonitorFromPoint(point, MONITOR_DEFAULTTONEAREST);
        if !GetMonitorInfoW(screen, &mut info).as_bool()
            || info.rcWork.left >= info.rcWork.right
            || info.rcWork.top >= info.rcWork.bottom
        {
            return None;
        }
        let (mut x, mut y) = (96, 96);
        let dpi = match GetDpiForMonitor(screen, MDT_EFFECTIVE_DPI, &mut x, &mut y) {
            Ok(()) => x.clamp(48, 768) as f32 / 96.,
            Err(_) => 1.,
        };
        Some((info, dpi))
    }
}

fn contains(area: RECT, p: POINT) -> bool {
    p.x >= area.left && p.x < area.right && p.y >= area.top && p.y < area.bottom
}

impl Placement {
    fn destination(&self) -> Option<(RECT, f32, Anchor)> {
        if let Some(p) = self.saved {
            if let Some((info, dpi)) = monitor(p) {
                if contains(info.rcMonitor, p) {
                    return Some((info.rcWork, dpi, Anchor::Manual(p)));
                }
            }
        }
        // A disconnected display must not strand the controls or erase the
        // saved position. Restore that position when the display returns.
        let (info, dpi) = monitor(self.tray)?;
        Some((info.rcWork, dpi, Anchor::Tray(self.tray)))
    }
}

fn geometry(
    work: RECT,
    anchor: Anchor,
    dpi: f32,
    percent: i32,
    count: usize,
    warning: bool,
) -> Frame {
    let work_width = (work.right - work.left).max(1);
    let work_height = (work.bottom - work.top).max(1);
    let margin = ((12. * dpi).round() as i32).min((work_width.min(work_height) - 1) / 4);
    let available_w = work_width - 2 * margin;
    let available_h = work_height - 2 * margin;
    let shell = SHELL + if warning && count != 0 { WARNING } else { 0. };
    // Always keep both toolbars and at least one full row. More monitors
    // scroll, rather than pushing the bottom actions under the taskbar.
    let factor = (zoom(percent) as f32 / 100.)
        .min(available_w as f32 / (WIDTH * dpi))
        .min(available_h as f32 / ((shell + ROW) * dpi));
    let px = factor * dpi;
    let width = ((WIDTH * px).round() as i32).clamp(1, available_w);
    let rows = count.clamp(1, 5) as f32;
    let height = (((shell + ROW * rows) * px).ceil() as i32).clamp(1, available_h);
    let left = work.left + margin;
    let top = work.top + margin;
    let right = work.right - width - margin;
    let bottom = work.bottom - height - margin;
    let (x, y) = match anchor {
        Anchor::Tray(p) if p.y < work.top => (p.x - width / 2, top),
        Anchor::Tray(p) if p.x < work.left => (left, p.y - height / 2),
        Anchor::Tray(p) if p.x >= work.right => (right, p.y - height / 2),
        Anchor::Tray(p) => (p.x - width / 2, bottom),
        Anchor::Manual(p) => (p.x, p.y),
        Anchor::Drag(p, grab) => (
            p.x - (grab.x * width as f32).round() as i32,
            p.y - (grab.y * width as f32).round() as i32,
        ),
    };
    Frame {
        pos: PhysicalPosition::new(x.clamp(left, right), y.clamp(top, bottom)),
        size: PhysicalSize::new(width as u32, height as u32),
        factor,
    }
}

pub(super) fn pending_level(item: &Item, pending: &VecDeque<Request>) -> i32 {
    if item.2 < 0 || item.0.starts_with("shade:") {
        return item.2;
    }
    pending
        .iter()
        .rev()
        .find(|r| r.action == "set" && r.key == item.0)
        .map_or(item.2, |r| r.value.clamp(0, 100))
}
impl State {
    pub fn panel(&mut self, ui: &Hub) -> Status {
        if self.fly.window().is_visible() {
            self.panel_layout.grab = None;
            return self.fly.hide().map_err(err);
        }
        if !self.active("brightness") {
            ui.show().map_err(err)?;
            ui.window().set_minimized(false);
            return Ok(());
        }
        self.panel_layout = Placement {
            tray: platform::tray_center().or_else(cursor).unwrap_or_default(),
            saved: saved(self.pref(LEFT, i32::MIN), self.pref(TOP, i32::MIN)),
            grab: None,
        };
        self.fly.set_panel_zoom(zoom(self.pref(ZOOM, 100)));
        self.fly.set_night(ui.get_dark());
        self.fly.set_mint(ui.get_mint());
        self.fly.set_matrix(ui.get_matrix());
        self.fly.set_sync(ui.get_sync());
        self.fly.set_step(ui.get_step());
        if self.display_refresh.scan_on_open(std::time::Instant::now()) {
            self.fly.set_message("Поиск экранов…".into());
            self.fly.set_warning(false);
        }
        self.update_panel();
        self.refresh_panel();
        self.fly.show().map_err(err)?;
        chrome::popup(&self.fly, 19);
        self.refresh_panel();
        self.refresh_displays_on_open(ui);
        Ok(())
    }

    fn arrange_panel(&self, work: RECT, dpi: f32, anchor: Anchor) -> PhysicalPosition {
        let f = geometry(
            work,
            anchor,
            dpi,
            self.fly.get_panel_zoom(),
            self.fly.get_screens().row_count(),
            self.fly.get_warning(),
        );
        let window = self.fly.window();
        if self.fly.get_factor() != f.factor {
            self.fly.set_factor(f.factor);
        }
        if window.position() != f.pos {
            window.set_position(f.pos);
        }
        // Use the DPI of the destination monitor, not the previous winit
        // scale factor while Windows is still processing WM_DPICHANGED.
        if window.size() != f.size {
            window.set_size(f.size);
        }
        f.pos
    }

    pub fn refresh_panel(&self) {
        if self.panel_layout.grab.is_none() {
            if let Some((work, dpi, anchor)) = self.panel_layout.destination() {
                self.arrange_panel(work, dpi, anchor);
            }
        }
    }

    pub fn adjust_panel(&mut self, direction: i32) -> Status {
        self.panel_layout.grab = None;
        let percent = if direction == 0 {
            forget_position(&self.db)?;
            self.panel_layout.saved = None;
            if let Some(point) = platform::tray_center() {
                self.panel_layout.tray = point;
            }
            100
        } else {
            let percent = zoom(self.fly.get_panel_zoom() + direction.signum() * 25);
            self.save(ZOOM, percent)?;
            percent
        };
        self.fly.set_panel_zoom(percent);
        self.refresh_panel();
        Ok(())
    }

    pub fn drag_panel(&mut self, phase: i32) -> Status {
        if phase == 3 || !self.fly.window().is_visible() {
            self.panel_layout.grab = None;
            if self.fly.window().is_visible() {
                self.refresh_panel();
            }
            return Ok(());
        }
        let Some(point) = cursor() else {
            self.panel_layout.grab = None;
            self.refresh_panel();
            return Ok(());
        };
        if phase == 0 {
            let w = self.fly.window();
            self.panel_layout.grab = Some(Grab::new(point, w.position(), w.size().width));
            return Ok(());
        }
        let Some(mut grab) = self.panel_layout.grab.take() else {
            return Ok(());
        };
        let moved = grab.advanced(point);
        if phase == 1 {
            self.panel_layout.grab = Some(grab);
        }
        if moved {
            if let Some((info, dpi)) = monitor(point) {
                let pos = self.arrange_panel(info.rcWork, dpi, Anchor::Drag(point, grab));
                if phase == 2 {
                    let target = POINT { x: pos.x, y: pos.y };
                    self.panel_layout.saved = Some(target);
                    save_position(&self.db, target)?;
                }
            }
        }
        if phase == 2 {
            self.refresh_panel();
        }
        Ok(())
    }

    pub fn panel_warning(&self, warning: bool) {
        if self.fly.get_warning() != warning {
            self.fly.set_warning(warning);
            if self.fly.window().is_visible() {
                self.refresh_panel();
            }
        }
    }
    pub fn update_panel(&self) {
        let empty = VecDeque::new();
        self.update_panel_pending(self.busy.get("brightness").unwrap_or(&empty));
    }
    pub fn update_panel_pending(&self, pending: &VecDeque<Request>) {
        let old = self.fly.get_screens();
        let data = self
            .cache
            .get("brightness")
            .into_iter()
            .flatten()
            .map(|d| Device {
                manual: false,
                key: d.0.as_str().into(),
                title: d.1.as_str().into(),
                level: pending_level(d, pending),
                ..Default::default()
            })
            .collect::<Vec<_>>();
        if old.row_count() == data.len() {
            for (i, d) in data.into_iter().enumerate() {
                if old.row_data(i).as_ref() != Some(&d) {
                    old.set_row_data(i, d);
                }
            }
        } else {
            self.fly.set_screens(Rc::new(VecModel::from(data)).into());
            if self.fly.window().is_visible() {
                self.refresh_panel();
            }
        }
    }
    pub fn display_command(&mut self, ui: &Hub, key: &str, value: i32) -> Status {
        let result = self.apply_level(ui, key, value);
        // The tray, settings and dashboard all change the same screen levels.
        // A synchronized write can succeed for only a subset of monitors.
        self.quick_screens(ui);
        result
    }
    fn apply_level(&mut self, ui: &Hub, key: &str, value: i32) -> Status {
        if !self
            .cache
            .get("brightness")
            .is_some_and(|rows| rows.iter().any(|r| r.0 == key && r.2 >= 0))
        {
            return Err("Экран ещё не готов, дождитесь окончания поиска.".into());
        }
        self.panel_warning(false);
        let targets = self
            .cache
            .get("brightness")
            .into_iter()
            .flatten()
            .filter(|d| d.2 >= 0 && (ui.get_sync() || key == d.0))
            .map(|d| d.0.clone())
            .collect::<Vec<_>>();
        for id in targets {
            let lo = self.pref(&format!("lo/{id}"), 0);
            let hi = self.pref(&format!("hi/{id}"), 100);
            let v = value.clamp(lo.min(hi), lo.max(hi)).clamp(0, 100);
            let software = id.starts_with("shade:");
            if software {
                if let Err(e) = self.shades.change(&id, v) {
                    self.panel_warning(true);
                    return Err(e);
                }
                if let Some(items) = self.cache.get_mut("brightness") {
                    if let Some(item) = items.iter_mut().find(|item| item.0 == id) {
                        item.2 = v;
                    }
                    if ui.get_page() == "brightness" {
                        rows(ui, items, &self.db, &self.manual);
                    }
                }
            }
            // Consecutive wheel events should accumulate while the driver reads
            // back the last write. Only the view advances, not the hardware cache.
            if ui.get_page() == "brightness" {
                let current = ui.get_devices();
                if let Some((i, mut screen)) = current.iter().enumerate().find(|(_, d)| d.key == id)
                {
                    screen.level = v;
                    current.set_row_data(i, screen);
                }
            }
            let model = self.fly.get_screens();
            if let Some((i, mut screen)) = model.iter().enumerate().find(|(_, d)| d.key == id) {
                screen.level = v;
                model.set_row_data(i, screen);
            }
            if software {
                continue;
            }
            self.request(
                ui,
                "brightness",
                Request {
                    action: "set".into(),
                    key: id,
                    value: v,
                },
            );
            if !self.busy.contains_key("brightness") {
                self.panel_warning(true);
                self.update_panel();
            }
        }
        Ok(())
    }
    pub fn display_settings(&mut self, ui: &Hub, key: &str) -> Status {
        if !ui.get_quick_brightness().iter().any(|d| d.key == key)
            && !ui.get_display_tiles().iter().any(|tile| tile.key==key) {
            return Err("Монитор отключён".into());
        }
        // Never save an automatically generated EDID/connector label as an
        // alias merely because the user edited the brightness limits.
        let name = alias(&self.db, key).map_err(err)?;
        ui.set_display_name(name.unwrap_or_default().into());
        ui.set_display_id(key.into());
        let source = ui
            .get_display_tiles()
            .iter()
            .find(|tile| tile.key == key)
            .map(|tile| tile.source)
            .unwrap_or_default();
        display_options(ui,&source);
        ui.set_display_source(source);

        ui.set_minimum(self.pref(&format!("lo/{key}"), 0));
        ui.set_maximum(self.pref(&format!("hi/{key}"), 100));
        ui.set_display_contrast(-1);
        if key.starts_with("ddc:") {
            self.request(ui, "brightness", Request { action: "contrast-read".into(), key: key.to_owned(), ..Default::default() });
        }
        ui.set_display_edit_open(true);
        Ok(())
    }
    pub fn apply_display(&mut self, ui: &Hub) -> Status {
        let name = ui.get_display_name();
        let key = ui.get_display_id().to_string();
        if ui.get_minimum() >= ui.get_maximum() {
            return Err("Минимум должен быть ниже максимума".into());
        }
        if name.chars().count() > 64 || name.chars().any(char::is_control) {
            return Err("Введите до 64 знаков в одну строку.".into());
        }
        let tx = self.db.0.transaction().map_err(err)?;
        tx.execute(
            "DELETE FROM names WHERE device IN (?1,?2) OR
             (device GLOB 'shade:*|ddc:*' AND substr(device,instr(device,'|')+1)=?1)",
            [identity(&key), &key],
        )
        .map_err(err)?;
        if !name.trim().is_empty() {
            tx.execute(
                "INSERT OR REPLACE INTO names VALUES(?,?)",
                [identity(&key), name.trim()],
            )
            .map_err(err)?;
        }
        for (setting, value) in [
            (format!("lo/{key}"), ui.get_minimum()),
            (format!("hi/{key}"), ui.get_maximum()),
            ("step".to_string(), ui.get_step()),
        ] {
            tx.execute(
                "INSERT OR REPLACE INTO settings VALUES(?,?)",
                rusqlite::params![setting, value],
            )
            .map_err(err)?;
        }
        tx.commit().map_err(err)?;
        self.fly.set_step(ui.get_step());
        ui.set_display_edit_open(false);
        self.request(ui,"brightness",Request::default());
        Ok(())
    }
}
pub fn connect(ui: &Hub, panel: &BrightPanel) {
    use slint::winit_030::{winit::event::WindowEvent, EventResult, WinitWindowAccessor};
    let popup = panel.as_weak();
    panel.window().on_winit_window_event(move |_, event| {
        let dismiss = match event {
            WindowEvent::Focused(false) => true,
            WindowEvent::KeyboardInput { event, .. } => {
                event.state.is_pressed()
                    && event.logical_key == slint::winit_030::winit::keyboard::NamedKey::Escape
            }
            _ => false,
        };
        if dismiss {
            let _ = popup.upgrade_in_event_loop(|p| p.invoke_close_panel());
        }
        EventResult::Propagate
    });
    let weak = ui.as_weak();
    panel.on_drag(move |phase| {
        if let Some(ui) = weak.upgrade() {
            ui.invoke_action("panel-drag".into(), "".into(), phase)
        }
    });
    let weak = ui.as_weak();
    panel.on_adjust(move |direction| {
        if let Some(ui) = weak.upgrade() {
            ui.invoke_action("panel-scale".into(), "".into(), direction)
        }
    });
    let weak = ui.as_weak();
    panel.on_change(move |id, v| {
        if let Some(ui) = weak.upgrade() {
            ui.invoke_action("screen".into(), id, v)
        }
    });
    let weak = ui.as_weak();
    panel.on_toggle_sync(move || {
        if let Some(ui) = weak.upgrade() {
            ui.invoke_action("sync".into(), "".into(), 0)
        }
    });
    let weak = panel.as_weak();
    panel.on_close_panel(move || {
        if let Some(p) = weak.upgrade() {
            let _ = p.hide();
        }
    });
    let weak = ui.as_weak();
    let popup = panel.as_weak();
    panel.on_open_app(move || {
        if let Some(ui) = weak.upgrade() {
            if let Some(p) = popup.upgrade() {
                let _ = p.hide();
            }
            let _ = ui.show();
            ui.window().set_minimized(false);
            ui.invoke_nav("brightness".into());
        }
    });
}

fn display_number(source: &str) -> i32 {
    source
        .to_ascii_uppercase()
        .strip_prefix(r"\\.\DISPLAY")
        .and_then(|n| n.parse().ok())
        .unwrap_or_default()
}

fn label_number(label: &str) -> i32 {
    let lowercase = label.to_lowercase();
    lowercase
        .rsplit_once("экран ")
        .and_then(|(_, tail)| {
            tail.split(|c: char| !c.is_ascii_digit())
                .next()?
                .parse()
                .ok()
        })
        .unwrap_or_default()
}

pub fn topology(ui: &Hub, items: &[Item]) {
    let screens = shade::desktop();
    let left = screens
        .iter()
        .map(|(_, r)| r.left)
        .min()
        .unwrap_or_default();
    let top = screens.iter().map(|(_, r)| r.top).min().unwrap_or_default();
    let mut tiles: Vec<_> = screens
        .iter()
        .map(|(source, r)| {
            let number = display_number(source);
            let key = items
                .iter()
                .find(|row| {
                    row.0
                        .strip_prefix("shade:")
                        .and_then(|s| s.split_once('|'))
                        .is_some_and(|(name, _)| name.eq_ignore_ascii_case(source))
                })
                .or_else(|| {
                    if number > 0 {
                        items.iter().find(|row| label_number(&row.1) == number)
                    } else {
                        None
                    }
                });
            DisplayTile {
                key: key.map_or_else(Default::default, |item| item.0.as_str().into()),
                source: source.as_str().into(),
                number,
                left: r.left - left,
                top: r.top - top,
                width: r.right - r.left,
                height: r.bottom - r.top,
            }
        })
        .collect();
    tiles.sort_by_key(|t| t.number);
    ui.set_desktop_width(tiles.iter().map(|t| t.left + t.width).max().unwrap_or(1));
    ui.set_desktop_height(tiles.iter().map(|t| t.top + t.height).max().unwrap_or(1));
    if !ui.get_display_tiles().iter().eq(tiles.iter().cloned()) {
        ui.set_display_tiles(Rc::new(VecModel::from(tiles)).into());
    }
}

fn display_modes(source: &str) -> Vec<DEVMODEW> {
    use windows::core::HSTRING;
    if !shade::desktop().iter().any(|(id, _)| id == source) {
        return Vec::new();
    }
    let source = HSTRING::from(source);
    let mut modes = Vec::new();
    for index in 0..2048 {
        let mut mode = DEVMODEW {
            dmSize: std::mem::size_of::<DEVMODEW>() as u16,
            ..Default::default()
        };
        if !unsafe { EnumDisplaySettingsW(&source, ENUM_DISPLAY_SETTINGS_MODE(index), &mut mode) }
            .as_bool()
        {
            break;
        }
        let fields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_BITSPERPEL | DM_DISPLAYFREQUENCY;
        if mode.dmFields.contains(fields)
            && mode.dmPelsWidth >= 640
            && mode.dmPelsHeight >= 480
            && mode.dmDisplayFrequency > 1
            && mode.dmBitsPerPel >= 16
        {
            mode.dmFields = fields;
            modes.push(mode);
        }
    }
    modes.sort_by_key(mode_key);
    modes.dedup_by_key(|m| mode_key(m));
    modes
}

fn mode_key(mode: &DEVMODEW) -> (u32, u32, u32, u32) {
    (
        mode.dmPelsWidth,
        mode.dmPelsHeight,
        mode.dmDisplayFrequency,
        mode.dmBitsPerPel,
    )
}

fn mode_label(mode: &DEVMODEW) -> String {
    let (w, h, hz, bpp) = mode_key(mode);
    format!("{w} × {h} · {hz} Гц · {bpp} бит/пиксель")
}

fn current_mode(source: &str) -> Option<DEVMODEW> {
    let mut mode=DEVMODEW{dmSize:std::mem::size_of::<DEVMODEW>() as u16,..Default::default()};
    let name=windows::core::HSTRING::from(source);
    unsafe { EnumDisplaySettingsW(&name,ENUM_CURRENT_SETTINGS,&mut mode) }.as_bool().then_some(mode)
}

fn resolution(mode: &DEVMODEW) -> String {
    format!("{} × {}",mode.dmPelsWidth,mode.dmPelsHeight)
}

fn refresh(mode: &DEVMODEW) -> String {
    format!("{} Гц",mode.dmDisplayFrequency)
}

fn display_options(ui: &Hub,source: &str) {
    let current=current_mode(source);
    let mut resolutions=Vec::new();
    let mut rates=Vec::new();
    for mode in display_modes(source) {
        let label=resolution(&mode);
        if !resolutions.contains(&label) {resolutions.push(label);}
        if current.as_ref().is_some_and(|c|c.dmPelsWidth==mode.dmPelsWidth && c.dmPelsHeight==mode.dmPelsHeight) {
            let rate=refresh(&mode);
            if !rates.contains(&rate) {rates.push(rate);}
        }
    }
    let list=|values: Vec<String>|Rc::new(VecModel::from(values.into_iter().map(slint::SharedString::from).collect::<Vec<_>>())).into();
    ui.set_display_modes(list(resolutions));
    ui.set_display_refresh(list(rates));
    ui.set_current_resolution(current.as_ref().map(resolution).unwrap_or_else(||"Недоступно".into()).into());
    ui.set_current_refresh(current.as_ref().map(refresh).unwrap_or_else(||"Недоступно".into()).into());
    ui.set_display_signal(signal_depth(source).into());
    ui.set_display_depths(list(nvidia::choices(source).into_iter().map(|bits|format!("{bits} бит/канал")).collect()));
}

fn signal_depth(source: &str) -> String {
    let mut depths = hub::display_paths::active()
        .iter()
        .filter(|p| hub::display_paths::source(p).is_some_and(|id| id.eq_ignore_ascii_case(source)))
        .filter_map(hub::display_paths::signal_depth)
        .collect::<Vec<_>>();
    depths.sort_unstable();
    depths.dedup();
    if depths.is_empty() {
        return "Глубина выходного сигнала · нет данных от Windows".into();
    }
    let values = depths
        .iter()
        .map(u32::to_string)
        .collect::<Vec<_>>()
        .join(" / ");
    format!("Глубина выходного сигнала · {values} бит на канал")
}

pub struct ModeChange {
    change: DisplayChange,
    started: std::time::Instant,
}
enum DisplayChange {
    Resolution(ResolutionChange),
    Color(nvidia::ColorChange),
}
struct ResolutionChange {
    source: String,
    original: DEVMODEW,
    new: DEVMODEW,
    pending: bool,
}
impl ModeChange {
    pub fn remaining(&self) -> i32 {
        15i32.saturating_sub(self.started.elapsed().as_secs().min(15) as i32)
    }
}
impl Drop for ResolutionChange {
    fn drop(&mut self) {
        if self.pending {
            if let Err(e) = set_mode(&self.source, &self.original, CDS_TYPE(0)) {
                eprintln!("Не удалось вернуть режим монитора: {e}");
            }
        }
    }
}

fn set_mode(source: &str, mode: &DEVMODEW, flags: CDS_TYPE) -> Status {
    let name = windows::core::HSTRING::from(source);
    let result = unsafe { ChangeDisplaySettingsExW(&name, Some(mode), None, flags, None) };
    if result == DISP_CHANGE_SUCCESSFUL {
        Ok(())
    } else {
        Err(format!("Windows отклонила видеорежим ({})", result.0))
    }
}

impl State {
    pub(super) fn select_display_mode(&mut self,ui: &Hub,label: &str,change_resolution: bool) -> Status {
        let source=ui.get_display_source();
        let current=current_mode(&source).ok_or("Текущий режим недоступен")?;
        let next=display_modes(&source).into_iter().filter(|mode| {
            if change_resolution { resolution(mode)==label }
            else {mode.dmPelsWidth==current.dmPelsWidth && mode.dmPelsHeight==current.dmPelsHeight && refresh(mode)==label}
        }).min_by_key(|mode| (mode.dmBitsPerPel!=current.dmBitsPerPel,mode.dmDisplayFrequency.abs_diff(current.dmDisplayFrequency)))
           .ok_or("Режим недоступен")?;
        if mode_key(&next)==mode_key(&current) {return Ok(());}
        self.test_display_mode(ui,&mode_label(&next))
    }

    pub(super) fn move_display(&mut self,ui: &Hub,position: &str,dy: i32) -> Status {
        if self.display_mode.is_some(){return Err("Завершите проверку режима.".into());}
        let (source,dx)=position.split_once('|').ok_or("Недопустимое положение монитора")?;
        let dx=dx.parse::<i32>().map_err(err)?;
        if dx.unsigned_abs()>32000 || dy.unsigned_abs()>32000 {return Err("Недопустимое положение монитора".into());}
        let screens=shade::desktop();
        let (_,rect)=screens.iter().find(|(name,_)|name==source).ok_or("Монитор отключён")?;
        if rect.left==0 && rect.top==0 {return Err("Перетащите дополнительный монитор относительно основного.".into());}
        let mut original=current_mode(source).ok_or("Текущая конфигурация недоступна")?;
        original.dmFields=DM_POSITION;
        let mut new=original;
        let width=rect.right-rect.left;
        let height=rect.bottom-rect.top;
        let x=rect.left+dx;
        let y=rect.top+dy;
        let others:Vec<_>=screens.iter().filter(|(name,_)|name!=source).map(|(_,bounds)|*bounds).collect();
        let positions=others.iter().flat_map(|b| {
            let near_y=y.clamp(b.top-height+1,b.bottom-1);
            let near_x=x.clamp(b.left-width+1,b.right-1);
            [(b.left-width,near_y),(b.right,near_y),(near_x,b.top-height),(near_x,b.bottom)]
        });
        let (x,y)=positions.filter(|&(left,top)|!others.iter().any(|b|
            left<b.right && left+width>b.left && top<b.bottom && top+height>b.top))
            .min_by_key(|&(left,top)|left.abs_diff(x)+top.abs_diff(y))
            .ok_or("Не удалось расположить монитор рядом с остальными")?;
        new.Anonymous1.Anonymous2.dmPosition=windows::Win32::Foundation::POINTL{x,y};
        set_mode(source,&new,CDS_TEST)?;
        set_mode(source,&new,CDS_TYPE(0))?;
        self.display_mode=Some(ModeChange{change:DisplayChange::Resolution(ResolutionChange{
            source:source.to_owned(),original,new,pending:true}),started:std::time::Instant::now()});
        topology(ui,self.cache.get("brightness").map_or(&[],Vec::as_slice));
        ui.set_display_seconds(15);
        Ok(())
    }

    pub(super) fn test_display_mode(&mut self, ui: &Hub, label: &str) -> Status {
        if !ui.get_display_edit_open() || self.display_mode.is_some() {
            return Err("Сначала завершите предыдущую проверку.".into());
        }
        let source = ui.get_display_source().to_string();
        let new = display_modes(&source)
            .into_iter()
            .find(|mode| mode_label(mode) == label)
            .ok_or("Режим недоступен")?;
        let name = windows::core::HSTRING::from(source.as_str());
        let mut original = DEVMODEW {
            dmSize: std::mem::size_of::<DEVMODEW>() as u16,
            ..Default::default()
        };
        if !unsafe { EnumDisplaySettingsW(&name, ENUM_CURRENT_SETTINGS, &mut original) }.as_bool() {
            return Err("Не удалось прочитать текущий режим.".into());
        }
        original.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_BITSPERPEL | DM_DISPLAYFREQUENCY;
        set_mode(&source, &new, CDS_TEST)?;
        set_mode(&source, &new, CDS_TYPE(0))?;
        self.display_mode = Some(ModeChange {
            change: DisplayChange::Resolution(ResolutionChange {
                source,
                original,
                new,
                pending: true,
            }),
            started: std::time::Instant::now(),
        });
        ui.set_display_seconds(15);
        Ok(())
    }

    pub(super) fn test_display_depth(&mut self, ui: &Hub, label: &str) -> Status {
        if !ui.get_display_edit_open() || self.display_mode.is_some() {
            return Err("Сначала завершите предыдущую проверку.".into());
        }
        let bits = label
            .strip_suffix(" бит/канал")
            .and_then(|v| v.parse().ok())
            .ok_or("Недоступная глубина цвета")?;
        let color = nvidia::ColorChange::start(&ui.get_display_source(), bits)?;
        self.display_mode = Some(ModeChange {
            change: DisplayChange::Color(color),
            started: std::time::Instant::now(),
        });
        ui.set_display_seconds(15);
        Ok(())
    }

    pub(super) fn end_display_mode(&mut self, ui: &Hub, keep: bool) -> Status {
        let Some(mode) = self.display_mode.take() else {
            return Ok(());
        };
        ui.set_display_seconds(0);
        let keep = keep && mode.remaining() > 0;
        match mode.change {
            DisplayChange::Resolution(mut change) => {
                if keep {
                    set_mode(&change.source, &change.new, CDS_UPDATEREGISTRY)?;
                } else {
                    set_mode(&change.source, &change.original, CDS_TYPE(0))?;
                }
                change.pending = false;
            }
            DisplayChange::Color(change) => change.finish(keep)?,
        }
        topology(ui,self.cache.get("brightness").map_or(&[],Vec::as_slice));
        if ui.get_display_edit_open() { display_options(ui,&ui.get_display_source()); }
        self.request(ui,"brightness",Request::default());
        Ok(())
    }
}

// Enumerate independently of the DDC/WMI worker, including when it times out.
pub fn inventory(_ui: &Hub) -> Vec<Item> {
    shade::desktop()
        .into_iter()
        .enumerate()
        .map(|(i, (name, rect))| {
            let port = name
                .strip_prefix(r"\\.\DISPLAY")
                .and_then(|s| s.parse().ok())
                .unwrap_or(i + 1);
            Item(
                format!("shade:{name}|gdi"),
                format!(
                    "Экран {port} · {} × {}",
                    rect.right - rect.left,
                    rect.bottom - rect.top
                ),
                -1,
                false,
            )
        })
        .collect()
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn pending_wheel_writes_do_not_mutate_hardware_confirmation() {
        let hw = Item("ddc:1".into(), "Экран".into(), 24, false);
        let shade = Item("shade:2|gdi".into(), "Другой".into(), 65, false);
        let pending = VecDeque::from([
            Request {
                action: "set".into(),
                key: hw.0.clone(),
                value: 45,
            },
            Request {
                action: "set".into(),
                key: shade.0.clone(),
                value: 67,
            },
            Request {
                action: "set".into(),
                key: hw.0.clone(),
                value: 51,
            },
        ]);
        assert_eq!(pending_level(&hw, &pending), 51);
        assert_eq!(pending_level(&shade, &pending), 65);
        assert_eq!(pending_level(&hw, &VecDeque::new()), 24);
        assert_eq!(hw.2, 24);
    }
    #[test]
    fn rename_survives_fallback_and_duplicate_aliases_are_distinct() {
        let db = Store::init(rusqlite::Connection::open_in_memory().unwrap()).unwrap();
        db.0.execute_batch("CREATE TABLE names(device TEXT PRIMARY KEY, name TEXT); INSERT INTO names VALUES('ddc:1','Стол'),('ddc:2','Стол');").unwrap();
        let mut items = [
            Item("shade:one|ddc:1".into(), "OLED · Экран 3".into(), 51, false),
            Item("ddc:2".into(), "OLED · Экран 1".into(), 42, false),
        ];
        names(&db, &mut items);
        assert_eq!(items[0].1, "Стол · Экран 3");
        assert_eq!(items[1].1, "Стол · Экран 1");
        names(&db, &mut items);
        assert_eq!(items[0].1, "Стол · Экран 3");
        assert_eq!(alias(&db, "shade:one|gdi").unwrap(), None);
        assert_eq!(
            alias(&db, "shade:one|ddc:1").unwrap().as_deref(),
            Some("Стол")
        );
        db.0.execute_batch("INSERT INTO names VALUES('shade:old|ddc:3','Запасной');")
            .unwrap();
        assert_eq!(alias(&db, "ddc:3").unwrap().as_deref(), Some("Запасной"));
        assert_eq!(
            alias(&db, "shade:new|ddc:3").unwrap().as_deref(),
            Some("Запасной")
        );
        assert_eq!(alias(&db, "ddc:33").unwrap(), None);
        db.0.execute_batch("INSERT INTO names VALUES('shade:other|ddc:3','Работа');")
            .unwrap();
        assert_eq!(alias(&db, "ddc:3").unwrap(), None);
        assert_eq!(
            alias(&db, "shade:old|ddc:3").unwrap().as_deref(),
            Some("Запасной")
        );
    }

    #[test]
    fn popup_remains_at_the_same_taskbar_when_inventory_finishes() {
        let work = RECT {
            left: -1600,
            right: 0,
            top: 0,
            bottom: 1000,
        };
        for click in [
            POINT { x: -64, y: -10 },
            POINT { x: -66, y: 1100 },
            POINT { x: -1620, y: 500 },
            POINT { x: 12, y: 600 },
        ] {
            let before = geometry(work, Anchor::Tray(click), 1.25, 100, 1, false);
            let after = geometry(work, Anchor::Tray(click), 1.25, 100, 4, true);
            assert!(after.size.height > before.size.height);
            assert_eq!(before.pos.x, after.pos.x);
            if click.y < work.top {
                assert_eq!(before.pos.y, after.pos.y);
            } else if click.y >= work.bottom {
                assert_eq!(
                    before.pos.y + before.size.height as i32,
                    after.pos.y + after.size.height as i32,
                );
            } else {
                let center = after.pos.y + after.size.height as i32 / 2;
                assert!((center - click.y).abs() <= 1);
            }
        }
    }

    #[test]
    fn panel_fits_taskbar_monitor_at_high_dpi() {
        for work in [
            RECT {
                left: -1280,
                right: 0,
                top: 60,
                bottom: 720,
            },
            RECT {
                left: 1920,
                right: 2880,
                top: -640,
                bottom: -40,
            },
            RECT {
                left: 0,
                right: 3840,
                top: 0,
                bottom: 2120,
            },
        ] {
            for dpi in [1., 1.25, 1.5, 2., 3.] {
                for percent in [75, 100, 125, 150, 175] {
                    for count in [0, 1, 3, 5, 8] {
                        for warning in [false, true] {
                            for anchor in [
                                Anchor::Manual(POINT {
                                    x: work.right - 1,
                                    y: work.bottom - 1,
                                }),
                                Anchor::Tray(POINT {
                                    x: work.left - 10,
                                    y: work.top + 10,
                                }),
                                Anchor::Tray(POINT {
                                    x: work.right - 10,
                                    y: work.bottom + 5,
                                }),
                            ] {
                                let f = geometry(work, anchor, dpi, percent, count, warning);
                                assert!(f.pos.x >= work.left && f.pos.y >= work.top);
                                assert!(f.pos.x + f.size.width as i32 <= work.right);
                                assert!(f.pos.y + f.size.height as i32 <= work.bottom);
                                assert!(f.factor > 0. && f.factor <= percent as f32 / 100.);
                                let min =
                                    SHELL + ROW + if count > 0 && warning { WARNING } else { 0. };
                                assert!(f.size.height as f32 + 1. >= min * f.factor * dpi);
                            }
                        }
                    }
                }
            }
        }
    }

    #[test]
    fn drag_keeps_the_grab_point_across_dpi_and_inventory_changes() {
        let work = RECT {
            left: -1600,
            right: 0,
            top: 0,
            bottom: 1600,
        };
        let mut grab = Grab::new(
            POINT { x: 170, y: 120 },
            PhysicalPosition::new(100, 100),
            372,
        );
        assert!(!grab.advanced(POINT { x: 171, y: 118 }));
        let cursor = POINT { x: -800, y: 130 };
        assert!(grab.advanced(cursor));
        let f = geometry(work, Anchor::Drag(cursor, grab), 2., 100, 1, false);
        assert_eq!(f.pos, PhysicalPosition::new(-940, 90));
        let at = POINT {
            x: f.pos.x,
            y: f.pos.y,
        };
        let after = geometry(work, Anchor::Manual(at), 2., 100, 4, true);
        assert_eq!(f.pos, after.pos);
        assert!(contains(work, at));
        assert!(!contains(
            RECT {
                left: 0,
                right: 1920,
                top: 0,
                bottom: 1000
            },
            at
        ));
        assert!(!contains(work, POINT { x: 0, y: 400 }));
    }

    #[test]
    fn panel_settings_are_paired_bounded_and_reset_together() {
        let db = Store::init(rusqlite::Connection::open_in_memory().unwrap()).unwrap();
        db.0.execute_batch(
            "CREATE TABLE settings(id TEXT PRIMARY KEY,value INTEGER NOT NULL);
             INSERT INTO settings VALUES ('sync',1),('brightness.panel.scale',175);",
        )
        .unwrap();
        assert_eq!(
            [60, 75, 87, 100, 139, 175, 300].map(zoom),
            [75, 75, 75, 100, 150, 175, 175]
        );
        assert!(saved(i32::MIN, 30).is_none());
        assert!(saved(-300, i32::MAX).is_none());
        save_position(&db, POINT { x: -920, y: 50 }).unwrap();
        let read = |key: &str| {
            db.0.query_row("SELECT value FROM settings WHERE id=?", [key], |r| {
                r.get::<_, i32>(0)
            })
            .ok()
        };
        assert_eq!(read(LEFT), Some(-920));
        assert_eq!(read(TOP), Some(50));
        assert_eq!(read(ZOOM), Some(175));
        forget_position(&db).unwrap();
        assert_eq!((read(LEFT), read(TOP), read(ZOOM)), (None, None, None));
        assert_eq!(read("sync"), Some(1));
    }
}
