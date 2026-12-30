use slint::{ComponentHandle, VecModel};
use std::rc::Rc;
slint::slint! {export {BrightPanel} from "src/app.slint";export {Device} from "src/controls.slint";}
fn main() {
    let popup = BrightPanel::new().unwrap();
    popup.set_night(!std::env::args().any(|a| a == "light"));
    popup.set_mint(std::env::args().any(|a| a == "mint"));
    popup.set_step(5);
    let items = [("G7c", 30), ("MO34WQC36", 38), ("HDMI", 45)];
    popup.set_screens(
        Rc::new(VecModel::from(
            items
                .into_iter()
                .map(|(name, level)| Device {
                    title: name.into(),
                    level,
                    ..Default::default()
                })
                .collect::<Vec<_>>(),
        ))
        .into(),
    );
    popup.on_close_panel(|| slint::quit_event_loop().unwrap());
    popup.run().unwrap();
}
