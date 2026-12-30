//! The inspector controls existing workers. Merely selecting a card is passive.
use super::*;
use std::io::Write;
use std::sync::mpsc::{sync_channel, SyncSender};
use std::time::Instant;

const FEATURED: [&str; 4] = ["audio", "brightness", "battery", "camera"];

fn category(id: &str) -> i32 {
    match id {
        "audio" | "battery" | "brightness" | "camera" | "cooling" | "home" => 2,
        "capture" | "studio" | "preview" | "convert" | "voice" => 3,
        "desktop" | "wall" | "pets" | "cat" => 5,
        _ => 4,
    }
}

fn matches_filter(id: &str, active: bool, filter: i32) -> bool {
    match filter {
        0 => true,
        1 => active,
        n => category(id) == n,
    }
}

fn title(m: &Module) -> &'static str {
    match m.0 {
        "audio" => "Аудиохаб",
        "brightness" => "Мониторы",
        _ => m.1,
    }
}

fn order(id: &str) -> usize {
    FEATURED.iter().position(|&s| s == id).unwrap_or(match id {
        "capture" => 4,
        "studio" => 5,
        "voice" => 6,
        "preview" => 7,
        _ => 8,
    })
}

impl State {
    pub(super) fn catalog(&self, ui: &Hub) {
        let q = ui.get_query().trim().to_lowercase();
        let page = ui.get_page();
        let filter = if page == "active" {
            1
        } else {
            ui.get_category()
        };
        let selected = ui.get_selection().id;
        let mut active = 0;
        let mut cards = Vec::new();
        let mut featured = vec![Card::default(); FEATURED.len()];
        let mut detail = Card::default();
        for m in CATALOG.iter().filter(|module| module.0 != "tasks") {
            let on = self.active(m.0);
            active += i32::from(on);
            let card = Card {
                id: m.0.into(),
                title: title(m).into(),
                info: m.2.into(),
                size: packages::size(m.0).into(),
                active: on,
                installed: installed(m.0),
                removable: !on && storage::removable(&self.db.0, m.0),
                stopping: self.stopping.contains_key(m.0),
                installing: self.installing.contains(m.0),
                ready: packages::expected(m.0).is_some(),
            };
            if let Some(i) = FEATURED.iter().position(|&id| id == m.0) {
                featured[i] = card.clone();
            }
            if selected == m.0 {
                detail = card.clone();
            }
            if matches_filter(m.0, on, filter)
                && (q.is_empty()
                    || format!("{} {} {} {} {}", m.0, m.1, title(m), m.2, m.3)
                        .to_lowercase()
                        .contains(&q))
            {
                cards.push(card);
            }
        }
        match ui.get_sort_order() {
            1 => cards.sort_by_key(|m| m.title.to_lowercase()),
            2 => cards.sort_by_key(|m| (!m.active, !m.installed, order(&m.id))),
            _ => cards.sort_by_key(|m| order(&m.id)),
        }
        ui.set_count(active);
        ui.set_total(CATALOG.iter().filter(|module| module.0 != "tasks").count() as i32);
        ui.set_capture_active(self.active("capture"));
        ui.set_cards(Rc::new(VecModel::from(cards)).into());
        ui.set_featured(Rc::new(VecModel::from(featured)).into());
        ui.set_selected_keys(
            Rc::new(VecModel::from(shortcuts::for_card(&self.db, &detail.id))).into(),
        );
        ui.set_selection(detail);
        self.refresh_quick(ui);
    }

    pub(super) fn appearance(&self, ui: &Hub) {
        let mint = self.pref("mint", 0) == 1;
        ui.set_mint(mint);
        ui.set_matrix(self.pref("matrix", 0) == 1);
        ui.set_top_tabs(
            self.pref(if mint { "mint-tabs" } else { "top-tabs" }, i32::from(mint)) == 1,
        );
        ui.set_columns(
            self.pref(if mint { "mint-columns" } else { "columns" }, 3)
                .clamp(2, 4),
        );
        ui.set_overview(self.pref("overview", 1) != 0);
        ui.set_dark(self.pref("dark", 0) != 0);
        self.theme.publish(ui.get_dark(), mint, ui.get_matrix());
        self.fly.set_mint(mint);
        self.fly.set_matrix(ui.get_matrix());
        self.fly.set_night(ui.get_dark());
        if let Some(c) = &self.charge {
            c.update(
                &self.db,
                self.cache.get("battery").map_or(&[], Vec::as_slice),
            );
        }
    }

    pub(super) fn select_card(&mut self, ui: &Hub, id: &str) -> Status {
        if !matches!(ui.get_page().as_str(), "" | "active") {
            return Ok(());
        }
        if id.is_empty() {
            self.close_card(ui);
            return Ok(());
        }
        if !CATALOG.iter().any(|m| m.0 == id) {
            return Err("Нет такой карточки".into());
        }
        if ui.get_selection().id != id {
            self.close_card(ui);
            ui.set_selection(Card {
                id: id.into(),
                ..Card::default()
            });
            ui.set_status("".into());
            self.catalog(ui);
        }
        if self.active(id) {
            if native(id) {
                self.request(ui, id, Request::default());
            } else if id == "camera" {
                self.panel.info()?;
            }
        }
        Ok(())
    }

    pub(super) fn close_card(&mut self, ui: &Hub) {
        self.panel.stop_preview(ui);
        ui.set_detail_y(0.0);
        ui.set_selection(Card::default());
        ui.set_removal("".into());
    }
}

fn command(id: &str, key: &str) -> Option<u8> {
    match (id, key) {
        ("capture", "region") => Some(b'S'),
        ("capture", "window") => Some(b'W'),
        ("capture", "screen") => Some(b'M'),
        ("capture", "all") => Some(b'F'),
        ("studio", "pause") | ("clicker", "point") => Some(b'P'),
        ("voice", "cancel") | ("studio" | "clicker", "stop") => Some(b'X'),
        _ => None,
    }
}

// One short bounded queue per opted-in worker. A slow or blocked child must
// never stall the GUI, replay old clicks or accept an arbitrary byte.
struct Commands {
    tx: SyncSender<(u8, Instant)>,
    live: Arc<AtomicBool>,
}
impl Drop for Commands {
    fn drop(&mut self) {
        self.live.store(false, Ordering::Release);
    }
}
impl Commands {
    fn attach(child: &mut Child) -> Result<Self, String> {
        let mut input = child.stdin.take().ok_or("Недоступен канал модуля")?;
        let (tx, rx) = sync_channel::<(u8, Instant)>(2);
        let live = Arc::new(AtomicBool::new(true));
        let running = live.clone();
        std::thread::Builder::new()
            .name("catalog-actions".into())
            .spawn(move || {
                for (byte, when) in rx {
                    if !running.load(Ordering::Acquire) {
                        break;
                    }
                    if when.elapsed() > Duration::from_secs(1) {
                        continue;
                    }
                    if input.write_all(&[byte]).is_err() {
                        break;
                    }
                }
            })
            .map_err(err)?;
        Ok(Self { tx, live })
    }
}

#[derive(Default)]
pub(super) struct Panel {
    camera: Option<quick_camera::QuickCamera>,
    channels: HashMap<String, Commands>,
    preview: bool,
    next_info: u64,
}

impl Panel {
    pub(super) fn attach(&mut self, id: &str, worker: &mut Child) -> Status {
        if id == "camera" {
            let camera = quick_camera::QuickCamera::attach(worker)?;
            debug_assert_eq!(camera.pid, worker.id());
            self.camera = Some(camera);
            self.next_info = 0;
        } else if packages::accepts_actions(id) {
            self.channels.insert(id.into(), Commands::attach(worker)?);
        }
        Ok(())
    }

    pub(super) fn detach(&mut self, ui: &Hub, id: &str) {
        self.channels.remove(id);
        if id == "camera" {
            self.stop_preview(ui);
            self.camera = None;
            ui.set_camera_active(false);
            ui.set_camera_frame(false);
            ui.set_camera_blur(0);
            ui.set_camera_power(-1);
            ui.set_camera_note("".into());
        }
    }

    pub(super) fn send(&self, ui: &Hub, id: &str, action: &str) -> Status {
        let byte = command(id, action).ok_or("Действие недоступно")?;
        let tx = self
            .channels
            .get(id)
            .ok_or("Сначала включите модуль")?
            .tx
            .clone();
        let send = move || {
            tx.try_send((byte, Instant::now()))
                .map_err(|_| "Модуль занят. Повторите действие.".to_string())
        };
        if id == "capture" {
            ui.window().set_minimized(true);
            let weak = ui.as_weak();
            slint::Timer::single_shot(Duration::from_millis(240), move || {
                if let Some(ui) = weak.upgrade() {
                    if ui.window().is_minimized() {
                        if let Err(e) = send() {
                            ui.window().set_minimized(false);
                            ui.set_status(e.into());
                        }
                    }
                }
            });
            Ok(())
        } else {
            send()
        }
    }

    fn info(&self) -> Status {
        self.camera
            .as_ref()
            .ok_or("Камера ещё запускается")?
            .send("info")
    }

    pub(super) fn stop_preview(&mut self, ui: &Hub) {
        if self.preview {
            self.preview = false;
            if let Some(camera) = &self.camera {
                if let Err(e) = camera.send("preview=0") {
                    ui.set_status(e.into());
                }
            }
        }
        ui.set_preview_wanted(false);
        ui.set_preview_valid(false);
        ui.set_thumbnail(Default::default());
        ui.set_camera_note("".into());
    }
    pub(super) fn change(&mut self, ui: &Hub, key: &str, v: i32) -> Status {
        if ui.get_selection().id != "camera" || !ui.get_selection().active {
            return Err("Сначала включите модуль камеры.".into());
        }
        if key == "preview" && v == 0 {
            self.stop_preview(ui);
            return Ok(());
        }
        let packet = match key {
            "preview" if v == 1 => "preview=1".to_string(),
            "frame" if v == 0 || v == 1 => format!("frame={v}"),
            "blur" if v == -2 => "blur=on".into(),
            "power" if v == -2 => "power=on".into(),
            "blur" if v == 0 || (5..=100).contains(&v) => format!("blur={v}"),
            "power" if v == -1 => "power=off".into(),
            "power" if (0..=100).contains(&v) => format!("power={v}"),
            _ => return Err("Неверная настройка камеры.".into()),
        };
        let camera = self.camera.as_ref().ok_or("Камера ещё запускается")?;
        camera.send(&packet)?;
        ui.set_camera_note("".into());
        if key == "preview" {
            self.preview = true;
            ui.set_preview_wanted(true);
        }
        // Do not display a cached raw preview after the user requested privacy.
        if key == "blur" && v != 0 && ui.get_camera_blur() == 0 {
            ui.set_thumbnail(Default::default());
            ui.set_preview_valid(false);
        }
        Ok(())
    }

    pub(super) fn tick(&mut self, ui: &Hub, tick: u64) {
        if !ui.window().is_visible()
            || ui.window().is_minimized()
            || ui.get_selection().id != "camera"
            || !ui.get_selection().active
            || !matches!(ui.get_page().as_str(), "" | "active")
        {
            if self.preview {
                self.stop_preview(ui);
            }
            return;
        }
        let Some(camera) = &self.camera else {
            return;
        };
        if !self.preview && tick >= self.next_info {
            self.next_info = tick.saturating_add(15);
            if let Err(e) = camera.send("info") {
                ui.set_camera_note(e.into());
                return;
            }
        }
        let Some(sample) = camera.latest() else {
            return;
        };
        ui.set_camera_active(sample.active);
        ui.set_camera_frame(sample.frame);
        ui.set_camera_blur(sample.blur);
        ui.set_camera_power(sample.power);
        if sample.status == 1 || sample.status == 4 || sample.status == 5 {
            self.stop_preview(ui);
        }
        let valid = self.preview
            && sample.preview
            && sample.active
            && sample.status == 0
            && sample.rgb.len() == 320 * 180 * 3;
        ui.set_preview_valid(valid);
        if valid {
            let pixels = slint::SharedPixelBuffer::<slint::Rgb8Pixel>::clone_from_slice(
                &sample.rgb,
                320,
                180,
            );
            ui.set_thumbnail(slint::Image::from_rgb8(pixels));
        } else {
            ui.set_thumbnail(Default::default());
        }
        let note = match sample.status {
            1 => "Камера недоступна. Проверьте устройство в окне камеры.",
            2 => "Откройте камеру и загрузите модель в разделе «Фон».",
            3 => "Для автокадрирования загрузите модель в разделе «Кадр и движение».",
            4 => "Изображение скрыто. Проверьте настройки в окне камеры.",
            5 => "Не удалось изменить настройку. Откройте окно камеры.",
            6 => "Ожидаем обработанный кадр…",
            _ => "",
        };
        if !note.is_empty() || sample.status == 0 && ui.get_camera_note().starts_with("Ожидаем")
        {
            ui.set_camera_note(note.into());
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn every_module_in_one_group_and_one_active_filter() {
        for m in CATALOG {
            assert_eq!(
                (2..=5).filter(|&n| matches_filter(m.0, false, n)).count(),
                1
            );
            assert!(matches_filter(m.0, true, 0) && matches_filter(m.0, true, 1));
            assert!(!matches_filter(m.0, false, 1));
        }
        for (i, key) in FEATURED.iter().enumerate() {
            assert_eq!(order(key), i);
        }
    }
    #[test]
    fn catalog_commands_do_not_activate_recorders() {
        for m in CATALOG {
            assert_eq!(command(m.0, "start"), None);
            assert_eq!(command(m.0, ""), None);
            assert_eq!(command(m.0, "X"), None);
        }
        assert_eq!(command("clicker", "point"), Some(b'P'));
        assert_eq!(command("capture", "region"), Some(b'S'));
        assert_eq!(command("capture", "window"), Some(b'W'));
        assert_eq!(command("studio", "pause"), Some(b'P'));
        assert_eq!(command("voice", "cancel"), Some(b'X'));
    }
}
