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

// DisplayConfig and EnumDisplayDevices can use different namespace
// prefixes. Keep the complete instance (including UID and port) and strip
// only the interface GUID. An adapter name such as \\.\DISPLAY2 is not an ID.
pub fn instance(path: &str) -> String {
    let path = path.trim().to_ascii_uppercase();
    let mut fields = path
        .split(['#', '\\'])
        .skip_while(|part| *part != "DISPLAY");
    let (Some("DISPLAY"), Some(code), Some(id)) = (fields.next(), fields.next(), fields.next())
    else {
        return String::new();
    };
    if [code, id].iter().any(|part| {
        part.is_empty()
            || matches!(*part, "." | "..")
            || part.contains([':', '/', '|'])
            || part.chars().any(char::is_control)
    }) {
        return String::new();
    }
    format!(r"DISPLAY\{code}\{id}")
}

fn placeholder(name: &str) -> bool {
    let name = name.trim().to_lowercase();
    let short = name.trim_start_matches(r"\\.\");
    matches!(
        short,
        "" | "generic monitor"
            | "generic pnp monitor"
            | "generic non-pnp monitor"
            | "monitor"
            | "монитор"
            | "универсальный монитор pnp"
            | "универсальный монитор"
            | "стандартный монитор pnp"
            | "монитор pnp"
            | "универсальный монитор без поддержки pnp"
            | "default monitor"
            | "default_monitor"
            | "unknown monitor"
            | "unknown"
            | "неизвестный монитор"
            | "неизвестно"
    ) || short
        .strip_prefix("display")
        .is_some_and(|id| !id.is_empty() && id.bytes().all(|c| c.is_ascii_digit()))
}
// Generic Windows display drivers may still include the actual model in
// parentheses. Do not remove parentheses that are part of the model name.
pub fn friendly(name: &str) -> &str {
    let name = name.trim();
    if let Some((prefix, model)) = name.strip_suffix(')').and_then(|s| s.split_once(" (")) {
        if placeholder(prefix) {
            return model.trim();
        }
    }
    name
}
pub fn generic(name: &str) -> bool {
    placeholder(friendly(name))
}
#[derive(Clone, Default)]
pub struct Screen {
    pub source: String,
    pub id: String,
    pub model: String,
    pub serial: Option<String>,
    pub connector: &'static str,
    pub interface: String,
    pub internal: bool,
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
    let valid = serial.to_ascii_uppercase();
    let serial = if serial
        .chars()
        .any(|c| c.is_ascii_alphanumeric() && c != '0')
        && !matches!(valid.as_str(), "UNKNOWN" | "N/A" | "NONE" | "NOT AVAILABLE")
        && !(valid.len() >= 6 && valid.bytes().all(|c| c == b'F'))
        && serial
            .bytes()
            .all(|c| matches!(c, b' '..=b'~') && c != b'|')
    {
        Some(serial)
    } else if numeric != 0 && numeric != u32::MAX {
        Some(format!("{numeric:08X}"))
    } else {
        None
    };
    Some((text(0xfc), serial))
}

pub fn model_name(bytes: &[u8]) -> Option<String> {
    edid(bytes).map(|p| p.0)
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
        let model = if !generic(&name) { name } else { friendly };
        Self {
            source,
            id,
            model,
            serial,
            ..Default::default()
        }
    }
    fn code(&self) -> &str {
        self.id.split('\\').nth(1).unwrap_or_default()
    }
    pub fn key(&self, all: &[Screen]) -> String {
        if self.id.is_empty() {
            return format!("ddc:{}:0", self.source);
        }

        if let Some(serial) = &self.serial {
            if !self.code().is_empty()
                && all
                    .iter()
                    .filter(|s| {
                        s.code() == self.code()
                            && s.serial
                                .as_ref()
                                .is_some_and(|id| id.eq_ignore_ascii_case(serial))
                    })
                    .count()
                    == 1
            {
                return format!("ddc:{}:{serial}", self.code());
            }
        }
        format!("ddc:{}", self.id)
    }
    pub fn label(&self, fallback: &str) -> String {
        let mut label = if !generic(&self.model) {
            friendly(&self.model).to_owned()
        } else if !generic(fallback) && fallback != "Встроенный экран" {
            friendly(fallback).to_owned()
        } else if !self.connector.is_empty() {
            self.connector.to_owned()
        } else if !generic(self.code())
            && !self
                .code()
                .to_ascii_uppercase()
                .starts_with("DEFAULT_MONITOR")
        {
            self.code().to_owned()
        } else if self.internal || fallback == "Встроенный экран" {
            "Встроенный экран".to_owned()
        } else {
            String::new()
        };
        let normalized = self.source.to_ascii_uppercase();
        let port = normalized
            .strip_prefix(r"\\.\DISPLAY")
            .filter(|p| p.bytes().all(|c| c.is_ascii_digit()))
            .unwrap_or("");
        if !self.connector.is_empty() && !label.eq_ignore_ascii_case(self.connector) {
            label.push_str(" · ");
            label.push_str(self.connector);
        }
        if !port.is_empty() {
            if matches!(label.as_str(), "Встроенный экран" | "Виртуальный экран")
            {
                return format!("{label} {port}");
            }
            if !label.is_empty() {
                label.push_str(" · ");
            }
            label.push_str(&format!("Экран {port}"));
        }
        if label.is_empty() {
            "Монитор".to_owned()
        } else {
            label
        }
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
            let hash = format!("{:x}", Sha256::digest(key.to_ascii_uppercase().as_bytes()));
            *counts.entry(hash.clone()).or_insert(0usize) += 1;
            let legacy = key
                .bytes()
                .any(|b| b.is_ascii_lowercase())
                .then(|| format!("{:x}", Sha256::digest(key.as_bytes())));
            Some((hash, legacy))
        })
        .collect::<Vec<_>>();
    for (screen, marker) in all.iter_mut().zip(markers) {
        let Some((hash, legacy)) = marker else {
            continue;
        };
        let path = folder.join(&hash);
        let old = legacy
            .map(|key| folder.join(key).try_exists())
            .transpose()?
            .unwrap_or(false);
        if path.try_exists()? || old {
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
        if GetDisplayConfigBufferSizes(flags, &mut n, &mut m) != ERROR_SUCCESS
            || n == 0
            || n > 512
            || m > 4096
        {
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
        for p in paths.iter().take(n as usize) {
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
            if DisplayConfigGetDeviceInfo(std::ptr::addr_of_mut!(src).cast()) != 0
                || DisplayConfigGetDeviceInfo(std::ptr::addr_of_mut!(dst).cast()) != 0
            {
                continue;
            }
            let source = wide(&src.viewGdiDeviceName);
            if source.is_empty() {
                continue;
            }
            let interface = wide(&dst.monitorDevicePath);
            let mut display = Screen::new(
                source,
                instance(&interface),
                wide(&dst.monitorFriendlyDeviceName),
            );
            display.interface = interface;
            (display.connector, display.internal) = match dst.outputTechnology {
                DISPLAYCONFIG_OUTPUT_TECHNOLOGY_HDMI => ("HDMI", false),
                DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DISPLAYPORT_EXTERNAL => ("DP", false),
                DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DISPLAYPORT_USB_TUNNEL => ("DP · USB", false),
                DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DVI => ("DVI", false),
                DISPLAYCONFIG_OUTPUT_TECHNOLOGY_HD15 => ("VGA", false),
                DISPLAYCONFIG_OUTPUT_TECHNOLOGY_DISPLAYPORT_EMBEDDED => ("eDP", true),
                DISPLAYCONFIG_OUTPUT_TECHNOLOGY_LVDS => ("LVDS", true),
                DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INTERNAL
                | DISPLAYCONFIG_OUTPUT_TECHNOLOGY_UDI_EMBEDDED => ("Встроенный экран", true),
                DISPLAYCONFIG_OUTPUT_TECHNOLOGY_MIRACAST => ("Miracast", false),
                DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INDIRECT_VIRTUAL => ("Виртуальный экран", false),
                _ => ("", false),
            };
            all.push(display);
        }
        return all;
    }
    vec![]
}

#[derive(Clone, Debug, PartialEq, Eq)]
pub struct Target {
    pub id: String,
    pub description: String,
    pub interface: String,
}
fn active(monitor: &DISPLAY_DEVICEW) -> Option<Target> {
    if monitor.StateFlags.0 & DISPLAY_DEVICE_ACTIVE.0 == 0 {
        return None;
    }
    let interface = wide(&monitor.DeviceID);
    Some(Target {
        id: instance(&interface),
        description: wide(&monitor.DeviceString),
        interface,
    })
}

// DXVA numbers *active* physical monitors under a GDI source. A removed
// monitor may still occupy index 0 in EnumDisplayDevicesW.
pub unsafe fn targets(source: &str) -> Vec<Target> {
    let source = HSTRING::from(source);
    let mut result = vec![];
    for index in 0..32 {
        let mut monitor = DISPLAY_DEVICEW {
            cb: std::mem::size_of::<DISPLAY_DEVICEW>() as u32,
            ..Default::default()
        };
        if !EnumDisplayDevicesW(&source, index, &mut monitor, EDD_GET_DEVICE_INTERFACE_NAME)
            .as_bool()
        {
            break;
        }
        if let Some(target) = active(&monitor) {
            result.push(target)
        }
    }
    result
}
pub unsafe fn gdi_topology() -> Vec<Screen> {
    let mut all = Vec::new();
    for index in 0..64 {
        let mut adapter = DISPLAY_DEVICEW {
            cb: std::mem::size_of::<DISPLAY_DEVICEW>() as u32,
            ..Default::default()
        };
        if !EnumDisplayDevicesW(None, index, &mut adapter, EDD_GET_DEVICE_INTERFACE_NAME).as_bool()
        {
            break;
        }
        if adapter.StateFlags.0 & DISPLAY_DEVICE_ATTACHED_TO_DESKTOP.0 == 0
            || adapter.StateFlags.0 & DISPLAY_DEVICE_MIRRORING_DRIVER.0 != 0
        {
            continue;
        }
        let source = wide(&adapter.DeviceName);
        if source.is_empty() {
            continue;
        }
        for target in targets(&source) {
            let mut screen = Screen::new(source.clone(), target.id, target.description);
            screen.interface = target.interface;
            all.push(screen);
        }
    }
    all
}

// Keep the richer path data, adding any active monitors omitted from one
// provider. Never pair two nonempty but different device-instance IDs.
pub fn merge(mut config: Vec<Screen>, gdi: Vec<Screen>) -> Vec<Screen> {
    // A dock can move the same PnP path from DISPLAY1 to DISPLAY3 between
    // calls. A single ID must not create two write targets or poison the
    // duplicate-serial cache. Revalidate the association before writing.
    config.retain(|d| {
        d.id.is_empty()
            || !gdi
                .iter()
                .any(|s| s.id == d.id && !s.source.eq_ignore_ascii_case(&d.source))
    });

    // An unnamed DisplayConfig record cannot safely donate model, port,
    // serial or internal-panel status to an arbitrary clone found by GDI.
    let mut identities =
        std::collections::HashMap::<String, std::collections::HashSet<String>>::new();
    for screen in config.iter().chain(&gdi).filter(|s| !s.id.is_empty()) {
        identities
            .entry(screen.source.to_ascii_uppercase())
            .or_default()
            .insert(screen.id.to_ascii_uppercase());
    }
    let mut all = Vec::<Screen>::new();
    for item in config.into_iter().chain(gdi) {
        if item.id.is_empty()
            && identities
                .get(&item.source.to_ascii_uppercase())
                .is_some_and(|ids| ids.len() > 1)
        {
            continue;
        }
        let matches = |s: &&Screen| s.source.eq_ignore_ascii_case(&item.source);
        let same = all
            .iter()
            .enumerate()
            .find(|(_, s)| s.source.eq_ignore_ascii_case(&item.source) && s.id == item.id)
            .map(|(index, _)| index);
        let single = if same.is_none() && all.iter().filter(matches).count() == 1 {
            all.iter().position(|s| {
                s.source.eq_ignore_ascii_case(&item.source)
                    && (s.id.is_empty() || item.id.is_empty())
            })
        } else {
            None
        };
        let Some(index) = same.or(single) else {
            all.push(item);
            continue;
        };
        let old = &mut all[index];
        if old.id.is_empty() && !item.id.is_empty() {
            old.id = item.id;
            old.interface = item.interface
        }
        if old.serial.is_none() {
            old.serial = item.serial
        }
        if generic(&old.model) && !generic(&item.model) {
            old.model = item.model
        }
        if old.connector.is_empty() {
            old.connector = item.connector
        }
        old.internal |= item.internal;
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

#[test]
fn placeholder_serial_numbers_do_not_identify_a_panel() {
    let mut block = [0u8; 128];
    block[..8].copy_from_slice(&[0, 255, 255, 255, 255, 255, 255, 0]);
    block[75] = 0xff;
    for serial in [
        "00000000",
        "FFFFFF",
        "N/A",
        "Unknown",
        "None",
        "Bad|value",
        "AB\nCD",
    ] {
        block[77..90].fill(0);
        block[77..77 + serial.len()].copy_from_slice(serial.as_bytes());
        block[127] = block[..127].iter().fold(0u8, |a, b| a.wrapping_sub(*b));
        assert_eq!(edid(&block).unwrap().1, None, "{serial}");
    }
    block[12..16].copy_from_slice(&0x4321u32.to_le_bytes());
    block[127] = block[..127].iter().fold(0u8, |a, b| a.wrapping_sub(*b));
    assert_eq!(edid(&block).unwrap().1.as_deref(), Some("00004321"));
}

#[test]
fn normalize_display_paths_skip_inactive_targets() {
    let expected = r"DISPLAY\ABC0123\5&112&0&UID777";
    for path in [
        r"\\?\DISPLAY#abc0123#5&112&0&UID777#{guid}",
        r"\??\display#ABC0123#5&112&0&uid777#{guid}",
        expected,
    ] {
        assert_eq!(instance(path), expected);
    }
    for path in [
        r"\\.\DISPLAY2",
        r"\\?\DISPLAY#ABC#",
        r"DISPLAY#..#UID1",
        r"USB#FOO#BAR",
    ] {
        assert!(instance(path).is_empty());
    }
    let test = |flag, path: &str| {
        let mut m = DISPLAY_DEVICEW {
            StateFlags: flag,
            ..Default::default()
        };
        for (field, word) in m.DeviceID.iter_mut().zip(path.encode_utf16()) {
            *field = word
        }
        m
    };
    let list = [
        test(DISPLAY_DEVICE_STATE_FLAGS(0), r"DISPLAY#OTHER#UID1"),
        test(DISPLAY_DEVICE_ACTIVE, r"DISPLAY#ABC0123#5&112&0&UID777"),
    ];
    let targets = list.iter().filter_map(active).collect::<Vec<_>>();
    assert_eq!(targets.len(), 1);
    assert_eq!(targets[0].id, expected);
}

#[test]
fn topology_does_not_duplicate_a_moved_monitor() {
    let previous = Screen {
        id: r"DISPLAY\ABC\UID3".into(),
        source: r"\\.\DISPLAY1".into(),
        serial: Some("Unique".into()),
        ..Default::default()
    };
    let moved = Screen {
        source: r"\\.\DISPLAY4".into(),
        ..previous.clone()
    };
    let all = merge(vec![previous], vec![moved]);
    assert_eq!(all.len(), 1);
    assert_eq!(all[0].source, r"\\.\DISPLAY4");
    assert_eq!(all[0].key(&all), "ddc:ABC:Unique");
}
