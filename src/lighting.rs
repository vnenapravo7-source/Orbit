use serde::{Deserialize, Serialize};
use std::collections::HashMap;
use std::io::{self, BufRead, Write};
use windows::core::HSTRING;
use windows::Devices::{Enumeration::DeviceInformation, Lights::LampArray};
use windows::Win32::System::WinRT::{RoInitialize, RoUninitialize, RO_INIT_MULTITHREADED};
use windows::UI::Color;

#[derive(Deserialize)]
#[serde(tag = "action", rename_all = "lowercase")]
enum Request {
    List,
    Set {
        id: String,
        rgb: [u8; 3],
        brightness: u8,
        enabled: bool,
    },
}

#[derive(Serialize)]
struct Device {
    id: String,
    name: String,
}

struct Session {
    devices: HashMap<String, LampArray>,
    listed: Vec<Device>,
}

impl Session {
    fn list(&mut self) -> windows::core::Result<()> {
        let collection =
            DeviceInformation::FindAllAsyncAqsFilter(&LampArray::GetDeviceSelector()?)?.get()?;
        let mut discovered = Vec::new();
        for index in 0..collection.Size()?.min(128) {
            let item = collection.GetAt(index)?;
            discovered.push(Device {
                id: item.Id()?.to_string_lossy(),
                name: item.Name()?.to_string_lossy(),
            });
        }
        self.devices
            .retain(|id, _| discovered.iter().any(|d| d.id == *id));
        self.listed = discovered;
        Ok(())
    }

    fn set(&mut self, id: &str, rgb: [u8; 3], brightness: u8, enabled: bool) -> Result<(), String> {
        if brightness > 100 || !self.listed.iter().any(|device| device.id == id) {
            return Err("Выберите устройство из актуального списка.".into());
        }
        let lamp = match self.devices.entry(id.to_owned()) {
            std::collections::hash_map::Entry::Occupied(entry) => entry.into_mut(),
            std::collections::hash_map::Entry::Vacant(entry) => {
                let lamp = LampArray::FromIdAsync(&HSTRING::from(id))
                    .and_then(|op| op.get())
                    .map_err(|e| e.to_string())?;
                entry.insert(lamp)
            }
        };
        if !lamp.IsAvailable().map_err(|e| e.to_string())? {
            return Err("Windows не передала управление устройством. Проверьте приоритет в «Динамическом освещении».".into());
        }
        if enabled {
            let [r, g, b] = rgb;
            lamp.SetColor(Color {
                A: 255,
                R: r,
                G: g,
                B: b,
            })
            .and_then(|_| lamp.SetBrightnessLevel(f64::from(brightness) / 100.0))
            .map_err(|e| e.to_string())?;
        }
        lamp.SetIsEnabled(enabled).map_err(|e| e.to_string())
    }
}

struct Runtime;

impl Drop for Runtime {
    fn drop(&mut self) {
        unsafe { RoUninitialize() };
    }
}

pub fn run() -> Result<(), Box<dyn std::error::Error>> {
    unsafe { RoInitialize(RO_INIT_MULTITHREADED)? };
    let _runtime = Runtime;
    let mut session = Session {
        devices: HashMap::new(),
        listed: Vec::new(),
    };
    let mut out = io::stdout().lock();
    for line in io::stdin().lock().lines() {
        let line = line?;
        let response = match serde_json::from_str::<Request>(&line) {
            Ok(Request::List) => session
                .list()
                .map(|()| serde_json::json!({"devices": session.listed}))
                .map_err(|e| format!("Не удалось открыть «Динамическое освещение» Windows. {e}")),
            Ok(Request::Set {
                id,
                rgb,
                brightness,
                enabled,
            }) => session
                .set(&id, rgb, brightness, enabled)
                .map(|()| serde_json::json!({"applied": true})),
            Err(_) => Err("Неизвестная команда подсветки.".into()),
        };
        let response = response.unwrap_or_else(|error| serde_json::json!({"error": error}));
        serde_json::to_writer(&mut out, &response)?;
        out.write_all(b"\n")?;
        out.flush()?;
    }
    Ok(())
}
