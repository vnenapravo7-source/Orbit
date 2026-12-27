use super::packages;
use hub::core::{Item, Store};
use rusqlite::{params, Connection, OpenFlags, OptionalExtension};
use slint::{
    winit_030::{
        winit::{
            platform::windows::WindowExtWindows,
            raw_window_handle::{HasWindowHandle, RawWindowHandle},
        },
        WinitWindowAccessor,
    },
    ComponentHandle, LogicalSize, ModelRc, PhysicalPosition, VecModel,
};
use std::{
    cell::{Cell, RefCell},
    rc::Rc,
};
use windows::Win32::{
    Foundation::{HWND, POINT},
    Graphics::Gdi::*,
    UI::WindowsAndMessaging::GetCursorPos,
};

slint::slint! {export {ChargeWindow, ChargeEditor, Meter} from "src/battery_widget.slint";}

const ENABLED: &str = "battery.widget";
const LEFT: &str = "battery.widget.x";
const TOP: &str = "battery.widget.y";
const PAGE: usize = 4;
fn get(db: &Connection, id: &str) -> Option<i32> {
    db.query_row("SELECT value FROM settings WHERE id=?", [id], |row| {
        row.get(0)
    })
    .optional()
    .unwrap_or_else(|e| {
        eprintln!("Настройки заряда: {e}");
        None
    })
}
fn set(db: &Connection, id: &str, value: i32) -> rusqlite::Result<()> {
    db.execute(
        "INSERT OR REPLACE INTO settings(id,value) VALUES(?,?)",
        params![id, value],
    )?;
    Ok(())
}
fn alias(db: &Connection, id: &str) -> rusqlite::Result<Option<String>> {
    db.query_row("SELECT name FROM names WHERE device=?", [id], |row| {
        row.get(0)
    })
    .optional()
}
fn suffix(name: &str) -> &str {
    [" · опрос ", " · было ", " · не поддерживается"]
        .iter()
        .filter_map(|s| name.rfind(s))
        .max()
        .map_or("", |i| &name[i..])
}
pub fn names(db: &Store, items: &mut [Item]) {
    for Item(id, title, _, _) in items {
        match alias(&db.0, id) {
            Ok(Some(label)) => *title = format!("{label}{}", suffix(title)),
            Ok(None) => {}
            Err(e) => eprintln!("Название устройства: {e}"),
        }
    }
}
fn history(id: &str) -> rusqlite::Result<Vec<i32>> {
    let path = packages::root().join("battery-history.sqlite");
    if !path.exists() {
        return Ok(vec![]);
    }
    let db = Connection::open_with_flags(path, OpenFlags::SQLITE_OPEN_READ_ONLY)?;
    db.busy_timeout(std::time::Duration::from_millis(100))?;
    let mut stmt=db.prepare("SELECT unixepoch()/3600 - hour,level FROM charge_hour WHERE id=? AND hour BETWEEN unixepoch()/3600-23 AND unixepoch()/3600")?;
    let mut rows = stmt.query([id])?;
    let mut bars = vec![-1; 24];
    while let Some(row) = rows.next()? {
        let age: usize = row.get(0)?;
        let level: i32 = row.get(1)?;
        if age < 24 && (0..=100).contains(&level) {
            bars[23 - age] = level
        }
    }
    if bars.iter().all(|n| *n < 0) {
        bars.clear()
    }
    Ok(bars)
}
fn model<T: Clone + 'static>(values: Vec<T>) -> ModelRc<T> {
    Rc::new(VecModel::from(values)).into()
}

fn rounded(ui: &ChargeWindow) {
    let scale = ui.window().scale_factor();
    let size = ui.window().size();
    ui.window().with_winit_window(|w| {
        w.set_skip_taskbar(true);
        if let Ok(handle) = w.window_handle() {
            if let RawWindowHandle::Win32(raw) = handle.as_raw() {
                let diameter = (32. * scale).round() as i32;
                unsafe {
                    let region = CreateRoundRectRgn(
                        0,
                        0,
                        size.width as i32 + 1,
                        size.height as i32 + 1,
                        diameter,
                        diameter,
                    );
                    // Windows owns the region after successful SetWindowRgn.
                    if !region.is_invalid()
                        && SetWindowRgn(HWND(raw.hwnd.get() as _), Some(region), true) == 0
                    {
                        let _ = DeleteObject(region.into());
                    }
                }
            }
        }
    });
}
fn clamp(pos: PhysicalPosition, ui: &ChargeWindow) -> PhysicalPosition {
    let mut info = MONITORINFO {
        cbSize: std::mem::size_of::<MONITORINFO>() as u32,
        ..Default::default()
    };
    unsafe {
        let h = MonitorFromPoint(POINT { x: pos.x, y: pos.y }, MONITOR_DEFAULTTONEAREST);
        if !GetMonitorInfoW(h, &mut info).as_bool() {
            return pos;
        }
    }
    let area = info.rcWork;
    let size = ui.window().size();
    PhysicalPosition::new(
        pos.x.min(area.right - size.width as i32).max(area.left),
        pos.y.min(area.bottom - size.height as i32).max(area.top),
    )
}

struct Content {
    db: Connection,
    items: RefCell<Vec<Item>>,
    start: Cell<usize>,
}
impl Content {
    fn render(&self, window: &ChargeWindow) {
        let data = self.items.borrow();
        let available = data
            .iter()
            .filter(|d| get(&self.db, &format!("battery.hide/{}", d.0)) != Some(1))
            .collect::<Vec<_>>();
        let offset = self.start.get().min(available.len().saturating_sub(PAGE));
        self.start.set(offset);
        let meters = available
            .into_iter()
            .skip(offset)
            .take(PAGE)
            .map(|d| Meter {
                key: d.0.as_str().into(),
                title: d.1.as_str().into(),
                level: d.2,
            })
            .collect::<Vec<_>>();
        let width = (meters.len().max(1) * 120) as f32;
        window.set_meters(model(meters));
        window.window().set_size(LogicalSize::new(width, 50.));
    }
    fn edit(&self, editor: &ChargeEditor, item: &Item) -> Result<(), String> {
        let name = alias(&self.db, &item.0)
            .map_err(|e| e.to_string())?
            .unwrap_or_default();
        editor.set_device(item.1.as_str().into());
        editor.set_alias(name.into());
        editor.set_included(get(&self.db, &format!("battery.hide/{}", item.0)) != Some(1));
        match history(&item.0) {
            Ok(samples) => {
                editor.set_samples(model(samples));
                editor.set_message("Последнее значение за каждый час. Справа — текущий час. Очистите название для сброса.".into());
            }
            Err(e) => {
                eprintln!("История заряда: {e}");
                editor.set_samples(model(vec![]));
                editor.set_message("История пока недоступна.".into());
            }
        }
        editor.show().map_err(|e| e.to_string())
    }
    fn save(&self, id: &str, name: &str, show: bool) -> Result<(), String> {
        let name = name.trim();
        if name.chars().count() > 64 || name.chars().any(char::is_control) {
            return Err("Введите до 64 знаков в одну строку.".into());
        }
        let tx = self.db.unchecked_transaction().map_err(|e| e.to_string())?;
        if name.is_empty() {
            tx.execute("DELETE FROM names WHERE device=?", [id])
        } else {
            tx.execute(
                "INSERT OR REPLACE INTO names(device,name) VALUES(?,?)",
                [id, name],
            )
        }
        .map_err(|e| e.to_string())?;
        set(&tx, &format!("battery.hide/{id}"), (!show) as i32).map_err(|e| e.to_string())?;
        tx.commit().map_err(|e| e.to_string())
    }
}

pub struct Widget {
    ui: ChargeWindow,
    editor: ChargeEditor,
    data: Rc<Content>,
    editing: Rc<RefCell<String>>,
}
impl Widget {
    pub fn new(db: &Store) -> Result<Self, String> {
        let ui = ChargeWindow::new().map_err(|e| e.to_string())?;
        let editor = ChargeEditor::new().map_err(|e| e.to_string())?;
        let store = Connection::open_with_flags(
            db.0.path().ok_or("Недоступны настройки")?,
            OpenFlags::SQLITE_OPEN_READ_WRITE,
        )
        .map_err(|e| e.to_string())?;
        store
            .busy_timeout(std::time::Duration::from_millis(250))
            .map_err(|e| e.to_string())?;
        let data = Rc::new(Content {
            db: store,
            items: RefCell::new(vec![]),
            start: Cell::new(0),
        });
        let editing = Rc::new(RefCell::new(String::new()));
        let weak = ui.as_weak();
        let content = data.clone();
        let origin = Cell::new(None::<(PhysicalPosition, POINT)>);
        ui.on_drag(move |phase| {
            let Some(w) = weak.upgrade() else { return };
            let mut point = POINT::default();
            if unsafe { GetCursorPos(&mut point) }.is_err() {
                return;
            }
            if phase == 0 {
                origin.set(Some((w.window().position(), point)));
                return;
            }
            if let Some((pos, start)) = origin.get() {
                let next = clamp(
                    PhysicalPosition::new(pos.x + point.x - start.x, pos.y + point.y - start.y),
                    &w,
                );
                w.window().set_position(next);
                if phase == 2 {
                    origin.set(None);
                    rounded(&w);
                    if let Err(e) =
                        set(&content.db, LEFT, next.x).and_then(|_| set(&content.db, TOP, next.y))
                    {
                        eprintln!("Положение виджета: {e}")
                    }
                }
            }
        });
        let weak = ui.as_weak();
        let content = data.clone();
        ui.on_cycle(move |amount| {
            if let Some(w) = weak.upgrade() {
                content
                    .start
                    .set(content.start.get().saturating_add_signed(amount as isize));
                content.render(&w);
            }
        });
        let weak = editor.as_weak();
        let content = data.clone();
        let target = editing.clone();
        ui.on_edit(move |id| {
            if let Some(editor) = weak.upgrade() {
                if let Some(item) = content.items.borrow().iter().find(|r| r.0 == id.as_str()) {
                    *target.borrow_mut() = item.0.clone();
                    if let Err(e) = content.edit(&editor, item) {
                        eprintln!("Параметры устройства: {e}")
                    }
                }
            }
        });
        let weak = editor.as_weak();
        let window = ui.as_weak();
        let content = data.clone();
        let target = editing.clone();
        editor.on_save(move || {
            if let Some(ed) = weak.upgrade() {
                let id = target.borrow();
                let title = ed.get_alias();
                match content.save(&id, title.as_str(), ed.get_included()) {
                    Ok(()) => {
                        if let Some(w) = window.upgrade() {
                            if let Some(item) = content
                                .items
                                .borrow_mut()
                                .iter_mut()
                                .find(|item| item.0 == *id)
                            {
                                if !title.trim().is_empty() {
                                    item.1 = format!("{}{}", title.trim(), suffix(&item.1));
                                }
                            }
                            content.render(&w);
                            rounded(&w);
                        }
                        let _ = ed.hide();
                    }
                    Err(e) => ed.set_message(e.into()),
                }
            }
        });
        let weak = editor.as_weak();
        editor.on_cancel(move || {
            if let Some(ed) = weak.upgrade() {
                let _ = ed.hide();
            }
        });
        let content = data.clone();
        ui.window().on_close_requested(move || {
            if let Err(e) = set(&content.db, ENABLED, 0) {
                eprintln!("Скрытие виджета: {e}")
            }
            slint::CloseRequestResponse::HideWindow
        });
        Ok(Self {
            ui,
            editor,
            data,
            editing,
        })
    }
    pub fn update(&self, db: &Store, items: &[Item]) {
        *self.data.items.borrow_mut() = items.to_vec();
        if get(&db.0, ENABLED) != Some(1) {
            self.hide();
            return;
        }
        self.data.render(&self.ui);
        if !self.ui.window().is_visible() {
            if let Err(e) = self.ui.show() {
                eprintln!("Виджет заряда: {e}");
                return;
            }
            let pos = PhysicalPosition::new(
                get(&db.0, LEFT).unwrap_or(48),
                get(&db.0, TOP).unwrap_or(64),
            );
            self.ui.window().set_position(clamp(pos, &self.ui));
        }
        rounded(&self.ui);
    }
    pub fn toggle(&self, db: &Store) -> Result<bool, String> {
        let on = get(&db.0, ENABLED) != Some(1);
        set(&db.0, ENABLED, on as i32).map_err(|e| e.to_string())?;
        let items = self.data.items.borrow().clone();
        self.update(db, &items);
        Ok(on)
    }
    pub fn hide(&self) {
        let _ = self.ui.hide();
    }
    pub fn rename(&self, _db: &Store, item: &Item) -> Result<(), String> {
        *self.editing.borrow_mut() = item.0.clone();
        self.data.edit(&self.editor, item)
    }
}

impl Drop for Widget {
    fn drop(&mut self) {
        let _ = self.ui.hide();
        let _ = self.editor.hide();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn aliases_are_per_device_and_preserve_freshness() {
        let db = Store::init(Connection::open_in_memory().unwrap()).unwrap();
        db.0.execute_batch("CREATE TABLE names(device TEXT PRIMARY KEY, name TEXT); INSERT INTO names VALUES('hid:a','Работа');").unwrap();
        let mut rows = vec![
            Item(
                "hid:a".into(),
                "Old · было 28% (22.01 10:30)".into(),
                -1,
                false,
            ),
            Item("hid:b".into(), "Другой".into(), 80, false),
        ];
        names(&db, &mut rows);
        assert_eq!(rows[0].1, "Работа · было 28% (22.01 10:30)");
        assert_eq!(rows[0].2, -1);
        assert_eq!(rows[1].1, "Другой");
        let mut reconnected = [Item("hid:a".into(), "New · опрос 10:31".into(), 70, false)];
        names(&db, &mut reconnected);
        assert_eq!(reconnected[0].1, "Работа · опрос 10:31");
    }
    #[test]
    fn settings_can_be_reset() {
        let db = Connection::open_in_memory().unwrap();
        db.execute_batch("CREATE TABLE settings(id TEXT PRIMARY KEY,value INTEGER); CREATE TABLE names(device TEXT PRIMARY KEY,name TEXT);").unwrap();
        let content = Content {
            db,
            items: RefCell::new(vec![]),
            start: Cell::new(0),
        };
        content.save("hid:a", " Устройство ", false).unwrap();
        assert_eq!(get(&content.db, "battery.hide/hid:a"), Some(1));
        assert_eq!(
            alias(&content.db, "hid:a").unwrap().as_deref(),
            Some("Устройство")
        );
        assert!(content.save("hid:a", "x\ny", true).is_err());
        assert_eq!(get(&content.db, "battery.hide/hid:a"), Some(1));
        content.save("hid:a", "", true).unwrap();
        assert_eq!(get(&content.db, "battery.hide/hid:a"), Some(0));
        assert!(alias(&content.db, "hid:a").unwrap().is_none());
    }
}
