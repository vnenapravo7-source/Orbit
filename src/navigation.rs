//! Navigation snapshots belong to the hub. Opening a separate utility does not
//! change the page or consume a position in the back/forward history.
use super::*;
use slint::winit_030::{
    winit::event::{ElementState, MouseButton, WindowEvent},
    EventResult, WinitWindowAccessor,
};

#[derive(Default, Debug)]
struct View {
    page: String,
    offset: f32,
    query: String,
    selection: String,
    category: i32,
    sort: i32,
    panel_offset: f32,
    mixer: bool,
    tab: i32,
    bus: i32,
    key: i32,
    eq: String,
    details: bool,
    band: i32,
    display: String,
}
impl View {
    // A device shortcut can take us to its download card while the
    // catalogue is already visible. Preserve the old filter and offset.
    // Opening the running camera in its own window leaves both intact.
    fn navigated(&self, page: &str, query: &str, selection: &str) -> bool {
        self.page != page
            || (matches!(page, "" | "active")
                && (self.query != query || self.selection != selection))
    }

    fn read(ui: &Hub, state: &State) -> Self {
        Self {
            page: ui.get_page().to_string(),
            offset: ui.get_scroll_y(),
            query: ui.get_query().to_string(),
            selection: ui.get_selection().id.to_string(),
            category: ui.get_category(),
            sort: ui.get_sort_order(),
            panel_offset: ui.get_detail_y(),
            mixer: ui.get_mixer(),
            tab: ui.get_tab(),
            bus: ui.get_bus(),
            key: ui.get_selected_key(),
            eq: state.eq.clone(),
            details: ui.get_eq_details(),
            band: ui.get_selected_band(),
            display: ui.get_display_id().to_string(),
        }
    }
    fn restore(&self, ui: &Hub, state: &mut State) -> Status {
        match self.page.as_str() {
            "eq" => {
                state.go(ui, "audio")?;
                if !state.active("audio") {
                    return Ok(());
                }
                state.edit(ui, &self.eq)?;
                ui.set_eq_details(self.details);
                ui.set_selected_band(self.band);
            }
            "display" => {
                state.go(ui, "brightness")?;
                if !state.active("brightness") {
                    return Ok(());
                }
                state.display_settings(ui, &self.display)?;
            }
            _ => {
                ui.set_bus(self.bus);
                state.go(ui, &self.page)?;
                if ui.get_page() != self.page.as_str() {
                    return Ok(());
                }
                if matches!(self.page.as_str(), "" | "active") {
                    ui.set_query(self.query.as_str().into());
                    ui.set_category(self.category);
                    ui.set_sort_order(self.sort);
                    state.catalog(ui);
                    // The view remembers the card, never permission to turn a camera on.
                    if !self.selection.is_empty() {
                        state.select_card(ui, &self.selection)?;
                        ui.set_detail_y(self.panel_offset.min(0.0));
                    }
                }
                ui.set_mixer(self.mixer);
                ui.set_tab(self.tab);
                if self.page == "settings" && self.tab == 3 {
                    crate::storage::refresh(state, ui);
                }
                if self.page == "settings" && self.key >= 0 {
                    state.edit_key(ui, "key-edit", self.key)?;
                }
            }
        }
        // The newly instantiated Flickable receives the offset after layout.
        ui.set_scroll_y(self.offset.min(0.0));
        Ok(())
    }
}
#[derive(Default)]
struct History {
    back: VecDeque<View>,
    forward: VecDeque<View>,
}
impl History {
    fn push(&mut self, view: View) {
        self.forward.clear();
        if self.back.len() >= 64 {
            self.back.pop_front();
        }
        self.back.push_back(view);
    }
    fn step(&mut self, back: bool, from: View) -> Option<View> {
        let (source, dest) = if back {
            (&mut self.back, &mut self.forward)
        } else {
            (&mut self.forward, &mut self.back)
        };
        let view = source.pop_back()?;
        dest.push_back(from);
        Some(view)
    }
}
pub fn connect(ui: &Hub, state: Rc<RefCell<State>>) {
    let history = Rc::new(RefCell::new(History::default()));
    let stack = history.clone();
    let weak = ui.as_weak();
    let app = state.clone();
    ui.on_nav(move |id| {
        if let Some(ui) = weak.upgrade() {
            let Ok(mut app) = app.try_borrow_mut() else {
                return;
            };
            let from = View::read(&ui, &app);
            if let Err(e) = app.go(&ui, &id) {
                ui.set_status(e.into())
            } else if from.navigated(
                ui.get_page().as_str(),
                ui.get_query().as_str(),
                ui.get_selection().id.as_str(),
            ) {
                stack.borrow_mut().push(from);
            }
        }
    });
    let weak = ui.as_weak();
    let stack = history.clone();
    let app = state.clone();
    ui.window().on_winit_window_event(move |_, ev| {
        if let WindowEvent::MouseInput {
            state: ElementState::Pressed,
            button: button @ (MouseButton::Back | MouseButton::Forward),
            ..
        } = ev
        {
            if let Some(ui) = weak.upgrade() {
                if let Ok(mut app) = app.try_borrow_mut() {
                    let from = View::read(&ui, &app);
                    let dest = stack.borrow_mut().step(*button == MouseButton::Back, from);
                    if let Some(dest) = dest {
                        if let Err(e) = dest.restore(&ui, &mut app) {
                            ui.set_status(e.into());
                        }
                    }
                }
            }
            return EventResult::PreventDefault;
        }
        EventResult::Propagate
    });
    let weak = ui.as_weak();
    ui.on_action(move |a, k, v| {
        if let Some(ui) = weak.upgrade() {
            let Ok(mut app) = state.try_borrow_mut() else {
                return;
            };
            let from = View::read(&ui, &app);
            if let Err(e) = app.action(&ui, &a, &k, v) {
                ui.set_status(e.into())
            } else if ui.get_page() != from.page.as_str()
                || a == "inspect" && ui.get_selection().id != from.selection.as_str()
            {
                history.borrow_mut().push(from);
            }
        }
    });
}
#[test]
fn device_link_tracks_the_download_card_without_duplicating_open_windows() {
    let view = View {
        query: "видео".to_owned(),
        selection: "camera".into(),
        category: 2,
        sort: 1,
        panel_offset: -14.,
        offset: -372.,
        ..Default::default()
    };
    assert!(view.navigated("", "Камера", ""));
    assert!(view.navigated("audio", "", ""));
    assert!(view.navigated("", "видео", ""));
    assert!(!view.navigated("", "видео", "camera"));
    let mut history = History::default();
    history.push(view);
    let selected = View {
        query: "Камера".to_owned(),
        ..Default::default()
    };
    let previous = history.step(true, selected).unwrap();
    assert_eq!((previous.query.as_str(), previous.offset), ("видео", -372.));
    assert_eq!(history.step(false, previous).unwrap().query, "Камера");
}
#[test]
fn restores_view_and_discards_forward_branch() {
    let mut h = History::default();
    let catalog = View {
        offset: -372.,
        query: "видео".to_owned(),
        selection: "camera".into(),
        category: 2,
        sort: 1,
        panel_offset: -14.,
        ..Default::default()
    };
    h.push(catalog);
    let sound = View {
        page: "audio".to_owned(),
        mixer: true,
        offset: -93.,
        ..Default::default()
    };
    let c = h.step(true, sound).unwrap();
    assert_eq!((c.offset, c.query.as_str()), (-372., "видео"));
    assert_eq!(
        (c.selection.as_str(), c.category, c.sort, c.panel_offset),
        ("camera", 2, 1, -14.)
    );
    let s = h.step(false, c).unwrap();
    assert!(s.mixer && s.offset == -93.);
    let c = h.step(true, s).unwrap();
    h.push(c);
    assert!(h.step(false, View::default()).is_none());
    for _ in 0..80 {
        h.push(View::default())
    }
    assert_eq!(h.back.len(), 64);
}
