// List interface paths without opening all keyboards, mice, and receivers.
// A plug/unplug between the size and data calls is expected and retried.
use windows::{
    core::{GUID, PCWSTR},
    Win32::Devices::DeviceAndDriverInstallation::*,
};

const HID: GUID = GUID::from_u128(0x4d1e_55b2_f16f_11cf_88cb_0011_1100_0030);
fn paths(buffer: &[u16]) -> Vec<String> {
    buffer
        .split(|c| *c == 0)
        .take_while(|s| !s.is_empty())
        .filter_map(|s| String::from_utf16(s).ok())
        .filter(|s| s.to_ascii_lowercase().starts_with(r"\\?\hid#"))
        .collect()
}
pub(super) fn present() -> Result<Vec<String>, String> {
    let flag = CM_GET_DEVICE_INTERFACE_LIST_PRESENT;
    for _ in 0..3 {
        let mut size = 0u32;
        let result =
            unsafe { CM_Get_Device_Interface_List_SizeW(&mut size, &HID, PCWSTR::null(), flag) };
        if result != CR_SUCCESS || size > 1024 * 1024 {
            return Err(format!("Не удалось получить список HID ({})", result.0));
        }
        if size <= 1 {
            return Ok(vec![]);
        }
        let mut buffer = vec![0u16; size as usize];
        let status =
            unsafe { CM_Get_Device_Interface_ListW(&HID, PCWSTR::null(), &mut buffer, flag) };
        if status == CR_BUFFER_SMALL {
            continue;
        }
        if status != CR_SUCCESS {
            return Err(format!("Список HID недоступен ({})", status.0));
        }
        return Ok(paths(&buffer));
    }
    Err("Список HID изменился во время опроса".into())
}
fn hex_id(path: &str, prefix: &str, len: usize) -> Option<u16> {
    let name = path.split('#').nth(1)?;
    let value = name.split('&').find_map(|s| s.strip_prefix(prefix))?;
    if value.len() != len {
        return None;
    }
    u16::from_str_radix(value, 16).ok()
}
pub(super) fn vendor_pair(path: &str) -> Option<(u16, u16)> {
    let low = path.to_ascii_lowercase();
    Some((hex_id(&low, "vid_", 4)?, hex_id(&low, "pid_", 4)?))
}
pub(super) fn interface(path: &str) -> i32 {
    hex_id(&path.to_ascii_lowercase(), "mi_", 2)
        .map(i32::from)
        .unwrap_or(-1)
}
pub(super) fn known(path: &str) -> bool {
    match vendor_pair(path) {
        Some((0x36a7, pid)) => super::beast_name(pid).is_some(),
        Some((0x373b, _) | (0x19f5, 0x3247) | (0x3554, 0xf50d | 0xf510) | (0x25a7, 0xfa7c)) => true,
        Some((0x1038, _) | (0x03f0, _) | (0x1b1c, _) | (0x054c, 0x0ec2)) => true,
        _ => false,
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_present_hid_paths_and_exact_identifiers() {
        let one = r"\\?\HID#VID_25A7&PID_FA7C&MI_01&Col02#abc&1234#{guid}";
        let two = r"\\?\hid#vid_36a7&pid_a860&mi_04&col14#abc&1234#{guid}";
        let text = format!("{one}\0{two}\0\\\\?\\usb#no\0\0");
        let p = paths(&text.encode_utf16().collect::<Vec<_>>());
        assert_eq!(p, [one, two]);
        assert_eq!(vendor_pair(&p[0]), Some((0x25a7, 0xfa7c)));
        assert_eq!(interface(&p[0]), 1);
        assert!(known(&p[1]));
        assert!(!known(&p[1].replace("a860", "a860a")));
        assert!(!known(&p[1].replace("36a7&pid_a860", "10d6&pid_4801")));
        assert!(paths(&[0, 0]).is_empty());
    }
}
