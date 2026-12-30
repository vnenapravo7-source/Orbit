// Fixed fixtures for layout review, never used by the shipping binary.
#[path = "../src/effects/response.rs"]
mod response;
use hub::core::Profile;
use slint::{ComponentHandle, VecModel};
use std::rc::Rc;
slint::slint! {export {Hub} from "src/app.slint";export {Device} from "src/controls.slint";}
fn main() {
    slint::BackendSelector::new()
        .backend_name("winit".into())
        .renderer_name("software".into())
        .select()
        .unwrap();
    let ui = Hub::new().unwrap();
    let flag = |name: &str| std::env::args().any(|a| a == name);
    ui.set_mint(flag("mint"));
    ui.set_matrix(flag("matrix"));
    ui.set_top_tabs(flag("top"));
    ui.set_dark(flag("dark"));
    ui.set_page("audio".into());
    ui.set_heading("Аудиохаб".into());
    ui.set_guarded(true);
    let data = [
        ("Выход • основной · Audeze Maxwell Game", true, false),
        ("Discord.exe", false, true),
        ("Выход · USB Audio Interface", true, false),
        ("Вход · Микрофон гарнитуры", false, false),
    ];
    ui.set_devices(
        Rc::new(VecModel::from(
            data.iter()
                .enumerate()
                .map(|(i, (t, out, app))| Device {
                    title: (*t).into(),
                    name: (*t).into(),
                    level: 75 - 13 * i as i32,
                    muted: i == 3,
                    output: *out,
                    session: *app,
                    preferred: i == 0,
                    ..Default::default()
                })
                .collect::<Vec<_>>(),
        ))
        .into(),
    );
    if flag("battery") {
        ui.set_page("battery".into());
        ui.set_heading("Заряд".into());
        ui.set_widget_pinned(true);
        ui.set_widget_scale(100);
        ui.set_devices(
            Rc::new(VecModel::from(vec![
                Device {
                    key: "mouse".into(),
                    title: "Игровая мышь".into(),
                    level: 78,
                    included: true,
                    symbol: 1,
                    ..Default::default()
                },
                Device {
                    key: "headset".into(),
                    title: "Гарнитура".into(),
                    level: 52,
                    ..Default::default()
                },
            ]))
            .into(),
        );
    }
    if flag("eq") {
        ui.set_page("eq".into());
        ui.set_heading("Эквалайзер".into());
        ui.set_eq_title("USB Audio Interface".into());
        let p = Profile {
            bands: [6., 3., -2., 0., 4., 0., 0., 0., 0., 0.],
            hz: [
                60., 250., 1000., 4000., 12000., 31., 125., 500., 2000., 8000.,
            ],
            shape: [1, 1, 1, 1, 1, 0, 0, 0, 0, 0],
            ..Profile::default()
        };
        ui.set_gains(Rc::new(VecModel::from(p.bands.map(|v| (v * 10.) as i32).to_vec())).into());
        ui.set_freqs(Rc::new(VecModel::from(p.hz.map(|v| (v * 10.) as i32).to_vec())).into());
        ui.set_widths(Rc::new(VecModel::from(p.q.to_vec())).into());
        ui.set_shapes(Rc::new(VecModel::from(p.shape.map(i32::from).to_vec())).into());
        ui.set_quick(Rc::new(VecModel::from(p.quick.to_vec())).into());
        ui.set_point_count(5);
        ui.set_selected_band(2);
        ui.set_preset_index(-1);
        ui.set_response(response::draw_response(&p));
        ui.set_preamp(-6);
        ui.set_noise(90);
        ui.set_mic(true);
    }
    ui.set_status("Проверка интерфейса · тестовые данные".into());
    let weak = ui.as_weak();
    ui.on_action(move |a, key, _| {
        let w = weak.unwrap();
        match a.as_str() {
            "theme" => w.set_dark(!w.get_dark()),
            "battery-name" => {
                w.set_battery_draft("Гарнитура".into());
                w.set_battery_edit(key);
            }
            "battery-name-save" => {
                println!("edited {key}: {}", w.get_battery_draft());
                w.set_battery_edit("".into());
            }
            "frame" | "exit" => slint::quit_event_loop().unwrap(),
            _ => {}
        }
    });
    if flag("small") {
        ui.window().set_size(slint::LogicalSize::new(855., 570.));
    }
    ui.run().unwrap();
}
