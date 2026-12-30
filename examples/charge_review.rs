//! Interactive Windows regression check. This example uses a temporary DB and
//! the real Slint widget. No simulated row is ever compiled into sTools.exe.
//! cargo run --release --example charge_review -- [dark] [75|100|150|200]
#[path = "../src/charge.rs"]
mod charge;
#[path = "../src/chrome.rs"]
pub mod chrome;
use hub::core::{Item, Store};
use std::time::Duration;
use windows::{
    core::w,
    Win32::{Foundation::RECT, UI::WindowsAndMessaging::*},
};
fn main() -> Result<(), Box<dyn std::error::Error>> {
    slint::BackendSelector::new()
        .backend_name("winit".into())
        .renderer_name("software".into())
        .with_winit_window_attributes_hook(|attr| attr.with_transparent(false))
        .select()?;
    let path = std::env::temp_dir().join(format!(
        "charge-review-{}-{}.db",
        std::process::id(),
        std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)?
            .as_nanos()
    ));
    let db = Store::init(rusqlite::Connection::open(&path)?)?;
    db.0.execute_batch(
        "CREATE TABLE names(device TEXT PRIMARY KEY, name TEXT NOT NULL);
        CREATE TABLE settings(id TEXT PRIMARY KEY,value INTEGER NOT NULL);
        INSERT INTO settings VALUES ('battery.icon/test:mouse',1),('battery.icon/test:kbd',2),
        ('battery.icon/test:audio',3),('battery.widget.x',70),('battery.widget.y',65);",
    )?;
    let dark = std::env::args().nth(1).as_deref() == Some("dark");
    let scale = std::env::args()
        .nth(2)
        .and_then(|s| s.parse::<i32>().ok())
        .unwrap_or(100)
        .clamp(75, 200);
    db.0.execute(
        "INSERT INTO settings VALUES ('dark',?),('battery.scale',?)",
        rusqlite::params![dark, scale],
    )?;
    let mut list = vec![
        Item("test:mouse".into(), "Игровая мышь".into(), 100, false),
        Item("test:kbd".into(), "Клавиатура".into(), 94, false),
        Item(
            "test:audio".into(),
            "Длинное имя гарнитуры для проверки переноса строки".into(),
            12,
            false,
        ),
        Item("test:pad".into(), "Геймпад".into(), 70, false),
    ];
    charge::names(&db, &mut list);
    // A missed poll may keep one labelled reading, but it must never
    // trigger a battery alert or survive a confirmed empty scan.
    let stale = charge::recover(Err("timeout".into()), Some(&list))?;
    assert_eq!(stale.len(), list.len());
    assert!(stale.iter().all(|d| d.2 == -1 && !d.3));
    assert!(charge::recover(Ok(Vec::new()), Some(&stale))?.is_empty());
    charge::update_profile(&db.0, "test:audio", Some("Гарнитура"), None, None)?;
    assert_eq!(charge::icon(&db.0, "test:audio"), 3);
    assert!(charge::included(&db.0, "test:audio"));
    let widget = std::rc::Rc::new(charge::Widget::new(&db, || {})?);
    widget.update(&db, &list);
    assert!(widget.toggle(&db)?);
    let db = std::rc::Rc::new(db);
    let pinned = db.clone();
    let floating = widget.clone();
    slint::Timer::single_shot(Duration::from_millis(1500), move || {
        pinned
            .0
            .execute(
                "INSERT INTO settings VALUES ('battery.widget.topmost',0)",
                [],
            )
            .unwrap();
        floating.update(&pinned, &list);
    });
    let check = slint::Timer::default();
    let observed = std::rc::Rc::new(std::cell::Cell::new(0));
    let seen = observed.clone();
    check.start(
        slint::TimerMode::Repeated,
        Duration::from_millis(650),
        move || unsafe {
            if let Ok(hwnd) = FindWindowW(None, w!("sTools · Заряд")) {
                if IsWindowVisible(hwnd).as_bool() {
                    let ex = GetWindowLongW(hwnd, GWL_EXSTYLE) as u32;
                    seen.set(seen.get() | if ex & WS_EX_TOPMOST.0 == 0 { 2 } else { 1 });
                    let style = GetWindowLongW(hwnd, GWL_STYLE) as u32;
                    assert_eq!(style & (WS_CAPTION | WS_THICKFRAME | WS_SYSMENU).0, 0);
                    let mut outer = RECT::default();
                    let mut inner = RECT::default();
                    GetWindowRect(hwnd, &mut outer).unwrap();
                    GetClientRect(hwnd, &mut inner).unwrap();
                    assert_eq!(outer.right - outer.left, inner.right);
                    assert_eq!(outer.bottom - outer.top, inner.bottom);
                }
            }
        },
    );
    let finish = slint::Timer::default();
    finish.start(
        slint::TimerMode::SingleShot,
        Duration::from_secs(if std::env::args().any(|arg| arg == "quick") {
            5
        } else {
            30
        }),
        || slint::quit_event_loop().unwrap(),
    );
    slint::run_event_loop()?;
    assert_eq!(
        observed.get(),
        3,
        "виджет должен менять закрепление без закрытия"
    );
    widget.hide();
    drop(widget);
    drop(db);
    std::fs::remove_file(path)?;
    Ok(())
}
