use windows::{
    core::{w, HSTRING},
    Win32::{
        Devices::Display::*, Foundation::*, Graphics::Gdi::*, System::Registry::*,
        UI::WindowsAndMessaging::EDD_GET_DEVICE_INTERFACE_NAME,
    },
};

pub fn wide(data: &[u16]) -> String {
    String::from_utf16_lossy(data.split(|v| *v == 0).next().unwrap_or_default())
        .trim()
        .to_owned()
}

pub fn instance(path: &str) -> String {
    path.trim_start_matches(r"\\?\")
        .split('#')
        .take(3)
        .collect::<Vec<_>>()
        .join("\\")
        .to_ascii_uppercase()
}

#[derive(Clone, Default)]
pub struct Screen {
    pub source: String,
    pub id: String,
    pub model: String,
    pub serial: Option<String>,
    pub connector: &'static str,
}

fn edid(data: &[u8]) -> Option<(String, Option<String>)> {
    let block = data.get(..128)?;
    if block[..8] != [0, 255, 255, 255, 255, 255, 255, 0]
        || block.iter().fold(0u8, |a, b| a.wrapping_add(*b)) != 0
    {
        return None;
    }
    let text = |tag: u8| {
        block[54..126]
            .chunks_exact(18)
            .find(|d| d[..5] == [0, 0, 0, tag, 0])
            .map(|d| {
                String::from_utf8_lossy(&d[5..])
                    .trim_matches(|c: char| c.is_control() || c.is_whitespace())
                    .to_string()
            })
            .unwrap_or_default()
    };
    let serial = text(0xff);
    let numeric = u32::from_le_bytes(block[12..16].try_into().unwrap());
    let serial = if serial
        .chars()
        .any(|c| c.is_ascii_alphanumeric() && c != '0')
        && !serial.eq_ignore_ascii_case("unknown")
    {
        Some(serial)
    } else if numeric != 0 && numeric != u32::MAX {
        Some(format!("{numeric:08X}"))
    } else {
        None
    };
    Some((text(0xfc), serial))
}

impl Screen {
    pub fn new(source: String, id: String, friendly: String) -> Self {
        let key = HSTRING::from(format!(
            r"SYSTEM\CurrentControlSet\Enum\{id}\Device Parameters"
        ));
        let mut data = [0u8; 4096];
        let mut size = data.len() as u32;
        let (name, serial) = if !id.is_empty()
            && unsafe {
                RegGetValueW(
                    HKEY_LOCAL_MACHINE,
                    &key,
                    w!("EDID"),
                    RRF_RT_REG_BINARY,
                    None,
                    Some(data.as_mut_ptr().cast()),
                    Some(&mut size),
                )
            } == ERROR_SUCCESS
        {
            edid(&data[..size as usize]).unwrap_or_default()
        } else {
            Default::default()
        };
        let model = if !name.is_empty() { name } else { friendly };
        Self {
            source,
            id,
            model,
            serial,
            connector: "",
        }
    }
    fn code(&self) -> &str {
        self.id.split('\\').nth(1).unwrap_or_default()
    }
    pub fn key(&self, all: &[Screen]) -> String {
        if let Some(serial) = &self.serial {
            if !self.code().is_empty()
                && all
                    .iter()
                    .filter(|s| s.code() == self.code() && s.serial == self.serial)
                    .count()
                    == 1
            {
                return format!("ddc:{}:{serial}", self.code());
            }
        }
        format!("ddc:{}", self.id)
    }
    pub fn label(&self, fallback: &str) -> String {
        let model = if !self.model.is_empty() {
            &self.model
        } else if !self.code().is_empty() {
            self.code()
        } else {
            fallback
        };
        let port = self
            .source
            .trim_start_matches(r"\\.\")
            .trim_start_matches("DISPLAY");
        let mut label = model.to_owned();
        if !self.connector.is_empty() && !model.eq_ignore_ascii_case(self.connector) {
            label.push_str(" · ");
            label.push_str(self.connector);
        }
        if !port.is_empty() {
            label.push_str(&format!(" · Экран {port}"));
        }
        label
    }
}

// Once two active displays report the same serial it cannot identify either
// of them, even if a later scan sees only one. Store no raw serial or path.
pub fn remember_duplicates(all: &mut [Screen], folder: &std::path::Path) -> std::io::Result<()> {
    use sha2::{Digest, Sha256};
    let mut counts = std::collections::HashMap::new();
    let markers = all
        .iter()
        .map(|screen| {
            let serial = screen.serial.as_ref()?;
            let key = format!("{}:{serial}", screen.code());
            let hash = format!("{:x}", Sha256::digest(key.as_bytes()));
            *counts.entry(hash.clone()).or_insert(0usize) += 1;
            Some(hash)
        })
        .collect::<Vec<_>>();
    for (screen, marker) in all.iter_mut().zip(markers) {
        let Some(hash) = marker else { continue };
        let path = folder.join(&hash);
        if path.try_exists()? {
            screen.serial = None;
        } else if counts[&hash] > 1 {
            std::fs::create_dir_all(folder)?;
            std::fs::OpenOptions::new()
                .create(true)
                .append(true)
                .open(path)?;
            screen.serial = None;
        }
    }
    Ok(())
}

pub unsafe fn topology() -> Vec<Screen> {
    for _ in 0..3 {
        let flags = QDC_ONLY_ACTIVE_PATHS;
        let (mut n, mut m) = (0, 0);
        if GetDisplayConfigBufferSizes(flags, &mut n, &mut m) != ERROR_SUCCESS {
            break;
        }
        let mut paths = vec![DISPLAYCONFIG_PATH_INFO::default(); n as usize];
        let mut modes = vec![DISPLAYCONFIG_MODE_INFO::default(); m as usize];
        match QueryDisplayConfig(
            flags,
            &mut n,
            paths.as_mut_ptr(),
            &mut m,
            modes.as_mut_ptr(),
            None,
        ) {
            ERROR_INSUFFICIENT_BUFFER => continue,
            ERROR_SUCCESS => {}
            _ => break,
        }
        let mut all = vec![];
        for p in &paths[..n as usize] {
            let mut src = DISPLAYCONFIG_SOURCE_DEVICE_NAME::default();
            src.header = DISPLAYCONFIG_DEVICE_INFO_HEADER {
                r#type: DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                size: std::mem::size_of_val(&src) as u32,
                adapterId: p.sourceInfo.adapterId,
                id: p.sourceInfo.id,
            };
            let mut dst = DISPLAYCONFIG_TARGET_DEVICE_NAME::default();
            dst.header = DISPLAYCONFIG_DEVICE_INFO_HEADER {
                r#type: DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
                size: std::mem::size_of_val(&dst) as u32,
                adapterId: p.targetInfo.adapterId,
                id: p.targetInfo.id,
            };
            if DisplayConfigGetDeviceInfo(&mut src.header) != 0
                || DisplayConfigGetDeviceInfo(&mut dst.header) != 0
            {
                continue;
            }
            let mut display = Screen::new(
                wide(&src.viewGdiDeviceName),
                instance(&wide(&dst.monitorDevicePath)),
                wide(&dst.monitorFriendlyDeviceName),
            );
            display.connector = match dst.outputTechnology {
                DISPLAYCONFIG_OUTPUT_TECHNOLOGY_HDMI => "HDMI",
                DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DISPLAYPORT_EXTERNAL => "DP",
                DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DVI => "DVI",
                DISPLAYCONFIG_OUTPUT_TECHNOLOGY_HD15 => "VGA",
                _ => "",
            };
            all.push(display);
        }
        if !all.is_empty() {
            return all;
        }
        break;
    }
    gdi_topology()
}
unsafe fn gdi_topology() -> Vec<Screen> {
    let mut all = Vec::new();
    for index in 0..64 {
        let mut adapter = DISPLAY_DEVICEW {
            cb: std::mem::size_of::<DISPLAY_DEVICEW>() as u32,
            ..Default::default()
        };
        if !EnumDisplayDevicesW(None, index, &mut adapter, 0).as_bool() {
            break;
        }
        if adapter.StateFlags.0 & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP.0 == 0 {
            continue;
        }
        let source = wide(&adapter.DeviceName);
        for target in 0..32 {
            let mut monitor = DISPLAY_DEVICEW {
                cb: std::mem::size_of::<DISPLAY_DEVICEW>() as u32,
                ..Default::default()
            };
            if !EnumDisplayDevicesW(
                windows::core::PCWSTR(adapter.DeviceName.as_ptr()),
                target,
                &mut monitor,
                EDD_GET_DEVICE_INTERFACE_NAME,
            )
            .as_bool()
            {
                break;
            }
            let id = instance(&wide(&monitor.DeviceID));
            if !id.is_empty() && !all.iter().any(|s: &Screen| s.id == id) {
                all.push(Screen::new(source.clone(), id, wide(&monitor.DeviceString)));
            }
        }
    }
    all
}

#[test]
fn validates_edid_before_reading_descriptors() {
    let mut block = [0u8; 128];
    block[..8].copy_from_slice(&[0, 255, 255, 255, 255, 255, 255, 0]);
    block[57] = 0xfc;
    block[59..67].copy_from_slice(b"U2723QE\n");
    block[75] = 0xff;
    block[77..81].copy_from_slice(b"ABC1");
    block[127] = block.iter().fold(0u8, |a, b| a.wrapping_sub(*b));
    assert_eq!(edid(&block), Some(("U2723QE".into(), Some("ABC1".into()))));
    block[12] = 1;
    assert_eq!(edid(&block), None);
    assert_eq!(edid(&block[..89]), None);
}
