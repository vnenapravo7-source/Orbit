//! Endpoint names can be changed by the user or translated by the USB class
//! driver. Resolve virtual ports from their backing adapter before displaying
//! them or picking a physical target. The MMDevice ID remains the settings key.
use super::*;
use crate::virtualbus::uac::{NAMES, PRODUCT, VENDOR};
use hub::routes::virtual_id;
use windows::core::HSTRING;
use windows::Win32::Devices::FunctionDiscovery::{
    PKEY_DeviceInterface_FriendlyName, PKEY_Device_InstanceId,
};
use windows::Win32::UI::Shell::PropertiesSystem::IPropertyStore;

fn bus_for_instance(value: &str) -> Option<usize> {
    let id = value.to_ascii_uppercase();
    let prefix = format!("VID_{VENDOR:04X}&PID_");
    let (a, b) = id.split_once(&prefix)?;
    if !(a.ends_with("USB\\") || a.ends_with("USB#")) {
        return None;
    }
    let pid = u16::from_str_radix(b.get(..4)?, 16).ok()?;
    if !matches!(b.as_bytes().get(4), None | Some(b'&' | b'\\' | b'#')) {
        return None;
    }
    let index = pid.checked_sub(PRODUCT)? as usize;
    (index < NAMES.len()).then_some(index)
}
unsafe fn read(store: &IPropertyStore, key: &PROPERTYKEY) -> Win<String> {
    let mut prop = store.GetValue(key)?;
    let value = PropVariantToStringAlloc(&prop);
    PropVariantClear(&mut prop)?;
    Ok(owned(value?))
}
unsafe fn connector(enumerator: &IMMDeviceEnumerator, d: &IMMDevice) -> Option<usize> {
    let topology = d.Activate::<IDeviceTopology>(CLSCTX_ALL, None).ok()?;
    let connector = topology.GetConnector(0).ok()?;
    let adapter = owned(connector.GetDeviceIdConnectedTo().ok()?);
    if let Some(idx) = bus_for_instance(&adapter) {
        return Some(idx);
    }
    let device = enumerator.GetDevice(&HSTRING::from(adapter)).ok()?;
    let props = device.OpenPropertyStore(STGM_READ).ok()?;
    if let Ok(instance) = read(&props, &PKEY_Device_InstanceId) {
        if let Some(idx) = bus_for_instance(&instance) {
            return Some(idx);
        }
    }
    read(&props, &PKEY_Device_FriendlyName)
        .ok()
        .and_then(|v| virtual_id(&v))
}
pub(super) unsafe fn label(enumerator: &IMMDeviceEnumerator, d: &IMMDevice) -> Win<String> {
    let store = d.OpenPropertyStore(STGM_READ)?;
    let name = read(&store, &PKEY_Device_FriendlyName)
        .unwrap_or_default()
        .replace(['\n', '\r'], " ");
    let index = read(&store, &PKEY_DeviceInterface_FriendlyName)
        .ok()
        .and_then(|n| virtual_id(&n))
        .or_else(|| connector(enumerator, d))
        .or_else(|| virtual_id(&name));
    if let Some(idx) = index {
        if virtual_id(&name) != Some(idx) || name.trim().is_empty() {
            return Ok(NAMES[idx].into());
        }
    }
    if name.trim().is_empty() {
        return Err(windows::core::Error::from_hresult(E_FAIL));
    }
    Ok(name)
}
#[test]
fn adapter_identifies_renamed_usb_endpoints() {
    assert_eq!(
        bus_for_instance(r"\\?\usb#vid_ffff&pid_e501&mi_00#STGAMING01"),
        Some(0)
    );
    assert_eq!(bus_for_instance(r"USB\VID_FFFF&PID_E502\STCHAT01"), Some(1));
    assert_eq!(bus_for_instance(r"USB\VID_FFFF&PID_E503\STMIC01"), Some(2));
    for wrong in [
        r"USB\VID_FFFE&PID_E501",
        r"USB\VID_FFFF&PID_E504",
        r"USB\VID_FFFF&PID_E5020",
        r"HDAUDIO\VID_FFFF&PID_E501",
        r"USB\VID_FFFF&PID_",
    ] {
        assert_eq!(bus_for_instance(wrong), None);
    }
}
