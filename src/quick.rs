//! Compact controls share the existing module supervisors, cache and command
//! queues. Nothing here enumerates hardware or starts a disabled module.
use super::*;
use slint::ModelRc;

const LIMIT: usize = 4;
const GONE: &str = "Устройство недоступно. Дождитесь обновления списка.";

#[derive(Default)]
pub(crate) struct Snapshot {
    // The full audio cache survives errors to preserve endpoint priority.
    // Quick controls must not expose stale levels as current readings.
    audio_failed: bool,
    editing: HashMap<String, i32>,
}

fn available_row(item: &Item) -> bool {
    !item.0.is_empty() && (0..=100).contains(&item.2)
}
fn primary(item: &Item) -> bool {
    item.1.starts_with("Выход • основной") || item.1.starts_with("Вход • основной")
}
fn endpoints(items: &[Item]) -> Vec<&Item> {
    let mut seen = HashSet::new();
    let mut streams = [Vec::new(), Vec::new()];
    for item in items {
        let input = match item.0.split_once(':') {
            Some(("in", id)) if !id.is_empty() => true,
            Some(("out", id)) if !id.is_empty() => false,
            _ => continue,
        };
        if available_row(item) && hub::routes::virtual_id(&item.1).is_none() && seen.insert(&item.0)
        {
            streams[input as usize].push(item);
        }
    }
    // A long list of outputs must not push the active microphone off the card.
    for stream in &mut streams {
        stream.sort_by_key(|r| !primary(r));
    }
    (0..LIMIT)
        .flat_map(|i| streams.iter().filter_map(move |v| v.get(i).copied()))
        .take(LIMIT)
        .collect()
}

fn row(item: &Item) -> Device {
    Device {
        key: item.0.as_str().into(),
        title: item.1.as_str().into(),
        name: item.1.as_str().into(),
        level: item.2,
        muted: item.3,
        ..Default::default()
    }
}

fn screen_row(item: &Item, screens: &ModelRc<Device>) -> Device {
    let mut device = row(item);
    if item.0.starts_with("shade:") {
        if let Some(name) = item.1.strip_suffix(" · Затемнение") {
            device.name = name.into();
        }
    }
    if let Some(shown) = screens.iter().find(|s| s.key == device.key) {
        device.level = shown.level;
    }
    device
}

fn audio_request(device: &Device, mute: bool, value: i32) -> Request {
    Request {
        action: if mute { "mute-set" } else { "set" }.into(),
        key: device.key.to_string(),
        value: if mute {
            i32::from(!device.muted)
        } else {
            value.clamp(0, 100)
        },
    }
}

// Use endpoint IDs for identity. Preserve row positions across reordered
// polls and change the model only when the actual device list changes.
fn sync(
    current: ModelRc<Device>,
    mut data: Vec<Device>,
    promote_output: bool,
    replace: impl FnOnce(ModelRc<Device>),
) {
    let previous: Vec<_> = current.iter().collect();
    data.sort_by_key(|d| {
        let index = previous
            .iter()
            .position(|old| old.key == d.key)
            .unwrap_or(usize::MAX);
        // The dashboard binds to row zero. Don't move a live volume drag
        // to another endpoint while Windows changes the default device.
        (!(promote_output && d.output && d.primary), index)
    });
    let names: Vec<_> = data.iter().map(|d| d.name.trim().to_lowercase()).collect();
    for (i, d) in data.iter_mut().enumerate() {
        if names.iter().filter(|n| **n == names[i]).count() > 1 {
            let number = names[..=i].iter().filter(|n| **n == names[i]).count();
            d.name = format!("{} · {number}", d.name).into();
        }
    }
    if !previous
        .iter()
        .map(|d| &d.key)
        .eq(data.iter().map(|d| &d.key))
    {
        replace(Rc::new(VecModel::from(data)).into());
        return;
    }
    for (i, d) in data.into_iter().enumerate() {
        if previous[i] != d {
            current.set_row_data(i, d);
        }
    }
}

impl State {
    fn quick_items(&self, id: &str) -> &[Item] {
        self.cache
            .get(id)
            .filter(|_| self.active(id))
            .map(Vec::as_slice)
            .unwrap_or_default()
    }

    fn quick_audio(&self, ui: &Hub) {
        let mut data = Vec::new();
        if !self.quick.audio_failed {
            for item in self.quick_items("audio").iter().filter(|item| {
                available_row(item)
                    && !item.0.starts_with("app:")
                    && hub::routes::virtual_id(&item.1).is_some()
            }) {
                let mut d = row(item);
                d.output = item.0.starts_with("out:");
                d.primary = primary(item);
                d.name = hub::routes::endpoint_name(&item.1).into();
                d.detail = item.1.split_once(" · ").map_or("", |(kind, _)| kind).into();
                if let Some(&level) = self.quick.editing.get(&item.0) {
                    d.level = level;
                }
                data.push(d);
            }
        }
        sync(
            ui.get_quick_audio(),
            data,
            self.quick.editing.is_empty(),
            |model| ui.set_quick_audio(model),
        );
    }

    pub(crate) fn quick_screens(&self, ui: &Hub) {
        // The flyout already applies pending DDC levels, per-screen bounds
        // and synchronized changes. Do not write provisional values to cache.
        let screens = self.fly.get_screens();
        let mut seen = HashSet::new();
        let data = self
            .quick_items("brightness")
            .iter()
            .filter(|item| available_row(item) && seen.insert(&item.0))
            .take(LIMIT)
            .map(|item| screen_row(item, &screens))
            .collect();
        sync(ui.get_quick_brightness(), data, false, |model| {
            ui.set_quick_brightness(model)
        });
    }

    fn quick_battery(&self, ui: &Hub) {
        let mut seen = HashSet::new();
        let data = self
            .quick_items("battery")
            .iter()
            .filter(|item| available_row(item) && seen.insert(&item.0))
            .take(LIMIT)
            .map(|item| {
                let mut d = row(item);
                d.title = charge::title(&self.db.0, &item.0, &item.1).into();
                d.name = d.title.clone();
                d.symbol = charge::icon(&self.db.0, &item.0);
                d.included = charge::included(&self.db.0, &item.0);
                d
            })
            .collect();
        sync(ui.get_quick_battery(), data, false, |model| {
            ui.set_quick_battery(model)
        });
        ui.set_widget_enabled(self.charge.is_some() && charge::enabled(&self.db));
        ui.set_widget_pinned(charge::pinned(&self.db));
    }

    pub(crate) fn refresh_quick(&self, ui: &Hub) {
        self.quick_audio(ui);
        self.quick_screens(ui);
        self.quick_battery(ui);
    }

    pub(crate) fn quick_received(&mut self, ui: &Hub, id: &str, success: bool) {
        match id {
            "audio" => {
                self.quick.audio_failed = !success;
                if !success || !self.busy.contains_key(id) {
                    self.quick.editing.clear();
                }
                self.quick_audio(ui);
            }
            "brightness" => self.quick_screens(ui),
            "battery" => self.quick_battery(ui),
            _ => {}
        }
    }

    pub(crate) fn quick_command(
        &mut self,
        ui: &Hub,
        action: &str,
        key: &str,
        value: i32,
    ) -> Status {
        match action {
            "quick-set" | "quick-mute" => {
                let model = ui.get_quick_audio();
                let (i, mut device) = model
                    .iter()
                    .enumerate()
                    .find(|(_, d)| d.key == key)
                    .ok_or(GONE)?;
                if self.quick.audio_failed
                    || !endpoints(self.quick_items("audio"))
                        .iter()
                        .any(|d| d.0 == key)
                {
                    return Err(GONE.into());
                }
                let mute = action == "quick-mute";
                let request = audio_request(&device, mute, value);
                let value = request.value;
                self.request(ui, "audio", request);
                // Never claim a microphone is muted before a hardware readback.
                if !mute && self.busy.contains_key("audio") {
                    device.level = value;
                    self.quick.editing.insert(key.into(), value);
                    model.set_row_data(i, device);
                }
            }
            "quick-screen" => {
                if !self.active("brightness")
                    || !ui.get_quick_brightness().iter().any(|d| d.key == key)
                {
                    return Err(GONE.into());
                }
                self.display_command(ui, key, value)?;
            }
            "quick-widget" => {
                if !self.active("battery") {
                    return Err(GONE.into());
                }
                let widget = self.charge.as_ref().ok_or(GONE)?;
                let on = widget.toggle(&self.db)?;
                ui.set_widget_enabled(on);
                if on
                    && !self
                        .quick_items("battery")
                        .iter()
                        .any(|d| charge::included(&self.db.0, &d.0))
                {
                    ui.set_status("Выберите устройства для виджета в разделе заряда.".into());
                }
            }
            _ => return Err("Неизвестная команда устройства.".into()),
        }
        Ok(())
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn item(key: &str, label: &str, level: i32) -> Item {
        Item(key.into(), label.into(), level, false)
    }
    #[test]
    fn only_live_distinct_endpoints_and_both_defaults() {
        let items = [
            item("app:123", "App", 10),
            item("out:old", "No reading", -1),
            item("out:virtual", "sTools Chat", 40),
            item("out:1", "Speakers", 35),
            item("out:1", "Duplicate", 40),
            item("out:2", "Headphones", 80),
            item("out:3", "Speakers", 90),
            item("out:4", "Выход • основной · Speakers", 50),
            item("in:1", "Mic", 40),
            item("in:2", "Вход • основной · Mic", 42),
        ];
        let keys = endpoints(&items)
            .iter()
            .map(|d| d.0.as_str())
            .collect::<Vec<_>>();
        assert_eq!(keys, ["out:4", "in:2", "out:1", "in:1"]);
        assert!(endpoints(&items[..3]).is_empty());
        assert!(!available_row(&item("old", "Unknown", -1)));
        assert!(available_row(&item("empty", "Empty", 0)));
    }
    #[test]
    fn summary_follows_tray_without_losing_the_full_display_title() {
        let screen = item("shade:2", "Стол · Затемнение", 30);
        let mut shown = row(&screen);
        let screens: ModelRc<Device> = Rc::new(VecModel::from(vec![shown.clone()])).into();
        shown.level = 70;
        screens.set_row_data(0, shown);
        let summary = screen_row(&screen, &screens);
        assert_eq!(summary.level, 70);
        assert_eq!(summary.name, "Стол");
        assert_eq!(summary.title, "Стол · Затемнение");
    }
    #[test]
    fn mute_retries_are_idempotent_until_confirmed() {
        for key in ["in:mic", "out:speakers"] {
            let mut device = row(&item(key, "Audio", 45));
            for muted in [false, true] {
                device.muted = muted;
                for _ in 0..2 {
                    let request = audio_request(&device, true, 0);
                    assert_eq!(request.action, "mute-set");
                    assert_eq!(request.key, key);
                    assert_eq!(request.value, i32::from(!muted));
                    assert_eq!(device.muted, muted);
                }
            }
        }
    }
    #[test]
    fn new_default_output_moves_first_after_pending_volume_drag() {
        let mut a = row(&item("out:a", "A", 60));
        let mut b = row(&item("out:b", "B", 75));
        let mut mic = row(&item("in:mic", "Mic", 40));
        a.output = true;
        b.output = true;
        mic.primary = true;
        let current: ModelRc<Device> =
            Rc::new(VecModel::from(vec![a.clone(), mic.clone(), b.clone()])).into();
        b.primary = true;
        let next = vec![b, mic, a];
        sync(current.clone(), next.clone(), false, |_| panic!("drag"));
        assert_eq!(current.row_data(0).unwrap().key, "out:a");
        let mut changed = false;
        sync(current, next, true, |model| {
            changed = true;
            assert_eq!(model.row_data(0).unwrap().key, "out:b");
        });
        assert!(changed);
    }
    #[test]
    fn poll_changes_values_without_replacing_controls() {
        let left = row(&item("ddc:left", "Monitor", 100));
        let right = row(&item("ddc:right", "Monitor", 55));
        let current: ModelRc<Device> =
            Rc::new(VecModel::from(vec![left.clone(), right.clone()])).into();
        let mut new = left.clone();
        new.level = 75;
        sync(current.clone(), vec![right, new], false, |_| {
            panic!("replaced model during drag")
        });
        let first = current.row_data(0).unwrap();
        assert_eq!(first.key, "ddc:left");
        assert_eq!(first.level, 75);
        assert_ne!(first.name, current.row_data(1).unwrap().name);
        let mut changed = false;
        sync(current, vec![left], false, |next| {
            changed = true;
            assert_eq!(next.row_count(), 1);
        });
        assert!(changed);
    }
}
