// Fixed fixtures for layout review, never used by the shipping binary.
use slint::{ComponentHandle, VecModel};
use std::rc::Rc;
slint::slint! {export {Hub,Card,Device} from "src/app.slint";}
fn main() {
    let ui = Hub::new().unwrap();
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
    ui.set_status("Проверка интерфейса · тестовые данные".into());
    let weak = ui.as_weak();
    ui.on_action(move |a, _, _| {
        let w = weak.unwrap();
        match a.as_str() {
            "theme" => w.set_dark(!w.get_dark()),
            "exit" => slint::quit_event_loop().unwrap(),
            _ => {}
        }
    });
    ui.run().unwrap();
}
