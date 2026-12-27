use super::*;
use slint::{LogicalSize, PhysicalPosition};
use windows::Win32::{
    Foundation::{POINT, RECT},
    Graphics::Gdi::*,
    UI::{HiDpi::*, WindowsAndMessaging::GetCursorPos},
};

fn identity(key:&str)->&str {
    key.strip_prefix("shade:").and_then(|v|v.split_once('|'))
        .and_then(|(_,id)|id.starts_with("ddc:").then_some(id)).unwrap_or(key)
}
fn alias(db:&Store,key:&str)->rusqlite::Result<Option<String>> {
    use rusqlite::OptionalExtension;
    let direct = db.0.query_row(
        "SELECT name FROM names WHERE device IN (?1,?2) ORDER BY device=?1 DESC LIMIT 1",
        [identity(key),key], |r|r.get(0)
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
        |r|r.get(0)
    ).optional()
}
pub fn names(db: &Store, items: &mut [Item]) {
    let mut counts=HashMap::<String,usize>::new();
    let mut ports=Vec::with_capacity(items.len());
    for item in items.iter_mut() {
        let label=item.1.trim_end_matches(" · Затемнение");
        ports.push(label.rfind("Экран ").map(|i| label[i..].to_string()));
        match alias(db,&item.0) {
            Ok(Some(name))=>item.1=name,
            Ok(None)=>{},
            Err(e)=>eprintln!("Имя монитора: {e}"),
        }
        *counts.entry(item.1.trim().to_lowercase()).or_default()+=1;
    }
    // User aliases may be identical, including after a monitor reconnects.
    // Leave the stored alias untouched and disambiguate only the visible rows.
    let mut used=HashSet::new();
    for (i,(item,port)) in items.iter_mut().zip(ports).enumerate() {
        if counts[&item.1.trim().to_lowercase()]>1 {
            let label=port.unwrap_or_else(||format!("Экран {}",i+1));
            item.1.push_str(" · ");
            item.1.push_str(&label);
        }
        if !used.insert(item.1.to_lowercase()) {
            item.1.push_str(&format!(" · {}",i+1));
        }
    }
}
// Keep the panel inside the taskbar monitor's work area at its own DPI.
fn anchored(
    work: RECT,
    cursor: POINT,
    scale: f32,
    count: usize,
    warning: bool,
) -> (PhysicalPosition, LogicalSize) {
    let margin = (12. * scale).round() as i32;
    let width = ((372. * scale).round() as i32)
        .min(work.right - work.left - 2 * margin)
        .max(1);
    let extra=if warning && count>0 {25.} else {0.};
    let height = (((62. + count.clamp(1, 5) as f32 * 94. + extra) * scale).round() as i32)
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

fn retained_anchor(work:RECT,old:RECT,scale:f32)->POINT {
    let mut p=POINT{x:old.left+(old.right-old.left)/2,y:old.top+(old.bottom-old.top)/2};
    let margin=(12.*scale).round() as i32+2;
    if old.top<=work.top+margin {p.y=work.top-1;}
    else if old.bottom>=work.bottom-margin {p.y=work.bottom;}
    else if old.left<=work.left+margin {p.x=work.left-1;}
    else if old.right>=work.right-margin {p.x=work.right;}
    p
}
fn geometry(count: usize, old: Option<RECT>, warning:bool) -> (PhysicalPosition, LogicalSize) {
    unsafe {
        let mut p = POINT::default();
        if let Some(area)=old {
            p.x=area.left+(area.right-area.left)/2;
            p.y=area.top+(area.bottom-area.top)/2;
        }else{let _ = GetCursorPos(&mut p);}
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
        db.0.execute_batch("INSERT INTO names VALUES('shade:old|ddc:3','Запасной');").unwrap();
        assert_eq!(alias(&db,"ddc:3").unwrap().as_deref(),Some("Запасной"));
        assert_eq!(alias(&db,"shade:new|ddc:3").unwrap().as_deref(),Some("Запасной"));
        assert_eq!(alias(&db,"ddc:33").unwrap(),None);
        db.0.execute_batch("INSERT INTO names VALUES('shade:other|ddc:3','Работа');").unwrap();
        assert_eq!(alias(&db,"ddc:3").unwrap(),None);
        assert_eq!(alias(&db,"shade:old|ddc:3").unwrap().as_deref(),Some("Запасной"));
    }
        if let Some(area) = old {
            p = retained_anchor(info.rcWork, area, scale);
        }
        anchored(info.rcWork, p, scale, count,warning)
    }
}
fn pending_level(item:&Item, pending:&VecDeque<Request>)->i32 {
    if item.2<0 || item.0.starts_with("shade:"){return item.2;}
    pending.iter().rev().find(|r|r.action=="set" && r.key==item.0)
        .map_or(item.2,|r|r.value.clamp(0,100))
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
        self.fly.set_warning(false);
        self.update_panel();
        self.fly.show().map_err(err)?;
        chrome::popup(&self.fly, 19);
        self.position(false);
        self.request(ui, "brightness", Request::default());
        Ok(())
    }
    fn position(&self,preserve:bool) {
        let previous=preserve.then(||{
            let pos=self.fly.window().position();
            let size=self.fly.window().size();
            RECT {left:pos.x,top:pos.y,right:pos.x+size.width as i32,bottom:pos.y+size.height as i32}
        });
        let (p, size) = geometry(self.fly.get_screens().row_count(), previous, self.fly.get_warning());
        self.fly.window().set_position(p);
        self.fly.window().set_size(size);
    }
    pub fn panel_warning(&self, warning:bool) {
        if self.fly.get_warning()!=warning {
            self.fly.set_warning(warning);
            if self.fly.window().is_visible() {
                self.position(true);
            }
        }
    }
    pub fn update_panel(&self) {
        let empty=VecDeque::new();
        self.update_panel_pending(self.busy.get("brightness").unwrap_or(&empty));
    }
    pub fn update_panel_pending(&self, pending:&VecDeque<Request>) {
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
                level: pending_level(d,pending),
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
                self.position(true);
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
            let software=id.starts_with("shade:");
            if software {
                if let Err(e)=self.shades.change(&id, v) {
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
        if !ui.get_devices().iter().any(|d| d.key == key) {
            return Err("Монитор отключён".into());
        }
        // Never save an automatically generated EDID/connector label as an
        // alias merely because the user edited the brightness limits.
        let name=alias(&self.db,key).map_err(err)?;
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
    fn pending_wheel_writes_do_not_mutate_hardware_confirmation() {
        let hw=Item("ddc:1".into(),"Экран".into(),24,false);
        let shade=Item("shade:2|gdi".into(),"Другой".into(),65,false);
        let pending=VecDeque::from([
            Request{action:"set".into(),key:hw.0.clone(),value:45},
            Request{action:"set".into(),key:shade.0.clone(),value:67},
            Request{action:"set".into(),key:hw.0.clone(),value:51},
        ]);
        assert_eq!(pending_level(&hw,&pending),51);
        assert_eq!(pending_level(&shade,&pending),65);
        assert_eq!(pending_level(&hw,&VecDeque::new()),24);
        assert_eq!(hw.2,24);
    }
    #[test]
    fn rename_survives_fallback_and_duplicate_aliases_are_distinct() {
        let db=Store::init(rusqlite::Connection::open_in_memory().unwrap()).unwrap();
        db.0.execute_batch("CREATE TABLE names(device TEXT PRIMARY KEY, name TEXT); INSERT INTO names VALUES('ddc:1','Стол'),('ddc:2','Стол');").unwrap();
        let mut items=[
            Item("shade:one|ddc:1".into(),"OLED · Экран 3".into(),51,false),
            Item("ddc:2".into(),"OLED · Экран 1".into(),42,false),
        ];
        names(&db,&mut items);
        assert_eq!(items[0].1,"Стол · Экран 3");
        assert_eq!(items[1].1,"Стол · Экран 1");
        names(&db,&mut items);
        assert_eq!(items[0].1,"Стол · Экран 3");
        assert_eq!(alias(&db,"shade:one|gdi").unwrap(),None);
        assert_eq!(alias(&db,"shade:one|ddc:1").unwrap().as_deref(),Some("Стол"));
    }
    #[test]
    fn popup_remains_at_the_same_taskbar_when_inventory_finishes() {
        let work=RECT{left:-1600,right:0,top:0,bottom:1000};
        for click in [
            POINT { x: -64, y: -10 },
            POINT { x: -66, y: 1100 },
            POINT { x: -1620, y: 500 },
            POINT { x: 12, y: 600 },
        ] {
            let (origin, size) = anchored(work, click, 1.25, 1,false);
            let old = RECT {
                left: origin.x,
                top: origin.y,
                right: origin.x + (size.width * 1.25).round() as i32,
                bottom: origin.y + (size.height * 1.25).round() as i32,
            };
            let after = anchored(work, retained_anchor(work, old, 1.25), 1.25, 4,true);
            let expected = anchored(work, click, 1.25, 4,true);
            assert!((after.0.x - expected.0.x).abs() <= 1 && (after.0.y - expected.0.y).abs() <= 1);
        }
    }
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
            let (origin, size) = anchored(work, cursor, 2., 5,true);
            assert!(origin.x >= work.left && origin.y >= work.top);
            assert!(origin.x + (size.width * 2.).round() as i32 <= work.right);
            assert!(origin.y + (size.height * 2.).round() as i32 <= work.bottom);
        }
    }
}
