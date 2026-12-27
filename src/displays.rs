use super::*;
use slint::{LogicalSize, PhysicalPosition};
use windows::Win32::{
    Foundation::{POINT, RECT},
    Graphics::Gdi::*,
    UI::{HiDpi::*, WindowsAndMessaging::GetCursorPos},
};

pub fn names(db: &Store, items: &mut [Item]) {
    for item in items {
        if let Ok(name) =
            db.0.query_row("SELECT name FROM names WHERE device=?", [&item.0], |r| {
                r.get::<_, String>(0)
            })
        {
            item.1 = name;
        }
    }
}
// Keep the panel inside the taskbar monitor's work area at its own DPI.
fn anchored(
    work: RECT,
    cursor: POINT,
    scale: f32,
    count: usize,
) -> (PhysicalPosition, LogicalSize) {
    let margin = (12. * scale).round() as i32;
    let width = ((372. * scale).round() as i32)
        .min(work.right - work.left - 2 * margin)
        .max(1);
    let height = (((62. + count.clamp(1, 5) as f32 * 94.) * scale).round() as i32)
        .min(work.bottom - work.top - 2 * margin)
        .max(1);
    let x = if cursor.x < work.left {
        work.left + margin
    } else {
        (cursor.x - width / 2)
            .min(work.right - width - margin)
            .max(work.left + margin)
    };
    let y = if cursor.y < work.top {
        work.top + margin
    } else if cursor.x < work.left || cursor.x >= work.right {
        (cursor.y - height / 2)
            .min(work.bottom - height - margin)
            .max(work.top + margin)
    } else {
        work.bottom - height - margin
    };
    (
        PhysicalPosition::new(x, y),
        LogicalSize::new(width as f32 / scale, height as f32 / scale),
    )
}

fn geometry(count: usize) -> (PhysicalPosition, LogicalSize) {
    unsafe {
        let mut p = POINT::default();
        let _ = GetCursorPos(&mut p);
        let monitor = MonitorFromPoint(p, MONITOR_DEFAULTTONEAREST);
        let mut info = MONITORINFO {
            cbSize: std::mem::size_of::<MONITORINFO>() as u32,
            ..Default::default()
        };
        let mut x = 96;
        let mut y = 96;
        let _ = GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, &mut x, &mut y);
        let scale = x.max(48) as f32 / 96.;
        if !GetMonitorInfoW(monitor, &mut info).as_bool() {
            return (
                PhysicalPosition::new(p.x, p.y),
                LogicalSize::new(372., 156.),
            );
        }
        anchored(info.rcWork, p, scale, count)
    }
}
impl State {
    pub fn panel(&mut self, ui: &Hub) -> Status {
        if self.fly.window().is_visible() {
            return self.fly.hide().map_err(err);
        }
        if !self.active("brightness") {
            ui.show().map_err(err)?;
            ui.window().set_minimized(false);
            return Ok(());
        }
        self.fly.set_night(ui.get_dark());
        self.fly.set_sync(ui.get_sync());
        self.fly.set_step(ui.get_step());
        self.fly.set_message("Поиск экранов…".into());
        self.update_panel();
        self.fly.show().map_err(err)?;
        chrome::popup(&self.fly, 19);
        self.position();
        self.request(ui, "brightness", Request::default());
        Ok(())
    }
    fn position(&self) {
        let (p, size) = geometry(self.fly.get_screens().row_count());
        self.fly.window().set_position(p);
        self.fly.window().set_size(size);
    }
    pub fn update_panel(&self) {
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
                level: d.2,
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
                self.position();
            }
        }
    }
    pub fn display_command(&mut self, ui: &Hub, key: &str, value: i32) -> Status {
        if !self
            .cache
            .get("brightness")
            .is_some_and(|rows| rows.iter().any(|r| r.0 == key && r.2 >= 0))
        {
            return Err("Экран ещё не готов, дождитесь окончания поиска.".into());
        }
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
            if id.starts_with("shade:") {
                self.shades.change(&id, v)?;
                if let Some(items) = self.cache.get_mut("brightness") {
                    if let Some(item) = items.iter_mut().find(|item| item.0 == id) {
                        item.2 = v;
                    }
                    if ui.get_page() == "brightness" {
                        rows(ui, items, &self.db, &self.manual);
                    }
                }
                self.update_panel();
                continue;
            }
            // Consecutive wheel events should accumulate while the driver reads
            // back the last write. Only the view advances, not the hardware cache.
            let model = self.fly.get_screens();
            if let Some((i, mut screen)) = model.iter().enumerate().find(|(_, d)| d.key == id) {
                screen.level = v;
                model.set_row_data(i, screen);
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
        }
        Ok(())
    }
    pub fn display_settings(&mut self, ui: &Hub, key: &str) -> Status {
        if !ui.get_devices().iter().any(|d| d.key == key) {
            return Err("Монитор отключён".into());
        }
        // Never save an automatically generated EDID/connector label as an
        // alias merely because the user edited the brightness limits.
        let name: Option<String> = self
            .db
            .0
            .query_row(
                "SELECT (SELECT name FROM names WHERE device=?)",
                [key],
                |r| r.get(0),
            )
            .map_err(err)?;
        ui.set_display_name(name.unwrap_or_default().into());
        ui.set_display_id(key.into());
        ui.set_minimum(self.pref(&format!("lo/{key}"), 0));
        ui.set_maximum(self.pref(&format!("hi/{key}"), 100));
        self.go(ui, "display")
    }
    pub fn apply_display(&mut self, ui: &Hub) -> Status {
        let name = ui.get_display_name();
        let key = ui.get_display_id().to_string();
        if ui.get_minimum() >= ui.get_maximum() {
            return Err("Минимум должен быть ниже максимума".into());
        }
        if name.chars().count() > 64 {
            return Err("До 64 символов в названии".into());
        }
        let tx = self.db.0.transaction().map_err(err)?;
        if name.trim().is_empty() {
            tx.execute("DELETE FROM names WHERE device=?", [&key])
                .map_err(err)?;
        } else {
            tx.execute(
                "INSERT OR REPLACE INTO names VALUES(?,?)",
                [&key, name.trim()],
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
        self.go(ui, "brightness")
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
    fn panel_fits_taskbar_monitor_at_high_dpi() {
        let work = RECT {
            left: -1280,
            right: 0,
            top: 60,
            bottom: 720,
        };
        for cursor in [
            POINT { x: -1250, y: 24 },
            POINT { x: -60, y: 742 },
            POINT { x: -1290, y: 120 },
        ] {
            let (origin, size) = anchored(work, cursor, 2., 5);
            assert!(origin.x >= work.left && origin.y >= work.top);
            assert!(origin.x + (size.width * 2.).round() as i32 <= work.right);
            assert!(origin.y + (size.height * 2.).round() as i32 <= work.bottom);
        }
    }
}
