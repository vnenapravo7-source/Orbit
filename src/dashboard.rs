//! The inspector controls existing workers. The monitor and battery cards also start their worker.
use super::*;
use std::io::{BufRead, BufReader, Read, Write};
use std::sync::mpsc::{sync_channel, SyncSender};
use std::sync::Mutex;
use std::time::Instant;

const FEATURED: [&str; 4] = ["audio", "brightness", "battery", "camera"];

pub(super) fn workspace(id: &str) -> bool {
    native(id) || id == "camera"
}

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
fn visible_card(module: &&Module) -> bool {
    !matches!(module.0, "tasks" | "trace")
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
        let mut current = Card::default();
        let mut active = 0;
        let mut cards = Vec::new();
        let mut featured = vec![Card::default(); FEATURED.len()];
        let mut detail = Card::default();
        for m in CATALOG.iter().filter(visible_card) {
            let on = self.active(m.0);
            active += i32::from(on);
            let card = Card {
                id: m.0.into(),
                title: title(m).into(),
                info: m.2.into(),
                size: packages::size(m.0).into(),
                active: on,
                error: self.module_errors.get(m.0).map_or("", String::as_str).into(),
                installed: installed(m.0),
                removable: !on && storage::removable(&self.db.0, m.0),
                stopping: self.stopping.contains_key(m.0),
                installing: self.installing.contains(m.0),
                ready: packages::expected(m.0).is_some(),
                running: self.workers.contains_key(m.0),
            };
            if let Some(i) = FEATURED.iter().position(|&id| id == m.0) {
                featured[i] = card.clone();
            }
            if page == m.0 && workspace(m.0) {
                current = card.clone();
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
        ui.set_total(CATALOG.iter().filter(visible_card).count() as i32);
        ui.set_capture_active(self.active("capture"));
        ui.set_cards(Rc::new(VecModel::from(cards)).into());
        ui.set_featured(Rc::new(VecModel::from(featured)).into());
        ui.set_selected_keys(
            Rc::new(VecModel::from(shortcuts::for_card(&self.db, &detail.id))).into(),
        );
        ui.set_selection(detail);
        ui.set_workspace_card(current);
        self.refresh_quick(ui);
    }

    pub(super) fn appearance(&self, ui: &Hub) {
        let mint = true;
        ui.set_mint(mint);
        ui.set_matrix(self.pref("matrix", 0) == 1);
        ui.set_columns(
            self.pref(if mint { "mint-columns" } else { "columns" }, 3)
                .clamp(2, 4),
        );
        ui.set_overview(self.pref("overview", 0) != 0);
        ui.set_dark(self.pref("dark", 0) != 0);
        ui.global::<Theme>().set_motion(platform::client_animations());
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
        if matches!(id, "desktop" | "studio" | "preview" | "convert" | "history" | "weather") {
            return Ok(());
        }
        if id=="clicker" { clicker_settings::load(ui)?; }
        if ui.get_selection().id != id {
            self.close_card(ui);
            ui.set_selection(Card {
                id: id.into(),
                ..Card::default()
            });
            ui.set_status("".into());
            self.catalog(ui);
            if matches!(id, "brightness" | "battery") && packages::installed(id) {
                self.enable_module(ui, id)?;
            }
        }
        if self.active(id) {
            if id == "battery" {
                if let Some(widget) = &self.charge {
                    widget.arm(&self.db);
                }
            }
            if id == "brightness" {
                self.refresh_displays_on_open(ui);
            } else if native(id) {
                self.request(ui, id, Request::default());
            } else if id == "camera" {
                self.panel.info()?;
            }
        }
        Ok(())
    }

    pub(super) fn close_card(&mut self, ui: &Hub) {
        ui.set_display_edit_open(false);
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
        ("home", "favorites") => Some(b'Q'),
        ("clicker", "clear-point") => Some(b'U'),
        ("studio", "start") => Some(b'R'),
        ("studio", "last") => Some(b'L'),
        ("studio", "folder") => Some(b'F'),
        ("studio", "screen") => Some(b'S'),
        ("studio", "window") => Some(b'W'),
        ("studio", "region") => Some(b'A'),
        ("studio", "quality") => Some(b'Q'),
        ("studio", "rate") => Some(b'H'),
        ("studio", "camera") => Some(b'C'),
        ("studio", "microphone") => Some(b'M'),
        ("studio", "system") => Some(b'U'),
        ("studio", "pause") | ("clicker", "point") => Some(b'P'),
        ("timer", "presets") => Some(b'T'),
        ("timer", "cards") => Some(b'C'),
        ("voice", "speech") => Some(b'D'),
        ("voice", "layout") => Some(b'L'),
        ("voice", "translation") => Some(b'T'),
        ("voice", "cancel") | ("studio" | "clicker", "stop") => Some(b'X'),
        _ => None,
    }
}

// One short bounded queue per opted-in worker. A slow or blocked child must
// never stall the GUI, replay old clicks or accept an arbitrary byte.
struct Commands {
    pid: u32,
    tx: SyncSender<(Vec<u8>, Instant)>,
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
        let (tx, rx) = sync_channel::<(Vec<u8>, Instant)>(2);
        let live = Arc::new(AtomicBool::new(true));
        let running = live.clone();
        std::thread::Builder::new()
            .name("catalog-actions".into())
            .spawn(move || {
                for (packet, when) in rx {
                    if !running.load(Ordering::Acquire) {
                        break;
                    }
                    if when.elapsed() > Duration::from_secs(1) {
                        continue;
                    }
                    if input.write_all(&packet).is_err() {
                        break;
                    }
                }
            })
            .map_err(err)?;
        Ok(Self {
            pid: child.id(),
            tx,
            live,
        })
    }
}

const MAX_HOME_PACKET: u64 = 65536;
const MAX_HOME_ROWS: usize = 32;

#[derive(serde::Deserialize, PartialEq, Eq, Clone)]
struct HomeFavorite {
    id: String,
    title: String,
    location: String,
    mode: u8,
    ready: bool,
    #[serde(default)]
    color: bool,
}

fn valid_favorite(row: &HomeFavorite) -> bool {
    row.id.len() == 64
        && row
            .id
            .bytes()
            .all(|c| c.is_ascii_digit() || (b'A'..=b'F').contains(&c))
        && row.mode <= 4
        && !row.title.trim().is_empty()
        && row
            .title
            .chars()
            .chain(row.location.chars())
            .all(|c| !c.is_control())
        && row.title.chars().count() <= 128
        && row.location.chars().count() <= 128
}

fn home_snapshot(data: &[u8]) -> Option<Vec<HomeFavorite>> {
    let rows = serde_json::from_slice::<Vec<HomeFavorite>>(data).ok()?;
    let mut keys = HashSet::new();
    (rows.len() <= MAX_HOME_ROWS
        && rows
            .iter()
            .all(|row| valid_favorite(row) && keys.insert(&row.id)))
    .then_some(rows)
}

fn home_packet(row: &HomeFavorite, value: i32) -> Option<Vec<u8>> {
    if !row.ready {
        return None;
    }
    let code = match (row.mode, value) {
        (0 | 3, 1) => '1',
        (1 | 3, 0) => '0',
        (2, 2) => 'S',
        (_, 10..=15) if row.color => (b'A' + (value - 10) as u8) as char,
        _ => return None,
    };
    Some(format!("J{code}{}\n", row.id).into_bytes())
}

type HomeFeed = Arc<Mutex<Vec<HomeFavorite>>>;

fn read_home(worker: &mut Child) -> Result<HomeFeed, String> {
    let output = worker
        .stdout
        .take()
        .ok_or("Недоступны данные Умного дома")?;
    let shared = HomeFeed::default();
    let publisher = shared.clone();
    std::thread::Builder::new()
        .name("smart-home-card".into())
        .spawn(move || {
            let mut output = BufReader::new(output);
            let mut line = Vec::new();
            loop {
                line.clear();
                match (&mut output)
                    .take(MAX_HOME_PACKET + 1)
                    .read_until(b'\n', &mut line)
                {
                    Ok(size)
                        if size > 0 && size as u64 <= MAX_HOME_PACKET && line.ends_with(b"\n") =>
                    {
                        if let Ok(mut rows) = publisher.lock() {
                            *rows = home_snapshot(&line).unwrap_or_default();
                        }
                    }
                    _ => break,
                }
            }
            if let Ok(mut rows) = publisher.lock() {
                rows.clear();
            }
        })
        .map_err(err)?;
    Ok(shared)
}

#[derive(Default)]
pub(super) struct Panel {
    camera: Option<quick_camera::QuickCamera>,
    channels: HashMap<String, Commands>,
    home: Option<HomeFeed>,
    shown_home: Vec<HomeFavorite>,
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
            let commands = Commands::attach(worker)?;
            if id == "home" {
                self.home = Some(read_home(worker)?);
            }
            self.channels.insert(id.into(), commands);
        }
        Ok(())
    }

    pub(super) fn detach(&mut self, ui: &Hub, id: &str) {
        self.channels.remove(id);
        if id == "home" {
            self.home = None;
            self.shown_home.clear();
            ui.set_home_favorites(Default::default());
        }
        if id == "camera" {
            self.stop_preview(ui);
            self.camera = None;
            ui.set_camera_active(false);
            ui.set_camera_frame(false);
            ui.set_camera_blur(0);
            ui.set_camera_power(-1);
            ui.set_camera_rvm(false);
            ui.set_camera_note("".into());
        }
    }

    pub(super) fn send(&self, ui: &Hub, id: &str, action: &str) -> Status {
        let byte = command(id, action).ok_or("Действие недоступно")?;
        let channel = self.channels.get(id).ok_or("Сначала включите модуль")?;
        if matches!(id, "home" | "timer")
            || id == "voice" && action != "cancel"
            || id == "studio" && !matches!(action, "pause" | "stop" | "system")
        {
            packages::pass_activation(channel.pid);
        }
        let tx = channel.tx.clone();
        let send = move || {
            tx.try_send((vec![byte], Instant::now()))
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

    pub(super) fn home_command(&self, key: &str, value: i32) -> Status {
        let feed = self.home.as_ref().ok_or("Сначала включите Умный дом")?;
        let rows = feed.lock().map_err(err)?;
        let row = rows
            .iter()
            .find(|row| row.id == key && row.ready)
            .ok_or("Команда сейчас недоступна.")?;
        let packet = home_packet(row, value).ok_or("Состояние изменилось. Обновите команду.")?;
        self.channels
            .get("home")
            .ok_or("Сначала включите Умный дом")?
            .tx
            .try_send((packet, Instant::now()))
            .map_err(|_| "Умный дом занят. Повторите действие.".to_string())
    }

    pub(super) fn home_auth(&self, key: &str, remember: bool) -> Status {
        let token = key.trim();
        if token.is_empty() || token.len() > 4096 ||
            !token.bytes().all(|c| (33..=126).contains(&c) && c != b'"' && c != b'\\') {
            return Err("Вставьте OAuth-токен без пробелов.".into());
        }
        let packet = format!("K{}{token}\n", u8::from(remember)).into_bytes();
        self.channels.get("home").ok_or("Сначала включите Умный дом")?
            .tx.try_send((packet, Instant::now()))
            .map_err(|_| "Умный дом занят. Повторите действие.".into())
    }

    fn sync_home(&mut self, ui: &Hub) {
        let Some(feed) = &self.home else { return };
        let Ok(rows) = feed.lock() else { return };
        if *rows == self.shown_home {
            return;
        }
        let model = rows
            .iter()
            .map(|row| Device {
                key: row.id.as_str().into(),
                title: row.title.as_str().into(),
                detail: row.location.as_str().into(),
                level: i32::from(row.mode),
                included: row.ready,
                symbol: i32::from(row.color),
                ..Default::default()
            })
            .collect::<Vec<_>>();
        self.shown_home = rows.clone();
        drop(rows);
        ui.set_home_favorites(std::rc::Rc::new(VecModel::from(model)).into());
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
        if !Self::camera_visible(ui) {
            return Err("Сначала включите модуль камеры.".into());
        }
        if key == "preview" && v == 0 {
            self.stop_preview(ui);
            return Ok(());
        }
        let packet = match key {
            "snapshot" if v == 0 && self.preview && ui.get_preview_valid() => "snapshot".into(),
            "preview" if v == 1 => "preview=1".to_string(),
            "rvm" if v == 0 || v == 1 => format!("rvm={v}"),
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

    fn camera_visible(ui: &Hub) -> bool {
        match ui.get_page().as_str() {
            "camera" => ui.get_workspace_card().active,
            "" | "active" => {
                let selection = ui.get_selection();
                selection.id == "camera" && selection.active
            }
            _ => false,
        }
    }

    pub(super) fn tick(&mut self, ui: &Hub, tick: u64) {
        if ui.get_selection().id == "home" {
            self.sync_home(ui);
        }
        if !ui.window().is_visible() || ui.window().is_minimized() || !Self::camera_visible(ui) {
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
        ui.set_camera_rvm(sample.rvm);
        if sample.status == 1 || sample.status == 4 || sample.status == 5 {
            self.stop_preview(ui);
        }
        let dimensions = match sample.rgb.len() {
            172800 => Some((320, 180)),
            1555200 => Some((960, 540)),
            _ => None,
        };
        let frame = dimensions
            .filter(|_| self.preview && sample.preview && sample.active && sample.status == 0);
        ui.set_preview_valid(frame.is_some());
        if let Some((width, height)) = frame {
            let pixels = slint::SharedPixelBuffer::<slint::Rgb8Pixel>::clone_from_slice(
                &sample.rgb,
                width,
                height,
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
            7 => "Откройте настройки фона, чтобы загрузить маску RVM.",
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
    fn catalog_rejects_unspecified_and_raw_commands() {
        for m in CATALOG {
            assert_eq!(command(m.0, "start"), (m.0 == "studio").then_some(b'R'));
            assert_eq!(command(m.0, ""), None);
            assert_eq!(command(m.0, "X"), None);
        }
        assert_eq!(command("clicker", "point"), Some(b'P'));
        assert_eq!(command("capture", "region"), Some(b'S'));
        assert_eq!(command("capture", "window"), Some(b'W'));
        assert_eq!(command("studio", "pause"), Some(b'P'));
        assert_eq!(command("voice", "cancel"), Some(b'X'));
    }

    #[test]
    fn home_favorites_reject_invalid_rows_and_commands() {
        let key = "A".repeat(64);
        let row =
            serde_json::json!({"id":key,"title":"Свет","location":"Кухня","mode":0,"ready":true});
        let mut rows = home_snapshot(&serde_json::to_vec(&[&row]).unwrap()).unwrap();
        assert_eq!(
            home_packet(&rows[0], 1).unwrap(),
            format!("J1{key}\n").into_bytes()
        );
        assert!(home_packet(&rows[0], 2).is_none());
        rows[0].ready = false;
        assert!(home_packet(&rows[0], 1).is_none());
        assert!(home_snapshot(&serde_json::to_vec(&[&row, &row]).unwrap()).is_none());
        let mut invalid = row;
        invalid["id"] = "K".repeat(64).into();
        assert!(home_snapshot(&serde_json::to_vec(&[invalid]).unwrap()).is_none());
    }
}
