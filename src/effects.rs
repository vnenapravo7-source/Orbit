mod response;
use super::*;
use response::draw_response;
use slint::SharedString;
use std::io::{BufRead, Write};

use hub::equalizer::{HIGH_PASS, NOTCH, PEAK, SLOTS};

fn values<const N: usize>(list: slint::ModelRc<i32>) -> [i32; N] {
    std::array::from_fn(|i| list.row_data(i).unwrap_or_default())
}
fn array<const N: usize>(input: [i32; N]) -> slint::ModelRc<i32> {
    Rc::new(VecModel::from(input.to_vec())).into()
}
fn profile(ui: &Hub) -> Profile {
    Profile {
        bands: values::<10>(ui.get_gains()).map(|g| g as f64 / 10.),
        hz: values::<10>(ui.get_freqs()).map(|n| n as f64 / 10.),
        q: values(ui.get_widths()),
        shape: values::<10>(ui.get_shapes()).map(|k| k.clamp(0, 6) as u8),
        quick: values(ui.get_quick()),
        denoise: ui.get_noise(),
        compression: ui.get_compression(),
        gate: ui.get_gate(),
        preamp: ui.get_preamp(),
        bypass: ui.get_bypass(),
    }
}
fn apply(ui: &Hub, p: Profile) {
    ui.set_gains(array(p.bands.map(|v| (v * 10.).round() as i32)));
    ui.set_freqs(array(p.hz.map(|v| (v * 10.).round() as i32)));
    ui.set_widths(array(p.q));
    ui.set_shapes(array(p.shape.map(i32::from)));
    ui.set_quick(array(p.quick));
    ui.set_noise(p.denoise);
    ui.set_compression(p.compression);
    ui.set_gate(p.gate);
    ui.set_preamp(p.preamp);
    ui.set_bypass(p.bypass);
    ui.set_response(draw_response(&p));
    ui.set_point_count(p.shape.iter().filter(|&&k| k > 0).count() as i32);
    ui.set_selected_band(
        p.shape
            .iter()
            .enumerate()
            .min_by_key(|(i, k)| if **k > 0 { i.abs_diff(5) } else { 100 })
            .map_or(0, |(i, _)| i) as i32,
    );
}
fn preset(n: i32) -> Profile {
    let bands = match n {
        1 => [4, 6, 5, 3, 1, 0, -1, -1, 1, 1],
        2 => [-8, -5, -4, -2, 0, 2, 3, 4, 1, 0],
        3 => [-5, -3, -1, 0, 1, 2, 3, 4, 3, 2],
        4 => [3, 4, 2, 0, -1, 1, 3, 2, 1, 2],
        5 => [-6, -4, -2, 0, 2, 3, 2, 0, -1, -2],
        _ => [0; 10],
    };
    Profile {
        bands: bands.map(f64::from),
        compression: if n == 5 { 80 } else { 0 },
        preamp: -*bands.iter().max().unwrap(),
        shape: if n == 0 {
            [1, 0, 1, 0, 1, 1, 0, 1, 0, 1]
        } else {
            [PEAK; 10]
        },
        ..Default::default()
    }
}
fn preset_index(p: &Profile, saved: Option<&Profile>) -> i32 {
    if saved.is_some_and(|s| {
        let mut current = p.clone();
        current.bypass = s.bypass;
        &current == s
    }) {
        return 6;
    }
    (0..6)
        .find(|n| {
            let template = preset(*n);
            template.bands == p.bands
                && template.shape == p.shape
                && template.hz == p.hz
                && template.q == p.q
                && template.quick == p.quick
                && template.preamp == p.preamp
                && template.compression == p.compression
        })
        .unwrap_or(-1)
}
fn band(key: &str) -> Result<usize, String> {
    key.parse::<usize>()
        .ok()
        .filter(|&i| i < SLOTS)
        .ok_or_else(|| "Неизвестная точка".into())
}
fn title(
    key: &str,
    mut devices: impl Iterator<Item = Device>,
) -> Result<slint::SharedString, String> {
    if key == "global" {
        return Ok("Общий EQ · Gaming и Chat".into());
    }
    devices
        .find(|d| d.key == key && (key.starts_with("out:") || key.starts_with("in:")))
        .map(|d| d.title)
        .ok_or_else(|| "Устройство отключено".into())
}
impl State {
    pub fn eq_status(&self, ui: &Hub) {
        let active = &self.router.status.active;
        let message = if ui.get_bypass() {
            "Обработка отключена. Настройки сохранены."
        } else if self.router.status.attached && ui.get_mic() {
            if active[2] == self.eq || self.selected_bus() == Some(2) {
                "Выберите sTools Microphone в приложении для звонков, чтобы передавать обработанный голос."
            } else {
                "Микрофон сохранён в профиле. Выберите его первым в маршруте «Микрофон»."
            }
        } else if self.router.status.attached {
            if self.eq == "global"
                || active.iter().take(2).any(|k| k == &self.eq)
                || self.selected_bus().is_some()
            {
                "EQ действует в Gaming и Chat на выбранных выходах. Приложения показаны под выбранным устройством."
            } else {
                "Чтобы применить EQ, выберите этот выход в Gaming или Chat."
            }
        } else if ui.get_mic() {
            "Сравнение работает здесь. Для звонков включите виртуальный микрофон в разделе «Маршруты»."
        } else {
            "Профиль сохранится автоматически. Для обработки звука включите виртуальные устройства в «Маршрутах»."
        };
        ui.set_status(message.into());
    }
    fn selected_bus(&self) -> Option<usize> {
        self.cache
            .get("audio")?
            .iter()
            .find(|r| r.0 == self.eq)
            .and_then(|r| hub::routes::virtual_id(&r.1))
    }
    fn saved_presets(&self) -> Result<Vec<(String, Profile)>, String> {
        let read = |key: String| -> Result<Option<String>, String> {
            self.db
                .0
                .query_row(
                    "SELECT (SELECT data FROM profiles WHERE device=?)",
                    [key],
                    |row| row.get(0),
                )
                .map_err(err)
        };
        if let Some(raw) = read(format!("presets:{}", self.eq))? {
            return serde_json::from_str(&raw).map_err(err);
        }
        let legacy = read(format!("user:{}", self.eq))?
            .map(|raw| serde_json::from_str(&raw).map_err(err))
            .transpose()?;
        Ok(legacy
            .into_iter()
            .map(|p| ("Мой пресет".into(), p))
            .collect())
    }
    fn show_presets(&self, ui: &Hub) {
        let names = ["Ровно", "Бас", "Голос", "Игры", "Кино", "Ночь"]
            .into_iter()
            .chain(self.eq_saved.iter().map(|(name, _)| name.as_str()))
            .map(SharedString::from)
            .collect::<Vec<_>>();
        ui.set_eq_presets(Rc::new(VecModel::from(names)).into());
    }
    fn current_preset(&self, p: &Profile) -> i32 {
        self.eq_saved
            .iter()
            .position(|(_, saved)| preset_index(p, Some(saved)) == 6)
            .map_or_else(|| preset_index(p, None), |index| 6 + index as i32)
    }
    pub fn flush_profile(&mut self) -> Status {
        if let Some((id, json, _)) = &self.last_profile {
            self.db
                .0
                .execute("INSERT OR REPLACE INTO profiles VALUES(?,?)", [id, json])
                .map_err(err)?;
            self.last_profile = None;
        }
        Ok(())
    }
    pub fn edit(&mut self, ui: &Hub, key: &str) -> Status {
        if self.workers.contains_key("stream") {
            self.stop_stream(ui);
        }
        let name = title(key, ui.get_devices().iter())?;
        self.flush_profile()?;
        self.eq = key.into();
        let cfg: Option<String> = self
            .db
            .0
            .query_row(
                "SELECT (SELECT data FROM profiles WHERE device=?)",
                [key],
                |r| r.get(0),
            )
            .map_err(err)?;
        let p = match cfg {
            Some(json) => serde_json::from_str(&json).map_err(err)?,
            None => {
                let mut initial = preset(0);
                for i in 0..5 {
                    let gain = self.pref(&format!("{key}/{i}"), 0);
                    if gain != 0 {
                        initial.shape[2 * i + 1] = PEAK;
                        initial.bands[2 * i + 1] = gain.clamp(-12, 12) as f64;
                    }
                }
                initial
            }
        };
        self.eq_saved = self.saved_presets()?;
        self.show_presets(ui);
        ui.set_preset_index(self.current_preset(&p));
        apply(ui, p);
        ui.set_eq_title(name);
        ui.set_mic(key.starts_with("in:"));

        ui.set_eq_details(false);
        self.go(ui, "eq")?;
        self.eq_status(ui);
        Ok(())
    }
    pub fn adjust(&mut self, ui: &Hub, action: &str, key: &str, value: i32) -> Status {
        match action {
            "gain" | "freq" | "width" | "shape" => {
                let i = band(key)?;
                match action {
                    "gain" => ui.get_gains().set_row_data(i, value.clamp(-120, 120)),
                    "freq" => ui.get_freqs().set_row_data(i, value.clamp(200, 200000)),
                    "width" => ui.get_widths().set_row_data(i, value.clamp(1, 200)),
                    _ => {
                        let kind = value.clamp(1, NOTCH as i32);
                        ui.get_shapes().set_row_data(i, kind);
                        if kind >= HIGH_PASS as i32 {
                            ui.get_gains().set_row_data(i, 0);
                        }
                    }
                }
            }
            "quick" => {
                let i = band(key)?;
                if i >= 3 {
                    return Err("Нет такой настройки".into());
                }
                ui.get_quick().set_row_data(i, value.clamp(-12, 12));
            }
            "point-add" | "point-move" => {
                let freq = key.parse::<i32>().map_err(err)?.clamp(200, 200000);
                let mut i = ui.get_selected_band() as usize;
                if action == "point-add" {
                    i = ui
                        .get_shapes()
                        .iter()
                        .position(|k| k == 0)
                        .ok_or("Доступно 10 точек. Удалите ненужную правой кнопкой мыши.")?;
                    ui.get_shapes().set_row_data(i, PEAK as i32);
                    ui.get_widths().set_row_data(i, 10);
                    ui.set_selected_band(i as i32);
                    self.eq_status(ui);
                }
                if i >= SLOTS {
                    return Err("Выберите точку".into());
                }
                ui.get_freqs().set_row_data(i, freq);
                if ui.get_shapes().row_data(i).unwrap_or_default() < HIGH_PASS as i32 {
                    ui.get_gains().set_row_data(i, value.clamp(-120, 120));
                }
            }
            "point-del" => {
                let i = band(key)?;
                ui.get_shapes().set_row_data(i, 0);
                ui.set_selected_band(
                    ui.get_shapes().iter().position(|k| k != 0).unwrap_or(0) as i32
                );
                self.eq_status(ui);
            }
            "compression" => ui.set_compression(value.clamp(0, 100)),
            "gate" => ui.set_gate(value.clamp(0, 60)),
            "noise" => ui.set_noise(value.clamp(0, 100)),
            "preamp" => ui.set_preamp(value.clamp(-24, 6)),
            "bypass" => ui.set_bypass(!ui.get_bypass()),
            "preset-save" => {
                let name = key.trim();
                if name.is_empty()
                    || name.chars().count() > 40
                    || name.chars().any(char::is_control)
                {
                    return Err("Введите название пресета от 1 до 40 символов.".into());
                }
                let mut saved = self.eq_saved.clone();
                let p = profile(ui);
                let index = saved.iter().position(|(existing, _)| existing == name);
                if let Some(i) = index {
                    saved[i].1 = p;
                } else {
                    if saved.len() >= 30 {
                        return Err("Для устройства уже сохранено 30 пресетов.".into());
                    }
                    saved.push((name.into(), p));
                }
                let raw = serde_json::to_string(&saved).map_err(err)?;
                self.db
                    .0
                    .execute(
                        "INSERT OR REPLACE INTO profiles(device,data) VALUES(?,?)",
                        [format!("presets:{}", self.eq), raw],
                    )
                    .map_err(err)?;
                self.eq_saved = saved;
                self.show_presets(ui);
                ui.set_preset_index(6 + index.unwrap_or(self.eq_saved.len() - 1) as i32);
                ui.set_eq_preset_name("".into());
                ui.set_status(format!("Пресет «{name}» сохранён.").into());
                return Ok(());
            }
            "preset" => {
                let mut p = match value {
                    0..=5 => preset(value),
                    6.. => self
                        .eq_saved
                        .get((value - 6) as usize)
                        .map(|(_, p)| p.clone())
                        .ok_or("Пресет больше не доступен")?,
                    _ => return Err("Нет такого пресета".into()),
                };
                if value < 6 {
                    p.denoise = ui.get_noise();
                    p.gate = ui.get_gate();
                }
                // Choosing a curve must not turn a bypassed processor back on.
                p.bypass = ui.get_bypass();
                apply(ui, p);
                self.eq_status(ui);
            }
            _ => return Err("Нет такой настройки".into()),
        }
        let p = profile(ui);
        if matches!(action, "bypass" | "preset") {
            self.eq_status(ui);
        }
        ui.set_preset_index(self.current_preset(&p));
        ui.set_response(draw_response(&p));
        ui.set_point_count(p.shape.iter().filter(|&&k| k > 0).count() as i32);
        let json = serde_json::to_string(&p).map_err(err)?;
        self.last_profile = Some((self.eq.clone(), json.clone(), std::time::Instant::now()));
        // Audition on the existing virtual path as the point moves. Delayed
        // persistence must not hold back the sound until the mouse is released.
        self.router.dsp_changed |= self.router.plan.virtual_devices;
        if let Some(stdin) = self
            .workers
            .get_mut("stream")
            .and_then(|c| c.stdin.as_mut())
        {
            writeln!(stdin, "{json}").map_err(err)?;
        }
        Ok(())
    }
    pub fn stop_stream(&mut self, ui: &Hub) {
        self.serial = self.serial.wrapping_add(1);
        ui.set_mic_phase(0);
        ui.set_mic_time(0);
        ui.set_mic_level(0);
        if let Some(child) = self.workers.remove("stream") {
            packages::stop(child);
        }
    }
    pub fn sample_message(&self, ui: &Hub, text: &str) {
        if let Some(rest) = text.strip_prefix("mic ") {
            let mut values = rest.split_ascii_whitespace().map(|x| x.parse::<i32>());
            if let (Some(Ok(phase)), Some(Ok(time)), Some(Ok(level))) =
                (values.next(), values.next(), values.next())
            {
                ui.set_mic_phase(phase.clamp(1, 4));
                ui.set_mic_time(time.clamp(0, 150));
                ui.set_mic_level(level.clamp(0, 100));
            }
        } else {
            ui.set_status(text.into());
        }
    }
    pub fn stream(&mut self, ui: &Hub, mode: &str) -> Status {
        if mode == "discard" {
            self.stop_stream(ui);
            self.eq_status(ui);
            return Ok(());
        }
        if !self.active("audio") || ui.get_page() != "eq" || !ui.get_mic() {
            return Err("Сначала выберите микрофон".into());
        }
        if let Some(worker) = self.workers.get_mut("stream") {
            if !matches!(mode, "finish" | "wet" | "dry" | "pause") {
                return Ok(());
            }
            let stdin = worker.stdin.as_mut().ok_or("Запись недоступна")?;
            writeln!(stdin, "\"{mode}\"").map_err(err)?;
            return Ok(());
        }
        if mode != "record" {
            return Err("Сначала запишите фразу".into());
        }
        let source = if self.selected_bus() == Some(2) {
            self.router
                .plan
                .target(2, self.cache.get("audio").map_or(&[], Vec::as_slice))
                .ok_or("Подключите микрофон")?
        } else {
            self.eq.clone()
        };
        let config = Stream {
            source,
            profile: profile(ui),
        };
        let mut c = packages::command("audio")?
            .arg("stream")
            .arg(serde_json::to_string(&config).map_err(err)?)
            .stdin(std::process::Stdio::piped())
            .stdout(std::process::Stdio::piped())
            .spawn()
            .map_err(err)?;
        let stdout = c.stdout.take().unwrap();
        self.serial = self.serial.wrapping_add(1);
        let token = self.serial;
        let tx = self.tx.clone();
        std::thread::spawn(move || {
            for line in std::io::BufReader::new(stdout)
                .lines()
                .map_while(Result::ok)
            {
                let _ = tx.send(Event::Stream(token, Some(line)));
            }
            let _ = tx.send(Event::Stream(token, None));
        });
        self.workers.insert("stream".into(), c);
        ui.set_mic_phase(1);
        ui.set_mic_time(0);
        ui.set_status(
            "Говорите до 15 секунд. Запись хранится в памяти до выхода из эквалайзера.".into(),
        );
        Ok(())
    }
}

#[test]
fn global_equalizer_does_not_depend_on_the_default_device() {
    assert!(title("global", std::iter::empty()).is_ok());
    assert!(title("out:gone", std::iter::empty()).is_err());
    let device = Device {
        key: "out:usb".into(),
        title: "USB".into(),
        ..Default::default()
    };
    assert_eq!(title("out:usb", [device].into_iter()).unwrap(), "USB");
}

#[test]
fn preset_roundtrip_and_slots() {
    for index in 0..6 {
        let p = preset(index);
        assert_eq!(preset_index(&p, None), index);
        let json = serde_json::to_string(&p).unwrap();
        assert_eq!(p, serde_json::from_str::<Profile>(&json).unwrap());
    }
    assert!(preset(0).shape.contains(&0));
    assert!(band("10").is_err() && band("-1").is_err());
    let mut p = preset(3);
    p.hz[3] = 185.3;
    p.bands[3] = 1.7;
    p.shape[0] = 0;
    assert_eq!(preset_index(&p, None), -1);
    let mut copy = p.clone();
    copy.bypass = !copy.bypass;
    assert_eq!(preset_index(&copy, Some(&p)), 6);
    copy.gate = 57;
    assert_eq!(preset_index(&copy, Some(&p)), -1);
}
