#![windows_subsystem = "windows"]
use hub::{
    core::*,
    files::{self, View},
};
use slint::{ComponentHandle, Image, Rgba8Pixel, SharedPixelBuffer, VecModel};
use std::{path::PathBuf, rc::Rc, time::Duration};
#[cfg(windows)]
mod platform;
slint::slint! {export {Hub,Card,Device} from "src/app.slint";}
fn refresh(ui: &Hub, db: &Store) -> rusqlite::Result<()> {
    let mut list = vec![];
    let mut total = 0;
    let q = ui.get_query().to_lowercase();
    let only = ui.get_page() == "active";
    for m in CATALOG {
        let active = db.enabled(m.0)?;
        if active {
            total += 1
        }
        if only && !active
            || !format!("{} {} {} {}", m.0, m.1, m.2, m.3)
                .to_lowercase()
                .contains(&q)
        {
            continue;
        }
        list.push(Card {
            id: m.0.into(),
            title: m.1.into(),
            info: m.2.into(),
            active,
            ready: available(m.0),
            tag: m.0[..2].to_uppercase().into(),
        })
    }
    ui.set_count(total);
    ui.set_cards(Rc::new(VecModel::from(list)).into());
    ui.set_status(
        format!(
            "{} модулей   /   {} встроено",
            CATALOG.len(),
            CATALOG.iter().filter(|m| available(m.0)).count()
        )
        .into(),
    );
    Ok(())
}
fn render(ui: &Hub, db: &Store) {
    if let Err(e) = refresh(ui, db) {
        ui.set_status(e.to_string().into())
    }
}
enum Reply {
    Rows(Output),
    File(Result<View, String>),
}
fn execute(ui: &Hub, req: Request) {
    if ui.get_busy() {
        return;
    }
    let page = ui.get_page();
    let input = ui.get_input().to_string();
    let weak = ui.as_weak();
    ui.set_busy(true);
    ui.set_status("Обработка…".into());
    let id = page.to_string();
    std::thread::spawn(move || {
        let reply = match id.as_str() {
            "preview" | "convert" => Reply::File(files::open(&input, &req.action)),
            #[cfg(windows)]
            _ => Reply::Rows(platform::run(&id, req)),
            #[cfg(not(windows))]
            _ => Reply::Rows(Err("Нужна Windows".into())),
        };
        let _ = weak.upgrade_in_event_loop(move |ui| {
            ui.set_busy(false);
            if ui.get_page() != id.as_str() {
                if matches!(ui.get_page().as_str(), "brightness" | "audio" | "battery") {
                    execute(&ui, Request::default())
                }
                return;
            }
            let msg = match reply {
                Reply::Rows(Ok(rows)) => {
                    let n = rows.len();
                    let devices = rows
                        .into_iter()
                        .map(|Item(key, title, level, muted)| Device {
                            key: key.into(),
                            title: title.into(),
                            level,
                            muted,
                        })
                        .collect::<Vec<_>>();
                    ui.set_devices(Rc::new(VecModel::from(devices)).into());
                    if n == 0 {
                        match id.as_str() {
                            "brightness" => "Нет доступных мониторов. Проверьте DDC/CI.",
                            "battery" => "У Windows нет данных о заряде Bluetooth-устройств.",
                            _ => "Нет доступных аудиоустройств.",
                        }
                        .into()
                    } else if id == "battery" {
                        "Данные Windows • заряд может быть последним известным".into()
                    } else {
                        format!("Доступно элементов: {n}")
                    }
                }
                Reply::Rows(Err(e)) => {
                    ui.set_devices(Default::default());
                    e
                }
                Reply::File(Err(e)) => {
                    ui.set_result("".into());
                    ui.set_picture(Image::default());
                    e
                }
                Reply::File(Ok(View::Text(t))) => {
                    ui.set_result(t.into());
                    ui.set_picture(Image::default());
                    "Текст • UTF-8".into()
                }
                Reply::File(Ok(View::Saved(path))) => format!("Сохранено: {path}"),
                Reply::File(Ok(View::Pixels(img))) => {
                    ui.set_result("".into());
                    ui.set_picture(Image::from_rgba8(
                        SharedPixelBuffer::<Rgba8Pixel>::clone_from_slice(
                            img.as_raw(),
                            img.width(),
                            img.height(),
                        ),
                    ));
                    "Предпросмотр".into()
                }
            };
            ui.set_status(msg.into())
        });
    });
}
fn go(ui: &Hub, db: &Store, id: &str) {
    if !matches!(id, "" | "active" | "about")
        && (!available(id) || !db.enabled(id).unwrap_or(false))
    {
        return;
    }
    ui.set_page(id.into());
    ui.set_query("".into());
    ui.set_devices(Default::default());
    ui.set_input("".into());
    ui.set_result("".into());
    ui.set_picture(Image::default());
    ui.set_heading(
        CATALOG
            .iter()
            .find(|m| m.0 == id)
            .map_or(
                if id == "active" {
                    "Включены"
                } else {
                    "Каталог"
                },
                |m| m.1,
            )
            .into(),
    );
    match id {
        "" | "active" => render(ui, db),
        "about" => {
            ui.set_heading("Orbit  0.1".into());
            ui.set_status("Matrix Sans Print • SIL OFL 1.1".into());
        }
        "layout" => ui.set_status("Работает локально, без перехвата ввода".into()),
        "preview" => ui.set_status(
            "Пробел в Проводнике или путь к файлу • текст, PNG, JPEG, BMP, WebP".into(),
        ),
        "convert" => ui.set_status("Новый файл появится рядом с исходным".into()),
        _ => execute(ui, Request::default()),
    }
}
fn main() -> Result<(), Box<dyn std::error::Error>> {
    #[cfg(windows)]
    if platform::existing() {
        return Ok(());
    }
    let dir = PathBuf::from(
        std::env::var_os("LOCALAPPDATA").unwrap_or_else(|| std::env::temp_dir().into()),
    )
    .join("OrbitHub");
    std::fs::create_dir_all(&dir)?;
    let db = Rc::new(Store::init(rusqlite::Connection::open(
        dir.join("orbit.db"),
    )?)?);
    let ui = Hub::new()?;
    use slint::winit_030::{winit::event::WindowEvent, EventResult, WinitWindowAccessor};
    let weak = ui.as_weak();
    ui.window().on_winit_window_event(move |_, event| {
        if let WindowEvent::DroppedFile(path) = event {
            if let Some(ui) = weak.upgrade() {
                if matches!(ui.get_page().as_str(), "preview" | "convert") && !ui.get_busy() {
                    ui.set_input(path.to_string_lossy().as_ref().into());
                    execute(
                        &ui,
                        Request {
                            action: "read".into(),
                            ..Default::default()
                        },
                    );
                }
            }
        }
        EventResult::Propagate
    });
    #[cfg(windows)]
    let guard = Rc::new(std::cell::RefCell::new(None::<platform::Guard>));
    #[cfg(windows)]
    let guard_toggle = guard.clone();
    let weak = ui.as_weak();
    let d = db.clone();
    ui.on_nav(move |id| {
        if let Some(ui) = weak.upgrade() {
            go(&ui, &d, &id)
        }
    });
    let weak = ui.as_weak();
    let d = db.clone();
    #[cfg(windows)]
    let keys = Rc::new(std::cell::RefCell::new(
        db.enabled("preview")?
            .then(|| preview_keys(&ui, db.clone())),
    ));
    ui.on_toggle(move |id| {
        if let Some(ui) = weak.upgrade() {
            if ui.get_busy() {
                ui.set_status("Дождитесь окончания операции".into());
                return;
            }
            match d.enabled(&id).and_then(|on| d.set(&id, !on)) {
                Ok(()) => {
                    #[cfg(windows)]
                    if id == "audio" {
                        guard_toggle.borrow_mut().take();
                        ui.set_guarded(false);
                    }
                    #[cfg(windows)]
                    if id == "preview" {
                        *keys.borrow_mut() = d
                            .enabled("preview")
                            .unwrap_or(false)
                            .then(|| preview_keys(&ui, d.clone()));
                    }
                    render(&ui, &d)
                }
                Err(e) => ui.set_status(e.to_string().into()),
            }
        }
    });
    let weak = ui.as_weak();
    let d = db.clone();
    ui.on_action(move |action, key, value| {
        if let Some(ui) = weak.upgrade() {
            match action.as_str() {
                "exit" => {
                    let _ = slint::quit_event_loop();
                }
                "filter" => render(&ui, &d),
                "layout" => ui.set_result(layout(&ui.get_input()).into()),
                #[cfg(windows)]
                "settings" => platform::settings(),
                #[cfg(windows)]
                "guard" => {
                    guard.borrow_mut().take();
                    if !ui.get_guarded() {
                        *guard.borrow_mut() = Some(platform::protect(&ui, value));
                        ui.set_status(
                            "Ограничение текущего выхода. Громкость автоматически не повышается."
                                .into(),
                        );
                    } else {
                        ui.set_status("Ограничение отключено".into());
                    }
                    ui.set_guarded(!ui.get_guarded());
                }
                _ => execute(
                    &ui,
                    Request {
                        key: key.to_string(),
                        value,
                        action: action.to_string(),
                    },
                ),
            }
        }
    });
    let timer = slint::Timer::default();
    let weak = ui.as_weak();
    timer.start(
        slint::TimerMode::Repeated,
        Duration::from_secs(60),
        move || {
            if let Some(ui) = weak.upgrade() {
                if ui.get_page() == "battery" && ui.window().is_visible() {
                    execute(&ui, Request::default())
                }
            }
        },
    );
    render(&ui, &db);
    #[cfg(windows)]
    {
        let tray = platform::tray(&ui);
        if tray.is_ok() {
            ui.window()
                .on_close_requested(|| slint::CloseRequestResponse::HideWindow);
            ui.show()?;
            slint::run_event_loop_until_quit()?;
        } else {
            ui.run()?
        }
    }
    #[cfg(not(windows))]
    ui.run()?;
    Ok(())
}
#[cfg(windows)]
fn preview_keys(ui: &Hub, db: Rc<Store>) -> slint::Timer {
    use std::cell::Cell;
    let timer = slint::Timer::default();
    let weak = ui.as_weak();
    let held = Cell::new(true);
    timer.start(
        slint::TimerMode::Repeated,
        Duration::from_millis(55),
        move || {
            let Some(ui) = weak.upgrade() else { return };
            let space = platform::down(32);
            let esc = platform::down(27);
            if held.replace(space || esc) || !space && !esc || ui.get_checking() || ui.get_busy() {
                return;
            }
            if ui.get_page() == "preview"
                && platform::foreground()
                && (esc || space && !ui.get_path_focus())
            {
                let _ = ui.hide();
                ui.invoke_nav("".into());
                return;
            }
            if !space
                || [16, 17, 18, 91, 92].into_iter().any(platform::down)
                || !db.enabled("preview").unwrap_or(false)
            {
                return;
            }
            let Some(h) = platform::explorer() else {
                return;
            };
            let weak = ui.as_weak();
            ui.set_checking(true);
            std::thread::spawn(move || {
                let path = platform::selected(h);
                let _ = weak.upgrade_in_event_loop(move |ui| {
                    ui.set_checking(false);
                    if platform::explorer() != Some(h) || ui.get_busy() {
                        return;
                    }
                    if let Ok(p) = path {
                        if !p.is_empty() {
                            ui.invoke_nav("preview".into());
                            if ui.get_page() != "preview" {
                                return;
                            }
                            ui.set_input(p.into());
                            let _ = ui.show();
                            execute(
                                &ui,
                                Request {
                                    action: "read".into(),
                                    ..Default::default()
                                },
                            )
                        }
                    }
                });
            });
        },
    );
    timer
}
