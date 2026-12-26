use super::*;
use slint::{LogicalSize, PhysicalPosition};
use windows::Win32::{
    Foundation::POINT,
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
        let mut size = LogicalSize::new(372., 55. + count.clamp(1, 5) as f32 * 94.);
        if !GetMonitorInfoW(monitor, &mut info).as_bool() {
            return (PhysicalPosition::new(p.x, p.y), size);
        }
        let r = info.rcWork;
        size.height = size.height.min((r.bottom - r.top - 24) as f32 / scale);
        let left = (r.right - (size.width * scale) as i32 - 12).max(r.left);
        let top = (r.bottom - (size.height * scale) as i32 - 12).max(r.top);
        (PhysicalPosition::new(left, top), size)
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
        self.position();
        self.request(ui, "brightness", Request::default());
        Ok(())
    }
    fn position(&self) {
        let (p, size) = geometry(self.fly.get_screens().row_count());
        self.fly.window().set_size(size);
        self.fly.window().set_position(p);
    }
    pub fn update_panel(&self) {
        let old = self.fly.get_screens();
        let data = self
            .cache
            .get("brightness")
            .into_iter()
            .flatten()
            .map(|d| Device {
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
    pub fn display_command(&mut self, ui: &Hub, key: &str, value: i32) {
        let targets = self
            .cache
            .get("brightness")
            .into_iter()
            .flatten()
            .filter(|d| ui.get_sync() || key == d.0)
            .map(|d| d.0.clone())
            .collect::<Vec<_>>();
        for id in targets {
            let lo = self.pref(&format!("lo/{id}"), 0);
            let hi = self.pref(&format!("hi/{id}"), 100);
            let v = value.clamp(lo.min(hi), lo.max(hi));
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
    }
    pub fn display_settings(&mut self, ui: &Hub, key: &str) -> Status {
        let name = ui
            .get_devices()
            .iter()
            .find(|d| d.key == key)
            .ok_or("Монитор отключён")?
            .title;
        ui.set_display_name(name);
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
        if name.trim().is_empty() {
            self.db
                .0
                .execute("DELETE FROM names WHERE device=?", [&key])
                .map_err(err)?;
        } else {
            self.db
                .0
                .execute(
                    "INSERT OR REPLACE INTO names VALUES(?,?)",
                    [&key, name.trim()],
                )
                .map_err(err)?;
        }
        self.save(&format!("lo/{key}"), ui.get_minimum())?;
        self.save(&format!("hi/{key}"), ui.get_maximum())?;
        self.save("step", ui.get_step())?;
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
