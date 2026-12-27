use super::*;
use std::io::{BufRead, Write};

fn values(list: slint::ModelRc<i32>) -> [i32; 10] {
    std::array::from_fn(|i| list.row_data(i).unwrap_or_default())
}
fn array(input: [i32; 10]) -> slint::ModelRc<i32> {
    Rc::new(VecModel::from(input.to_vec())).into()
}
fn profile(ui: &Hub) -> Profile {
    Profile {
        bands: values(ui.get_gains()),
        hz: values(ui.get_freqs()),
        q: values(ui.get_widths()),
        denoise: ui.get_noise(),
        compression: ui.get_compression(),
        gate: ui.get_gate(),
        preamp: ui.get_preamp(),
        bypass: ui.get_bypass(),
    }
}
fn apply(ui: &Hub, p: Profile) {
    ui.set_gains(array(p.bands));
    ui.set_freqs(array(p.hz));
    ui.set_widths(array(p.q));
    ui.set_noise(p.denoise);
    ui.set_compression(p.compression);
    ui.set_gate(p.gate);
    ui.set_preamp(p.preamp);
    ui.set_bypass(p.bypass);
}
impl State {
    pub fn eq_status(&self, ui: &Hub) {
        ui.set_status(
            if ui.get_mic() {
                "Шумодав и EQ действуют в записи sTools. Системный микрофон не меняется."
            } else {
                "Обработанный микс звучит на втором выходе. Исходный звук остаётся на первом."
            }
            .into(),
        );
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
    pub fn hardware(&mut self, ui: &Hub, control: &str, value: i32) -> Status {
        if ui.get_driver_busy() || self.eq.is_empty() || !self.active("audio") {
            return Ok(());
        }
        if ui.get_page() != "hardware" {
            self.go(ui, "hardware")?;
            rows(ui, &[], &self.db, &self.manual);
        }
        ui.set_driver_busy(true);
        ui.set_status("Проверяю возможности драйвера…".into());
        let key = self.eq.clone();
        let req = Request {
            action: format!("hw:{control}"),
            key: key.clone(),
            value,
        };
        let tx = self.tx.clone();
        std::thread::spawn(move || {
            let result = packages::query("audio", req);
            let _ = tx.send(Event::Hardware(key, result));
        });
        Ok(())
    }
    pub fn edit(&mut self, ui: &Hub, key: &str) -> Status {
        if self.workers.contains_key("stream") && self.eq != key {
            return Err("Сначала остановите текущую обработку вверху окна.".into());
        }
        let current = ui.get_devices();
        let global = key == "global";
        let device = current
            .iter()
            .find(|d| {
                if global {
                    d.output && d.title.starts_with("Выход • основной")
                } else {
                    d.key == key
                }
            })
            .ok_or("Устройство отключено")?;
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
            None => Profile {
                bands: std::array::from_fn(|i| {
                    if i % 2 == 1 {
                        self.pref(&format!("{key}/{}", i / 2), 0)
                    } else {
                        0
                    }
                }),
                ..Default::default()
            },
        };
        apply(ui, p);
        ui.set_global_eq(global);
        ui.set_eq_title(if global {
            "Общий микс Windows".into()
        } else {
            device.title
        });
        ui.set_mic(key.starts_with("in:"));
        ui.set_selected_band(5);
        ui.set_eq_details(false);
        ui.set_routes(
            Rc::new(VecModel::from(
                current
                    .iter()
                    .filter(|d| d.output && d.key != device.key)
                    .collect::<Vec<_>>(),
            ))
            .into(),
        );
        ui.set_route_index(0);
        self.go(ui, "eq")?;
        self.eq_status(ui);
        Ok(())
    }
    pub fn adjust(&mut self, ui: &Hub, action: &str, key: &str, value: i32) -> Status {
        match action {
            "gain" | "freq" | "width" => {
                let i = key.parse::<usize>().map_err(err)?;
                if i >= 10 {
                    return Err("Неизвестная полоса".into());
                }
                match action {
                    "gain" => ui.get_gains().set_row_data(i, value.clamp(-12, 12)),
                    "freq" => ui.get_freqs().set_row_data(i, value.clamp(20, 20000)),
                    _ => ui.get_widths().set_row_data(i, value.clamp(3, 50)),
                }
            }
            "compression" => ui.set_compression(value.clamp(0, 100)),
            "gate" => ui.set_gate(value.clamp(0, 60)),
            "noise" => ui.set_noise(value.clamp(0, 100)),
            "preamp" => ui.set_preamp(value.clamp(-24, 6)),
            "bypass" => ui.set_bypass(!ui.get_bypass()),
            "preset" => {
                let bands = match key {
                    "bass" => [4, 6, 5, 3, 1, 0, -1, -1, 1, 1],
                    "speech" => [-8, -5, -4, -2, 0, 2, 3, 4, 1, 0],
                    "game" => [-5, -3, -1, 0, 1, 2, 3, 4, 3, 2],
                    "film" => [3, 4, 2, 0, -1, 1, 3, 2, 1, 2],
                    "night" => [-6, -4, -2, 0, 2, 3, 2, 0, -1, -2],
                    _ => [0; 10],
                };
                apply(
                    ui,
                    Profile {
                        bands,
                        denoise: ui.get_noise(),
                        compression: if key == "night" { 80 } else { 0 },
                        gate: ui.get_gate(),
                        preamp: -*bands.iter().max().unwrap(),
                        ..Default::default()
                    },
                );
            }
            _ => return Err("Нет такой настройки".into()),
        }
        let json = serde_json::to_string(&profile(ui)).map_err(err)?;
        self.last_profile = Some((self.eq.clone(), json.clone(), std::time::Instant::now()));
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
        ui.set_streaming(false);
        ui.set_stream_label("".into());
        if let Some(child) = self.workers.remove("stream") {
            packages::stop(child);
        }
    }
    pub fn stream(&mut self, ui: &Hub, mode: &str) -> Status {
        if self.workers.contains_key("stream") {
            self.stop_stream(ui);
            return Ok(());
        }
        if !self.active("audio") || ui.get_page() != "eq" {
            return Err("Сначала выберите устройство".into());
        }
        let mut source = self.eq.clone();
        let mut target = if ui.get_mic() {
            String::new()
        } else {
            self.eq.clone()
        };
        if mode == "route" {
            source = ui
                .get_routes()
                .row_data(ui.get_route_index() as usize)
                .ok_or("Нужен второй активный выход")?
                .key
                .to_string();
        }
        if self.eq == "global" {
            target = source;
            source = String::new();
        }
        let config = Stream {
            source,
            target,
            profile: profile(ui),
            mode: mode.into(),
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
        ui.set_streaming(true);
        ui.set_stream_label(
            match mode {
                "record" => "Стоп · запись",
                "route" => "Стоп · EQ",
                _ => "Стоп · тест",
            }
            .into(),
        );
        ui.set_status("Открываю аудиопоток…".into());
        Ok(())
    }
}
