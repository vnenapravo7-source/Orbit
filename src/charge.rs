use hub::core::{Item, Output, Store};
use rusqlite::{params, Connection, OpenFlags, OptionalExtension};
use slint::{ComponentHandle, LogicalSize, ModelRc, PhysicalPosition, VecModel};
use std::{
    borrow::Cow,
    cell::{Cell, RefCell},
    rc::Rc,
};
use windows::Win32::{
    Foundation::POINT,
    Graphics::Gdi::*,
    UI::{
        HiDpi::{GetDpiForMonitor, MDT_EFFECTIVE_DPI},
        WindowsAndMessaging::GetCursorPos,
    },
};

slint::slint! {export {ChargeWindow, ChargeEditor, Meter} from "src/battery_widget.slint";}

#[path = "bin/battery/identity.rs"]
mod identity;

const ENABLED: &str = "battery.widget";
const LEFT: &str = "battery.widget.x";
const TOP: &str = "battery.widget.y";
const PAGE: usize = 4;
const CELL_WIDTH: f32 = 67.;
const ARROW_WIDTH: f32 = 19.;
// A failed worker is different from a successful empty scan. Keep only a
// single previous reading in the hub's existing in-memory cache, mark it
// explicitly as stale, and never feed it into a low-battery alarm.
pub fn recover(result: Output, previous: Option<&[Item]>) -> Output {
    result.or_else(|reason| {
        let last = previous
            .into_iter()
            .flatten()
            .filter(|d| (0..=100).contains(&d.2))
            .map(|d| Item(d.0.clone(), format!("{} · было {}%", d.1, d.2), -1, false))
            .collect::<Vec<_>>();
        if last.is_empty() {
            Err(reason)
        } else {
            Ok(last)
        }
    })
}

fn layout(total: usize, logical_width: f32, factor: f32) -> (usize, f32) {
    let available = logical_width / factor;
    if total <= PAGE && total as f32 * CELL_WIDTH <= available {
        return (total, CELL_WIDTH * total as f32 * factor);
    }
    let page = (((available - ARROW_WIDTH) / CELL_WIDTH).floor() as usize)
        .clamp(1, PAGE)
        .min(total);
    let arrow = if total > page { ARROW_WIDTH } else { 0. };
    (page, (CELL_WIDTH * page as f32 + arrow) * factor)
}
fn work_width(pos: PhysicalPosition) -> f32 {
    let mut info = MONITORINFO {
        cbSize: std::mem::size_of::<MONITORINFO>() as u32,
        ..Default::default()
    };
    let (mut x, mut y) = (96, 96);
    unsafe {
        let monitor = MonitorFromPoint(POINT { x: pos.x, y: pos.y }, MONITOR_DEFAULTTONEAREST);
        if !GetMonitorInfoW(monitor, &mut info).as_bool() {
            return f32::INFINITY;
        }
        let _ = GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, &mut x, &mut y);
    }
    (info.rcWork.right - info.rcWork.left) as f32 * 96. / x.max(48) as f32
}
fn cycle(start: usize, limit: usize, amount: i32) -> usize {
    if limit == 0 {
        return 0;
    }
    let old = start.min(limit);
    if amount < 0 {
        if old == 0 {
            limit
        } else {
            old - 1
        }
    } else if amount > 0 {
        (old + 1) % (limit + 1)
    } else {
        old
    }
}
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
// A paired device may be enumerated as a different Windows Bluetooth
// service after reconnecting. Preserve its existing profile only when
// there is a single unambiguous remote address. Never copy a profile
// from a similar name, a shared receiver or a partial ID.
fn profile<'a>(db: &Connection, id: &'a str) -> Cow<'a, str> {
    let Some(address) = identity::address(id) else {
        return Cow::Borrowed(id);
    };
    let lookup = || -> rusqlite::Result<Option<String>> {
        let mut statement = db.prepare_cached(
            "SELECT device FROM names WHERE device LIKE 'BTH%' AND device LIKE ?1
             UNION SELECT substr(id,14) FROM settings
             WHERE (id LIKE 'battery.icon/BTH%' OR id LIKE 'battery.hide/BTH%') AND id LIKE ?1",
        )?;
        let mut saved = None;
        for key in
            statement.query_map([format!("%{address:012X}%")], |row| row.get::<_, String>(0))?
        {
            let key = key?;
            if identity::address(&key) == Some(address) {
                if key == id || saved.is_some() {
                    return Ok(None);
                }
                saved = Some(key);
            }
        }
        Ok(saved)
    };
    match lookup() {
        Ok(Some(key)) => Cow::Owned(key),
        Ok(None) => Cow::Borrowed(id),
        Err(e) => {
            eprintln!("Профиль Bluetooth: {e}");
            Cow::Borrowed(id)
        }
    }
}
fn alias(db: &Connection, id: &str) -> rusqlite::Result<Option<String>> {
    db.query_row(
        "SELECT name FROM names WHERE device=?",
        [profile(db, id).as_ref()],
        |row| row.get(0),
    )
    .optional()
}
fn suffix(name: &str) -> &str {
    [" · опрос ", " · было ", " · не поддерживается"]
        .iter()
        .filter_map(|s| name.rfind(s))
        .max()
        .map_or("", |i| &name[i..])
}
pub fn title(db: &Connection, id: &str, name: &str) -> String {
    match alias(db, id) {
        Ok(Some(label)) => format!("{label}{}", suffix(name)),
        Ok(None) => name.to_owned(),
        Err(e) => {
            eprintln!("Название устройства: {e}");
            name.to_owned()
        }
    }
}
pub fn icon(db: &Connection, id: &str) -> i32 {
    get(db, &format!("battery.icon/{}", profile(db, id)))
        .unwrap_or_default()
        .clamp(0, 4)
}
pub fn included(db: &Connection, id: &str) -> bool {
    get(db, &format!("battery.hide/{}", profile(db, id))) != Some(1)
}
pub fn enabled(db: &Store) -> bool {
    get(&db.0, ENABLED) == Some(1)
}
pub fn names(db: &Store, items: &mut [Item]) {
    for Item(id, name, _, _) in items {
        *name = title(&db.0, id, name);
    }
}
fn model<T: Clone + 'static>(values: Vec<T>) -> ModelRc<T> {
    Rc::new(VecModel::from(values)).into()
}

fn rounded(ui: &ChargeWindow) {
    super::chrome::popup(ui, (9. * ui.get_factor()).round() as usize);
}
fn clamp(pos: PhysicalPosition, ui: &ChargeWindow) -> PhysicalPosition {
    fit(pos, ui.window().size(), false)
}
fn fit(pos: PhysicalPosition, size: slint::PhysicalSize, popup: bool) -> PhysicalPosition {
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
    let pos = if popup {
        let y = if pos.y + size.height as i32 + 36 > area.bottom {
            pos.y - size.height as i32 - 32
        } else {
            pos.y + 36
        };
        PhysicalPosition::new(pos.x - size.width as i32 / 2, y)
    } else {
        pos
    };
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
    fn render(&self, window: &ChargeWindow) -> bool {
        let data = self.items.borrow();
        let available = data
            .iter()
            .filter(|d| included(&self.db, &d.0))
            .collect::<Vec<_>>();
        if available.is_empty() {
            self.start.set(0);
            window.set_last_start(0);
            window.set_meters(model(Vec::new()));
            if let Err(e) = window.hide() {
                eprintln!("Скрытие пустого виджета: {e}");
            }
            return false;
        }
        let scale = get(&self.db, "battery.scale").unwrap_or(100).clamp(75, 200) as f32 / 100.;
        let pos = if window.window().is_visible() {
            window.window().position()
        } else {
            PhysicalPosition::new(
                get(&self.db, LEFT).unwrap_or(48),
                get(&self.db, TOP).unwrap_or(64),
            )
        };
        let (page, width) = layout(available.len(), work_width(pos), scale);
        let last = available.len().saturating_sub(page);
        let offset = self.start.get().min(last);
        self.start.set(offset);
        window.set_last_start(last as i32);
        let meters = available
            .into_iter()
            .skip(offset)
            .take(page)
            .map(|d| Meter {
                key: d.0.as_str().into(),
                title: title(&self.db, &d.0, &d.1).into(),
                level: d.2,
                icon: icon(&self.db, &d.0),
            })
            .collect::<Vec<_>>();
        window.set_factor(scale);
        window.set_night(get(&self.db, "dark") == Some(1));
        window.set_mint(get(&self.db, "mint") == Some(1));
        window.set_meters(model(meters));
        window
            .window()
            .set_size(LogicalSize::new(width, 26. * scale));
        true
    }
    fn edit(&self, editor: &ChargeEditor, item: &Item) -> Result<(), String> {
        let name = alias(&self.db, &item.0)
            .map_err(|e| e.to_string())?
            .unwrap_or_default();
        editor.set_night(get(&self.db, "dark") == Some(1));
        editor.set_mint(get(&self.db, "mint") == Some(1));
        editor.set_device(if editor.get_icons() {
            title(&self.db, &item.0, &item.1).into()
        } else {
            item.1.as_str().into()
        });
        editor.set_alias(name.into());
        editor.set_included(included(&self.db, &item.0));
        editor.set_symbol(icon(&self.db, &item.0));
        editor.set_message("".into());
        editor.show().map_err(|e| e.to_string())?;
        super::chrome::popup(editor, 18);
        let mut p = POINT::default();
        if unsafe { GetCursorPos(&mut p) }.is_ok() {
            let pointer = PhysicalPosition::new(p.x, p.y);
            let weak = editor.as_weak();
            editor
                .window()
                .set_position(fit(pointer, editor.window().size(), true));
            slint::Timer::single_shot(std::time::Duration::from_millis(32), move || {
                if let Some(editor) = weak.upgrade() {
                    editor
                        .window()
                        .set_position(fit(pointer, editor.window().size(), true));
                }
            });
        }
        Ok(())
    }
    fn save(&self, id: &str, name: &str, show: bool, icon: i32) -> Result<(), String> {
        let name = name.trim();
        if name.chars().count() > 64 || name.chars().any(char::is_control) {
            return Err("Введите до 64 знаков в одну строку.".into());
        }
        let tx = self.db.unchecked_transaction().map_err(|e| e.to_string())?;
        let stored = profile(&tx, id);
        let id = stored.as_ref();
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
        set(&tx, &format!("battery.icon/{id}"), icon.clamp(0, 4)).map_err(|e| e.to_string())?;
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
    pub fn new(db: &Store, on_change: impl Fn() + 'static) -> Result<Self, String> {
        let notify = Rc::new(on_change);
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
                    content.render(&w);
                    let next = clamp(next, &w);
                    w.window().set_position(next);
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
                content.start.set(cycle(
                    content.start.get(),
                    w.get_last_start().max(0) as usize,
                    amount,
                ));
                content.render(&w);
            }
        });
        let weak = editor.as_weak();
        let content = data.clone();
        let target = editing.clone();
        ui.on_edit(move |id| {
            if let Some(editor) = weak.upgrade() {
                if let Some(item) = content.items.borrow().iter().find(|r| r.0 == id.as_str()) {
                    editor.set_icons(true);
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
        let changed = notify.clone();
        editor.on_save(move || {
            if let Some(ed) = weak.upgrade() {
                let id = target.borrow();
                let title = ed.get_alias();
                match content.save(&id, title.as_str(), ed.get_included(), ed.get_symbol()) {
                    Ok(()) => {
                        if let Some(w) = window.upgrade() {
                            if w.window().is_visible() && content.render(&w) {
                                rounded(&w);
                            }
                        }
                        changed();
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
        {
            use slint::winit_030::{
                winit::{event::WindowEvent, keyboard::NamedKey},
                EventResult, WinitWindowAccessor,
            };
            let weak = editor.as_weak();
            editor.window().on_winit_window_event(move |_, event| {
                if let WindowEvent::KeyboardInput { event, .. } = event {
                    if event.state.is_pressed() && event.logical_key == NamedKey::Escape {
                        let _ = weak.upgrade_in_event_loop(|ed| ed.invoke_cancel());
                    }
                }
                EventResult::Propagate
            });
        }
        let content = data.clone();
        ui.window().on_close_requested(move || {
            if let Err(e) = set(&content.db, ENABLED, 0) {
                eprintln!("Скрытие виджета: {e}")
            }
            notify();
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
        if items.is_empty() {
            self.hide();
            return;
        }
        if self.data.start.get() > 0 {
            let current = self.data.items.borrow();
            let shown = |item: &&Item| included(&self.data.db, &item.0);
            if let Some(first) = current.iter().filter(shown).nth(self.data.start.get()) {
                if let Some(index) = items.iter().filter(shown).position(|d| d.0 == first.0) {
                    self.data.start.set(index);
                }
            }
        }
        *self.data.items.borrow_mut() = items.to_vec();
        if self.editor.window().is_visible() && !items.iter().any(|d| d.0 == *self.editing.borrow())
        {
            let _ = self.editor.hide();
        }
        // A live theme change must not discard the editor's draft.
        if self.editor.window().is_visible() {
            self.editor.set_night(get(&db.0, "dark") == Some(1));
            self.editor.set_mint(get(&db.0, "mint") == Some(1));
        }
        if !enabled(db) {
            let _ = self.ui.hide();
            return;
        }
        if !self.data.render(&self.ui) {
            return;
        }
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
        } else {
            let pos = self.ui.window().position();
            let safe = clamp(pos, &self.ui);
            if safe != pos {
                self.ui.window().set_position(safe);
            }
        }
        rounded(&self.ui);
    }
    pub fn toggle(&self, db: &Store) -> Result<bool, String> {
        let on = !enabled(db);
        set(&db.0, ENABLED, on as i32).map_err(|e| e.to_string())?;
        let items = self.data.items.borrow().clone();
        self.update(db, &items);
        Ok(on)
    }
    pub fn hide(&self) {
        self.data.items.borrow_mut().clear();
        self.data.start.set(0);
        self.ui.set_last_start(0);
        self.ui.set_meters(model(Vec::new()));
        let _ = self.editor.hide();
        let _ = self.ui.hide();
    }
    pub fn rename(&self, _db: &Store, item: &Item, icons: bool) -> Result<(), String> {
        *self.editing.borrow_mut() = item.0.clone();
        self.editor.set_icons(icons);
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
    fn one_failed_scan_keeps_only_a_previous_numeric_measurement() {
        let old = vec![
            Item("a".into(), "Клавиатура".into(), 0, false),
            Item("b".into(), "Мышь".into(), -2, false),
        ];
        assert!(recover(Ok(vec![]), Some(&old)).unwrap().is_empty());
        let once = recover(Err("Время ожидания".into()), Some(&old)).unwrap();
        assert_eq!(once.len(), 1);
        assert_eq!((once[0].2, &*once[0].1), (-1, "Клавиатура · было 0%"));
        assert!(recover(Err("Время ожидания".into()), Some(&once)).is_err());
        assert!(recover(Err("Время ожидания".into()), None).is_err());
        let new = vec![Item("c".into(), "Контроллер".into(), 70, false)];
        let update = recover(Ok(new), Some(&old)).unwrap();
        assert_eq!((&*update[0].0, update[0].2), ("c", 70));
        assert_eq!(update.len(), 1);
    }
    #[test]
    fn widget_paging_and_scale_leave_every_meter_reachable() {
        for width in [320., 480., 1366.] {
            for factor in [0.75, 1., 1.5, 2.] {
                for count in 1..=16 {
                    let (page, used) = layout(count, width, factor);
                    assert!((1..=PAGE).contains(&page) && page <= count && used <= width);
                    let last = count - page;
                    assert_eq!(cycle(last, last, 1), 0);
                    assert_eq!(cycle(0, last, -1), last);
                    for i in 0..last {
                        assert_eq!(cycle(i, last, 1), i + 1);
                        assert_eq!(cycle(i + 1, last, -1), i);
                    }
                }
            }
        }
        assert_eq!(layout(2, 1920., 1.), (2, 134.));
        assert_eq!(layout(6, 1920., 1.), (4, 287.));
        assert_eq!(layout(4, 480., 2.), (3, 440.));
    }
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
    fn reconnecting_bluetooth_services_preserve_only_unambiguous_profiles() {
        let db = Connection::open_in_memory().unwrap();
        db.execute_batch("CREATE TABLE settings(id TEXT PRIMARY KEY,value INTEGER); CREATE TABLE names(device TEXT PRIMARY KEY,name TEXT);").unwrap();
        let data = Content {
            db,
            items: RefCell::new(Vec::new()),
            start: Cell::new(0),
        };
        let old = r"BTHENUM\DEV_AA11BB22CC33\7&0";
        let new = r"BTHLE\dev_aa11bb22cc33\8&1";
        let other = r"BTHLE\DEV_AA11BB22CC34\8&1";
        data.save(old, "Работа", false, 2).unwrap();
        assert_eq!(title(&data.db, new, "Game"), "Работа");
        assert_eq!(icon(&data.db, new), 2);
        assert!(!included(&data.db, new));
        assert_eq!(icon(&data.db, other), 0);
        assert!(included(&data.db, other));
        data.save(new, "", true, 1).unwrap();
        assert_eq!(title(&data.db, old, "Game"), "Game");
        assert_eq!(icon(&data.db, new), 1);
        assert_eq!(icon(&data.db, old), 1);
        assert!(included(&data.db, old));
        // Two different legacy profiles with the same address are not
        // evidence for adopting either one. An exact match still wins.
        data.db
            .execute("INSERT INTO names VALUES(?,?)", [new, "Второй"])
            .unwrap();
        assert_eq!(title(&data.db, new, "Game"), "Второй");
        assert_eq!(icon(&data.db, old), 1);
        let third = r"BTHLE\DEV_AA11BB22CC33\9&2";
        assert_eq!(title(&data.db, third, "Game"), "Game");
        assert_eq!(icon(&data.db, third), 0);
    }
    #[test]
    fn lowercase_bluetooth_instance_preserves_profile_on_reconnect() {
        let db = Connection::open_in_memory().unwrap();
        db.execute_batch("CREATE TABLE settings(id TEXT PRIMARY KEY,value INTEGER); CREATE TABLE names(device TEXT PRIMARY KEY,name TEXT);").unwrap();
        let data = Content {
            db,
            items: RefCell::new(Vec::new()),
            start: Cell::new(0),
        };
        let old = r"bthenum\dev_aa11bb22cc33\7&0";
        let new = r"BTHLE\DEV_AA11BB22CC33\8&1";
        data.save(old, "Работа", false, 2).unwrap();
        assert_eq!(title(&data.db, new, "Game"), "Работа");
        assert_eq!(icon(&data.db, new), 2);
        assert!(!included(&data.db, new));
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
        content.save("hid:a", " Устройство ", false, 2).unwrap();
        assert_eq!(get(&content.db, "battery.icon/hid:a"), Some(2));
        assert_eq!(get(&content.db, "battery.hide/hid:a"), Some(1));
        assert_eq!(
            alias(&content.db, "hid:a").unwrap().as_deref(),
            Some("Устройство")
        );
        assert!(content.save("hid:a", "x\ny", true, 0).is_err());
        assert_eq!(get(&content.db, "battery.hide/hid:a"), Some(1));
        content.save("hid:a", "", true, 0).unwrap();
        assert_eq!(get(&content.db, "battery.hide/hid:a"), Some(0));
        assert!(alias(&content.db, "hid:a").unwrap().is_none());
        assert_eq!(title(&content.db, "hid:a", "Исходное имя"), "Исходное имя");
        assert_eq!(icon(&content.db, "hid:a"), 0);
        assert!(included(&content.db, "hid:a"));
    }
}
