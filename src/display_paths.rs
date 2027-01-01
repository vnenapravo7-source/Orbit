use windows::Win32::{
    Devices::Display::*,
    Foundation::{ERROR_INSUFFICIENT_BUFFER, ERROR_SUCCESS},
};

pub fn active() -> Vec<DISPLAYCONFIG_PATH_INFO> {
    for _ in 0..3 {
        let flags = QDC_ONLY_ACTIVE_PATHS;
        let (mut count, mut mode_count) = (0, 0);
        if unsafe { GetDisplayConfigBufferSizes(flags, &mut count, &mut mode_count) }
            != ERROR_SUCCESS
            || count == 0
            || count > 512
            || mode_count > 4096
        {
            break;
        }
        let mut paths = vec![DISPLAYCONFIG_PATH_INFO::default(); count as usize];
        let mut modes = vec![DISPLAYCONFIG_MODE_INFO::default(); mode_count as usize];
        match unsafe {
            QueryDisplayConfig(
                flags,
                &mut count,
                paths.as_mut_ptr(),
                &mut mode_count,
                modes.as_mut_ptr(),
                None,
            )
        } {
            ERROR_INSUFFICIENT_BUFFER => continue,
            ERROR_SUCCESS => {
                paths.truncate(count as usize);
                return paths;
            }
            _ => break,
        }
    }
    Vec::new()
}

pub fn source(path: &DISPLAYCONFIG_PATH_INFO) -> Option<String> {
    let mut name = DISPLAYCONFIG_SOURCE_DEVICE_NAME::default();
    name.header = DISPLAYCONFIG_DEVICE_INFO_HEADER {
        r#type: DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
        size: std::mem::size_of_val(&name) as u32,
        adapterId: path.sourceInfo.adapterId,
        id: path.sourceInfo.id,
    };
    if unsafe { DisplayConfigGetDeviceInfo(std::ptr::addr_of_mut!(name).cast()) } != 0 {
        return None;
    }
    let raw = name
        .viewGdiDeviceName
        .split(|v| *v == 0)
        .next()
        .unwrap_or_default();
    let value = String::from_utf16_lossy(raw).trim().to_owned();
    (!value.is_empty()).then_some(value)
}

pub fn signal_depth(path: &DISPLAYCONFIG_PATH_INFO) -> Option<u32> {
    let mut info = DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO::default();
    info.header = DISPLAYCONFIG_DEVICE_INFO_HEADER {
        r#type: DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO,
        size: std::mem::size_of_val(&info) as u32,
        adapterId: path.targetInfo.adapterId,
        id: path.targetInfo.id,
    };
    if unsafe { DisplayConfigGetDeviceInfo(std::ptr::addr_of_mut!(info).cast()) } != 0 {
        return None;
    }
    (1..=64)
        .contains(&info.bitsPerColorChannel)
        .then_some(info.bitsPerColorChannel)
}
