use super::*;
use windows::Win32::UI::Input::KeyboardAndMouse::*;

pub type Binding = (u32, u32);
const DEFAULTS: &[(&str, &str, Binding)] = &[
    ("audio.A", "Звук · автогромкость", (0, 0)),
    ("audio.G", "Gaming · следующий выход", (0, 0)),
    ("audio.J", "Chat · следующий выход", (0, 0)),
    ("audio.K", "Микрофон · следующий вход", (0, 0)),
    ("audio.B", "Gaming и Chat · общий выход", (0, 0)),
    ("history.T", "Процессы · показать", (0, 0)),
    ("history.I", "История · показать", (0, 0)),
    ("desktop.Space", "Управление Smooth", (0, 0)),
    ("pets.P", "Codex Pets · показать или скрыть", (0, 0)),
    ("preview.Space", "Просмотр · в Проводнике", (0, 0)),
    ("home.H", "Дом · сценарии", (0, 0)),
    ("voice.D", "Диктовка · начать или закончить", (0, 0)),
    ("voice.X", "Диктовка · отменить", (0, 0)),
    ("layout.L", "Раскладка · исправить текст", (0, 0)),
    (
        "layout.P",
        "Перевод · перевести ответ перед отправкой",
        (0, 0),
    ),
    ("layout.Y", "Перевод · перевести набранное", (0, 0)),
    ("layout.R", "Перевод · перевести выделение", (0, 0)),
    ("layout.O", "Перевод · перевести область экрана", (0, 0)),
    ("layout.U", "Раскладка · отменить автосмену", (0, 0)),
    ("convert.C", "Конвертер · открыть", (0, 0)),
    ("capture.S", "Снимок · область", (0, 0)),
    ("capture.W", "Снимок · окно", (0, 0)),
    ("capture.M", "Снимок · монитор под курсором", (0, 0)),
    ("capture.F", "Снимок · все мониторы", (0, 0)),
    ("camera.F9", "Камера · ладонь · чёрный кадр", (0, 0)),
    ("camera.F13", "Камера · объектив · чёрный кадр", (0, 0)),
    ("camera.F14", "Камера · тшш · микрофон", (0, 0)),
    ("camera.F15", "Камера · два пальца · снимок", (0, 0)),
    ("camera.F16", "Камера · коза · начать запись", (0, 0)),
    ("camera.F17", "Камера · кулак · завершить запись", (0, 0)),
    ("timer.T", "Таймер · круговое меню", (0, 0)),
    ("studio.F10", "Студия · начать или остановить", (0, 0)),
    ("studio.F8", "Студия · пауза или продолжение", (0, 0)),
    ("studio.Z", "Студия · маркер приближения", (0, 0)),
    ("clicker.F6", "Автокликер · левая кнопка", (0, 0)),
    ("clicker.F7", "Автокликер · правая кнопка", (0, 0)),
    ("clicker.F8", "Автокликер · стоп", (0, 0)),
    ("radial.R", "Радиальное меню · показать", (0, 0)),
    ("history.O", "Диспетчер задач · настройки оверлея", (0, 0)),
    ("weather.W", "Погода · открыть окно", (0, 0)),
];
fn codes() -> impl Iterator<Item = u32> {
    std::iter::once(0)
        .chain(112..=123)
        .chain(65..=90)
        .chain(48..=57)
        .chain([32])
}
fn key_name(v: u32) -> String {
    match v {
        0 => "Отключено".into(),
        32 => "Пробел".into(),
        112..=123 => format!("F{}", v - 111),
        _ => char::from_u32(v).unwrap_or('?').to_string(),
    }
}
pub fn label((m, k): Binding) -> String {
    let mut v = vec![];
    for (n, title) in [(2, "Ctrl"), (1, "Alt"), (4, "Shift"), (8, "Win")] {
        if m & n != 0 {
            v.push(title.to_string())
        }
    }
    v.push(key_name(k));
    v.join(" + ")
}
fn read(db: &Store, index: usize) -> Binding {
    let (name, _, default) = DEFAULTS[index];
    let read = |action| {
        db.0.query_row(
            "SELECT mods,vk FROM hotkeys WHERE action=?",
            [action],
            |r| Ok((r.get(0)?, r.get(1)?)),
        )
    };
    read(name).unwrap_or_else(|_| {
        if name == "history.T" {
            read("tasks.T").unwrap_or(default)
        } else {
            default
        }
    })
}
pub fn audio(db: &Store) -> Binding {
    read(db, 0)
}
pub const AUDIO_COUNT: usize = 5;
pub fn cycle_all(db: &Store) -> Binding {
    read(db, AUDIO_COUNT - 1)
}
pub fn unregister(ui: &Hub) {
    for id in 1..=AUDIO_COUNT as i32 {
        let _ = platform::audio_hotkey(id, None);
    }
    ui.set_audio_key(false);
}
pub fn register(db: &Store, ui: &Hub) {
    for (id, title, binding) in audio_bindings(db) {
        let ok = binding.1 != 0 && platform::audio_hotkey(id, Some(binding)).is_ok();
        if id == 1 {
            ui.set_audio_key(ok);
        }
        if !ok && binding.1 != 0 {
            ui.set_status(format!("{title} · сочетание занято").into());
        }
    }
}
fn audio_bindings(db: &Store) -> impl Iterator<Item = (i32, &'static str, Binding)> + '_ {
    DEFAULTS
        .iter()
        .take(AUDIO_COUNT)
        .enumerate()
        .map(|(index, (_, title, _))| (index as i32 + 1, *title, read(db, index)))
}
fn shortcut_owner(id: &str) -> &str {
    if id == "layout" {
        "voice"
    } else {
        id
    }
}

pub fn env(db: &Store, module: &str) -> String {
    DEFAULTS
        .iter()
        .enumerate()
        .filter_map(|(i, (key, _, _))| {
            let (name, action) = key.split_once('.')?;
            (shortcut_owner(name) == module).then(|| {
                let (m, k) = read(db, i);
                format!("{action}={m},{k}")
            })
        })
        .collect::<Vec<_>>()
        .join(";")
}
fn validate(db: &Store, index: usize, binding: Binding) -> Status {
    let (m, k) = binding;
    if m > 15
        || !codes().any(|v| v == k)
        || (k == 0 && m != 0)
        || (m == 0 && k > 0 && k < 112 && !(k == 32 && DEFAULTS[index].0 == "preview.Space"))
        || m == 4 && k < 112
    {
        return Err(
            "Добавьте Ctrl, Alt или Win. Пробел без модификаторов доступен в Проводнике.".into(),
        );
    }
    if k == 123 {
        return Err("F12 зарезервирована Windows. Выберите другую клавишу.".into());
    }
    if k != 0 {
        for (i, (_, title, _)) in DEFAULTS.iter().enumerate() {
            if index != i && read(db, i) == binding {
                return Err(format!("Уже используется — {title}"));
            }
        }
    }
    Ok(())
}
pub fn for_card(db: &Store, module: &str) -> Vec<Shortcut> {
    DEFAULTS
        .iter()
        .enumerate()
        .filter_map(|(i, (key, name, _))| {
            let (id, _) = key.split_once('.')?;
            if shortcut_owner(id) != module {
                return None;
            }
            let value = read(db, i);
            // Going to the next output affects only the named route.
            let caption = match *key {
                "audio.G" | "audio.J" | "audio.K" | "audio.B" => *name,
                _ => name.split_once(" · ").map_or(*name, |(_, action)| action),
            };
            let mut letters = caption.chars();
            let title: String = letters
                .next()
                .into_iter()
                .flat_map(char::to_uppercase)
                .chain(letters)
                .collect();
            Some(Shortcut {
                title: title.into(),
                binding: label(value).into(),
                index: i as i32,
            })
        })
        .collect()
}
pub fn first(module: &str) -> Option<i32> {
    DEFAULTS.iter().position(|(id, _, _)| id.split_once('.').is_some_and(|(owner, _)| shortcut_owner(owner)==module))
        .map(|index| index as i32)
}

pub fn refresh(ui: &Hub, db: &Store) {
    let list = DEFAULTS
        .iter()
        .enumerate()
        .map(|(i, (_, name, _))| Shortcut {
            title: (*name).into(),
            binding: label(read(db, i)).into(),
            index: i as i32,
        })
        .collect::<Vec<_>>();
    ui.set_bindings(Rc::new(VecModel::from(list)).into());
    ui.set_choices(
        Rc::new(VecModel::from(
            codes()
                .map(|k| slint::SharedString::from(key_name(k)))
                .collect::<Vec<_>>(),
        ))
        .into(),
    );
    ui.set_guard_shortcut(label(audio(db)).into());
}
impl State {
    pub fn edit_key(&mut self, ui: &Hub, action: &str, index: i32) -> Status {
        let i = index as usize;
        let &(id, title, default) = DEFAULTS.get(i).ok_or("Нет команды")?;
        let current = read(&self.db, i);
        if action == "key-edit" || action == "key-reset" {
            let (m, k) = if action == "key-reset" {
                default
            } else {
                current
            };
            ui.set_selected_key(index);
            ui.set_key_choice(codes().position(|v| v == k).unwrap_or(0) as i32);
            ui.set_ctrl(m & 2 != 0);
            ui.set_alt(m & 1 != 0);
            ui.set_shift(m & 4 != 0);
            ui.set_win(m & 8 != 0);
            ui.set_key_title(title.into());
            ui.set_status("".into());
            return Ok(());
        }
        let k = codes()
            .nth(ui.get_key_choice() as usize)
            .ok_or("Нет клавиши")?;
        let m = if k == 0 {
            0
        } else {
            ui.get_alt() as u32
                + 2 * ui.get_ctrl() as u32
                + 4 * ui.get_shift() as u32
                + 8 * ui.get_win() as u32
        };
        validate(&self.db, i, (m, k))?;
        let module = shortcut_owner(id.split_once('.').unwrap().0);
        if (m, k) != current {
            if k != 0 && module != "preview" {
                unsafe {
                    RegisterHotKey(None, 0x4432, HOT_KEY_MODIFIERS(m) | MOD_NOREPEAT, k)
                        .map_err(|_| "Сочетание занято в Windows")?;
                    UnregisterHotKey(None, 0x4432).map_err(err)?;
                }
            }
            self.db
                .0
                .execute(
                    "INSERT OR REPLACE INTO hotkeys(action,mods,vk) VALUES (?,?,?)",
                    rusqlite::params![id, m, k],
                )
                .map_err(err)?;
            if self.active(module) {
                if module == "audio" {
                    unregister(ui);
                    register(&self.db, ui);
                } else if module == "camera" {
                    if let Some(camera) = self.workers.get("camera") {
                        if let Err(e) =
                            packages::update_camera_keys(camera.id(), &env(&self.db, "camera"))
                        {
                            self.db
                                .0
                                .execute(
                                    "INSERT OR REPLACE INTO hotkeys(action,mods,vk) VALUES (?,?,?)",
                                    rusqlite::params![id, current.0, current.1],
                                )
                                .map_err(err)?;
                            return Err(format!("Не удалось обновить сочетания камеры. {e}"));
                        }
                    }
                } else if let Some(c) = self.workers.remove(module) {
                    self.panel.detach(ui, module);
                    packages::stop(c);
                    self.launch(ui, module)?;
                }
            }
        }
        refresh(ui, &self.db);
        self.catalog(ui);
        let scope = ui.get_binding_module();
        if !scope.is_empty() {
            ui.set_module_bindings(Rc::new(VecModel::from(for_card(&self.db, &scope))).into());
        }
        ui.set_selected_key(-1);
        ui.set_status(format!("{title} · {}", label((m, k))).into());
        Ok(())
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn keys() {
        let db = Store::init(rusqlite::Connection::open_in_memory().unwrap()).unwrap();
        db.0.execute_batch("CREATE TABLE hotkeys(action TEXT PRIMARY KEY,mods INTEGER,vk INTEGER)")
            .unwrap();
        for (i, (_, _, v)) in DEFAULTS.iter().enumerate() {
            assert!(validate(&db, i, *v).is_ok())
        }
        assert!(validate(&db, 0, (3, 83)).is_ok());
        assert!(validate(&db, 0, (0, 65)).is_err());
        assert!(validate(&db, 0, (0, 0)).is_ok());
        assert!(validate(&db, DEFAULTS.len() - 1, (0, 0)).is_ok());
        assert_eq!(env(&db, "capture"), "S=0,0;W=0,0;M=0,0;F=0,0");
        let routes = for_card(&db, "audio");
        assert_eq!(routes[0].title.as_str(), "Автогромкость");
        assert_eq!(routes[1].title.as_str(), "Gaming · следующий выход");
        assert_eq!(routes[2].title.as_str(), "Chat · следующий выход");
        assert_eq!(routes[3].title.as_str(), "Микрофон · следующий вход");
        assert_eq!(
            audio_bindings(&db).last(),
            Some((AUDIO_COUNT as i32, "Gaming и Chat · общий выход", (0, 0)))
        );
        assert_eq!(env(&db, "studio"), "F10=0,0;F8=0,0;Z=0,0");
        let pause = DEFAULTS.iter().position(|v| v.0 == "studio.F8").unwrap();
        db.0.execute("INSERT INTO hotkeys VALUES ('clicker.F8',0,119), ('studio.Z',3,90)", []).unwrap();
        assert!(validate(&db, pause, (0, 119)).is_err());
        assert!(validate(&db, pause, (3, 90)).is_err());
        assert!(validate(&db, pause, (0, 116)).is_ok());
        assert_eq!(label((3, 65)), "Ctrl + Alt + A");
    }
}
