//! Interactive layout check. Only this standalone example supplies test
//! sessions. It never writes to the app database or opens audio devices.
//! cargo run --release --example mixer_review -- [light|dark] [small] [top]
#[path = "../src/chrome.rs"]
pub mod chrome;
use slint::{ComponentHandle, LogicalSize, Model, ModelRc, VecModel};
use std::rc::Rc;
slint::slint! {export {Hub} from "src/app.slint";export {Card,Device} from "src/controls.slint";}

fn active_card(page: &str) -> Card {
    Card {
        id: page.into(),
        active: true,
        ..Default::default()
    }
}

fn rows(list: Vec<Device>) -> ModelRc<Device> {
    Rc::new(VecModel::from(list)).into()
}
fn show(ui: &Hub, page: &str) {
    ui.set_scroll_y(0.);
    ui.set_page(page.into());
    ui.set_workspace_card(active_card(page));
    ui.set_heading(
        match page {
            "battery" => "Заряд",
            "brightness" => "Яркость",
            "settings" => "Настройки",
            "routing" => "Маршруты звука",
            _ => "Звук",
        }
        .into(),
    );
    let names = match page {
        "battery" => vec![
            "Мышь",
            "Клавиатура",
            "Гарнитура",
            "Геймпад",
            "Очень длинное имя беспроводного устройства, которое занимает больше одной строки",
        ],
        "brightness" => vec!["G7c", "MO34WQC36", "HDMI", "Экран 4 · Затемнение"],
        _ => vec![
            "Наушники (IO Graphite 2 FE)",
            "HDMI Audio (MO34WQC36)",
            "Звуковой интерфейс с длинным именем для проверки сокращения надписи до ширины экрана",
            "Микрофон (USB)",
            "Микрофон камеры",
        ],
    };
    ui.set_devices(rows(
        names
            .iter()
            .enumerate()
            .map(|(i, name)| Device {
                key: format!("device{i}").into(),
                name: (*name).into(),
                title: (*name).into(),
                level: [100, 38, 45, 11, -1][i],
                output: page == "audio" && i < 3,
                primary: i == 0 || page == "audio" && i == 3,
                included: i != 3,
                symbol: (i % 5) as i32,
                ..Default::default()
            })
            .collect(),
    ));
    ui.set_output_count(if page == "audio" { 3 } else { 0 });
}
fn main() -> Result<(), Box<dyn std::error::Error>> {
    slint::BackendSelector::new()
        .backend_name("winit".into())
        .renderer_name("software".into())
        .with_winit_window_attributes_hook(|attr| attr.with_transparent(false))
        .select()?;
    let ui = Hub::new()?;
    let flag = |name: &str| std::env::args().any(|a| a == name);
    ui.set_mint(true);
    ui.set_dark(flag("dark"));
    ui.set_widget_enabled(true);
    ui.set_mixer(true);
    ui.set_guarded(true);
    ui.set_has_sessions(true);
    ui.set_virtual_audio(true);
    ui.set_bus_ready(true);
    ui.set_peaks(Rc::new(VecModel::from(vec![70, 17, 0, 9, 90])).into());
    let names = [
        "Общение.exe",
        "Studio.exe",
        "VideoPlayer.exe",
        "ConferenceApp-x64.exe",
        "Мастерская звука.exe",
        "editor.exe",
        "main.exe",
        "browser.exe",
        "Системные звуки",
        "Music.exe",
    ];
    ui.set_sessions(rows(
        (0..31)
            .map(|i| {
                let name = names[i % 10];
                let details = if i % 2 == 0 {
                    "Наушники (IO Graphite 2 FE)"
                } else {
                    "Динамики"
                };
                Device {
                    key: format!("test{i}").into(),
                    endpoint: format!("device{}", i % 5).into(),
                    name: name.into(),
                    detail: details.into(),
                    title: format!("{name}\n{details}").into(),
                    channel: (i % 3) as i32,
                    level: (i * 17 % 101) as i32,
                    manual: i % 3 == 0,
                    muted: i % 7 == 0,
                    mapped: i % 10 != 8,
                    session: true,
                    ..Default::default()
                }
            })
            .collect(),
    ));
    show(&ui, "audio");
    let w = ui.as_weak();
    ui.on_action(move |kind, key, n| {
        let Some(ui) = w.upgrade() else {
            return;
        };
        match kind.as_str() {
            "theme" => ui.set_dark(!ui.get_dark()),
            "guard" => ui.set_guarded(!ui.get_guarded()),
            "columns" => ui.set_columns(n),
            "widget" => ui.set_widget_enabled(!ui.get_widget_enabled()),
            "frame" | "exit" => slint::quit_event_loop().unwrap(),
            _ => {
                let model = ui.get_sessions();
                for (i, mut session) in model.iter().enumerate() {
                    if session.key == key || kind == "route-app" && session.name == key {
                        match kind.as_str() {
                            "set" => session.level = n,
                            "mute" => session.muted = !session.muted,
                            "manual" => session.manual = !session.manual,
                            "route-app" => session.channel = n,
                            _ => continue,
                        }
                        model.set_row_data(i, session);
                    }
                }
            }
        }
    });
    let w = ui.as_weak();
    ui.on_nav(move |page| {
        if let Some(ui) = w.upgrade() {
            ui.set_mixer(false);
            show(&ui, page.as_str());
        }
    });
    if flag("small") {
        ui.window().set_size(LogicalSize::new(855., 570.));
    }
    chrome::show(&ui)?;
    slint::Timer::single_shot(std::time::Duration::from_secs(170), || {
        slint::quit_event_loop().unwrap()
    });
    slint::run_event_loop()?;
    ui.hide()?;
    Ok(())
}
