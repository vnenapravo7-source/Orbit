use super::{address, pool, Identity, Origin, Reading, Sender};
use std::ffi::OsString;
use std::fs::OpenOptions;
use std::mem::size_of;
use std::os::windows::{ffi::OsStringExt, fs::OpenOptionsExt, io::AsRawHandle};
use windows::{
    core::{GUID, PCWSTR},
    Win32::{
        Devices::{Bluetooth::*, DeviceAndDriverInstallation::*, Properties::*},
        Foundation::{DEVPROPKEY, ERROR_NO_MORE_ITEMS, HANDLE},
    },
};

const BATTERY: DEVPROPKEY = DEVPROPKEY {
    fmtid: GUID::from_u128(0x104ea319_6ee2_4701_bd47_8ddbf425bbe5),
    pid: 2,
};
const SERVICE: u16 = 0x180f;
const LEVEL: u16 = 0x2a19;

struct Devices(HDEVINFO);
impl Drop for Devices {
    fn drop(&mut self) {
        if let Err(e) = unsafe { SetupDiDestroyDeviceInfoList(self.0) } {
            eprintln!("Закрытие списка Bluetooth: {e}");
        }
    }
}
fn info() -> SP_DEVINFO_DATA {
    SP_DEVINFO_DATA {
        cbSize: size_of::<SP_DEVINFO_DATA>() as u32,
        ..Default::default()
    }
}
fn property<const N: usize>(node: u32, key: &DEVPROPKEY, kind: DEVPROPTYPE) -> Option<[u8; N]> {
    let mut buffer = [0; N];
    let mut actual = DEVPROPTYPE::default();
    let mut size = N as u32;
    let status = unsafe {
        CM_Get_DevNode_PropertyW(
            node,
            key,
            &mut actual,
            Some(buffer.as_mut_ptr()),
            &mut size,
            0,
        )
    };
    (status == CR_SUCCESS && actual == kind && size <= N as u32 && size != 0).then_some(buffer)
}
fn name_property(node: u32, key: &DEVPROPKEY) -> Option<String> {
    let data = property::<1024>(node, key, DEVPROP_TYPE_STRING)?;
    let words = data
        .chunks_exact(2)
        .map(|p| u16::from_le_bytes([p[0], p[1]]))
        .take_while(|c| *c != 0)
        .collect::<Vec<_>>();
    let name = String::from_utf16_lossy(&words);
    (!name.trim().is_empty()).then_some(name)
}
// Windows instance IDs are case-insensitive. Keep the original key for
// stored profiles and normalize only the enumerator used for classification.
fn enumerator(key: &str) -> String {
    key.split('\\')
        .next()
        .unwrap_or_default()
        .to_ascii_uppercase()
}
fn remote(key: &str) -> bool {
    matches!(
        enumerator(key).as_str(),
        "BTHENUM" | "BTHLE" | "BTHLEDEVICE" | "BTHHFENUM"
    )
}
fn instance(node: u32) -> Option<String> {
    let mut id = [0; 512];
    if unsafe { CM_Get_Device_IDW(node, &mut id, 0) } != CR_SUCCESS {
        return None;
    }
    let end = id.iter().position(|v| *v == 0)?;
    (end > 0).then(|| String::from_utf16_lossy(&id[..end]))
}
fn parent(node: u32) -> Option<u32> {
    let mut next = 0;
    (unsafe { CM_Get_Parent(&mut next, node, 0) } == CR_SUCCESS && next != node).then_some(next)
}
fn id(node: u32) -> Option<u128> {
    let bytes = property::<16>(node, &DEVPKEY_Device_ContainerId, DEVPROP_TYPE_GUID)?;
    let native = GUID::from_values(
        u32::from_le_bytes(bytes[..4].try_into().ok()?),
        u16::from_le_bytes(bytes[4..6].try_into().ok()?),
        u16::from_le_bytes(bytes[6..8].try_into().ok()?),
        bytes[8..].try_into().ok()?,
    );
    super::container_id(native.to_u128())
}

// A NuPhy product string may be missing while the radio is switching modes.
// Walk only this HID path's own USB parents. Never identify another keyboard
// on a shared VID/PID by looking up the first matching machine-wide device.
fn hid_instance(path: &str) -> Option<String> {
    let symbol = path.strip_prefix(r"\\?\")?;
    let (body, _) = symbol.rsplit_once("#{")?;
    if !body.to_ascii_uppercase().starts_with("HID#") || body.matches('#').count() != 2 {
        return None;
    }
    Some(body.replace('#', "\\"))
}
fn hid_node(path: &str) -> Option<u32> {
    let node = hid_instance(path)?;
    let text = node.encode_utf16().chain([0]).collect::<Vec<_>>();
    let mut dev = 0;
    (unsafe { CM_Locate_DevNodeW(&mut dev, PCWSTR(text.as_ptr()), CM_LOCATE_DEVNODE_NORMAL) }
        == CR_SUCCESS)
        .then_some(dev)
}
pub(super) fn hid_identity(path: &str) -> Identity {
    let Some(node) = hid_node(path) else {
        return Identity::default();
    };
    let mut identity = Identity {
        container: id(node),
        address: None,
    };
    // Bluetooth HID collections sometimes have a service-specific container
    // but their *own* parent identifies the same remote device as GATT.
    // Stop immediately at USB, a local radio or an unrelated enumerator.
    let mut current = node;
    for _ in 0..4 {
        let Some(next) = parent(current) else { break };
        let Some(key) = instance(next) else { break };
        if !remote(&key) {
            break;
        }
        identity.container = identity.container.or_else(|| id(next));
        if let Some(remote) = address(&key) {
            identity.address = Some(remote);
            break;
        }
        current = next;
    }
    identity
}
pub(super) fn kick_parent(path: &str) -> bool {
    let Some(mut dev) = hid_node(path) else {
        return false;
    };
    for _ in 0..5 {
        let Some(next) = parent(dev) else {
            return false;
        };
        dev = next;
        if instance(dev).is_some_and(|s| {
            s.to_ascii_uppercase()
                .starts_with(r"USB\VID_19F5&PID_3247\")
        }) {
            return name_property(dev, &DEVPKEY_Device_BusReportedDeviceDesc)
                .is_some_and(|s| super::normalized(&s).starts_with("NUPHYKICK75"));
        }
    }
    false
}

struct Device {
    key: String,
    name: String,
    identity: Identity,
    connected: Option<bool>,
}
fn device(mut node: u32, key: String) -> Device {
    let mut identity = Identity {
        container: id(node),
        address: address(&key),
    };
    let mut connected = None;
    let mut name = None;
    for _ in 0..5 {
        if connected.is_none() {
            connected = property::<1>(
                node,
                &DEVPKEY_DeviceContainer_IsConnected,
                DEVPROP_TYPE_BOOLEAN,
            )
            .map(|v| v[0] != 0);
        }
        let label = [
            DEVPKEY_DeviceContainer_FriendlyName,
            DEVPKEY_Device_FriendlyName,
            DEVPKEY_Device_BusReportedDeviceDesc,
        ]
        .iter()
        .find_map(|p| name_property(node, p));
        if label.is_some() {
            name = label;
        } else if name.is_none() {
            name = name_property(node, &DEVPKEY_Device_DeviceDesc);
        }
        let Some(next) = parent(node) else { break };
        let Some(text) = instance(next) else { break };
        if !remote(&text) {
            break;
        }
        if identity.container.is_none() {
            identity.container = id(next);
        }
        if identity.address.is_none() {
            identity.address = address(&text);
        }
        node = next;
    }
    Device {
        key,
        name: name.unwrap_or_else(|| "Устройство".into()),
        identity,
        connected,
    }
}
fn classic_connected(address: u64) -> Option<bool> {
    let mut info = BLUETOOTH_DEVICE_INFO {
        dwSize: size_of::<BLUETOOTH_DEVICE_INFO>() as u32,
        ..Default::default()
    };
    info.Address.Anonymous.ullLong = address;
    if unsafe { BluetoothGetDeviceInfo(None, &mut info) } != 0 {
        return None;
    }
    Some(info.fConnected.as_bool())
}
fn windows_reading(mut dev: Device, pct: u8) -> Option<Reading> {
    if !enumerator(&dev.key).starts_with("BTHLE") {
        if let Some(value) = dev.identity.address.and_then(classic_connected) {
            dev.connected = Some(value);
        }
    }
    // A cached percentage alone does not establish a current connection.
    if dev.connected != Some(true) || pct > 100 {
        return None;
    }
    Some(Reading::new(
        dev.key,
        format!("{} · Bluetooth", dev.name),
        i32::from(pct),
        dev.identity,
        Origin::Bluetooth,
    ))
}
pub(super) fn windows(tx: Sender) -> Result<(), String> {
    let set = Devices(
        unsafe {
            SetupDiGetClassDevsW(None, PCWSTR::null(), None, DIGCF_PRESENT | DIGCF_ALLCLASSES)
        }
        .map_err(|e| format!("Bluetooth: {e}"))?,
    );
    let mut data = info();
    let mut candidates = vec![];
    for index in 0.. {
        if let Err(e) = unsafe { SetupDiEnumDeviceInfo(set.0, index, &mut data) } {
            if e.code() != ERROR_NO_MORE_ITEMS.to_hresult() {
                return Err(format!("Список Bluetooth: {e}"));
            }
            break;
        }
        let Some(key) = instance(data.DevInst) else {
            continue;
        };
        if !enumerator(&key).starts_with("BTH") {
            continue;
        }
        let Some([level]) = property::<1>(data.DevInst, &BATTERY, DEVPROP_TYPE_BYTE) else {
            continue;
        };
        if level <= 100 {
            candidates.push((device(data.DevInst, key), level));
        }
    }
    // One slow radio query cannot hold back another live receiver.
    pool(tx, candidates, 4, |(d, n)| windows_reading(d, n))
}

fn uuid_matches(uuid: &BTH_LE_UUID, wanted: u16) -> bool {
    // SAFETY: the discriminator selects the matching field of BTH_LE_UUID.
    unsafe {
        if uuid.IsShortUuid {
            uuid.Value.ShortUuid == wanted
        } else {
            uuid.Value.LongUuid
                == GUID::from_u128((u128::from(wanted) << 96) | 0x0000_1000_8000_0080_5f9b_34fb)
        }
    }
}
fn gatt_level(handle: HANDLE) -> Option<i32> {
    // Inspect only the list of already discovered services/characteristics.
    // The single live read is Battery Level on the standard Battery Service.
    let mut count = 0u16;
    let mut services = [BTH_LE_GATT_SERVICE::default(); 128];
    unsafe {
        BluetoothGATTGetServices(
            handle,
            Some(&mut services),
            &mut count,
            BLUETOOTH_GATT_FLAG_NONE,
        )
    }
    .ok()?;
    for service in services
        .get(..count as usize)?
        .iter()
        .filter(|s| uuid_matches(&s.ServiceUuid, SERVICE))
    {
        let mut fields = [BTH_LE_GATT_CHARACTERISTIC::default(); 64];
        let mut n = 0u16;
        if unsafe {
            BluetoothGATTGetCharacteristics(
                handle,
                Some(service),
                Some(&mut fields),
                &mut n,
                BLUETOOTH_GATT_FLAG_NONE,
            )
        }
        .is_err()
        {
            continue;
        }
        for field in fields
            .get(..n as usize)?
            .iter()
            .filter(|f| f.IsReadable && uuid_matches(&f.CharacteristicUuid, LEVEL))
        {
            let mut value = BTH_LE_GATT_CHARACTERISTIC_VALUE::default();
            let read = unsafe {
                BluetoothGATTGetCharacteristicValue(
                    handle,
                    field,
                    size_of::<BTH_LE_GATT_CHARACTERISTIC_VALUE>() as u32,
                    Some(&mut value),
                    None,
                    BLUETOOTH_GATT_FLAG_FORCE_READ_FROM_DEVICE,
                )
            };
            if read.is_ok() && value.DataSize == 1 && value.Data[0] <= 100 {
                return Some(i32::from(value.Data[0]));
            }
        }
    }
    None
}
fn probe((dev, path): (Device, OsString)) -> Option<Reading> {
    if dev.connected == Some(false) {
        return None;
    }
    let file = OpenOptions::new()
        .read(true)
        .share_mode(3)
        .open(path)
        .ok()?;
    let value = gatt_level(HANDLE(file.as_raw_handle()))?;
    Some(Reading::new(
        dev.key,
        format!("{} · Bluetooth LE", dev.name),
        value,
        dev.identity,
        Origin::Gatt,
    ))
}
pub(super) fn ble(tx: Sender) -> Result<(), String> {
    let guid = GUID_BLUETOOTHLE_DEVICE_INTERFACE;
    let set = Devices(
        unsafe {
            SetupDiGetClassDevsW(
                Some(&guid),
                PCWSTR::null(),
                None,
                DIGCF_PRESENT | DIGCF_DEVICEINTERFACE,
            )
        }
        .map_err(|e| format!("Bluetooth LE: {e}"))?,
    );
    let mut candidates = vec![];
    for index in 0.. {
        let mut item = SP_DEVICE_INTERFACE_DATA {
            cbSize: size_of::<SP_DEVICE_INTERFACE_DATA>() as u32,
            ..Default::default()
        };
        if let Err(e) = unsafe { SetupDiEnumDeviceInterfaces(set.0, None, &guid, index, &mut item) }
        {
            if e.code() != ERROR_NO_MORE_ITEMS.to_hresult() {
                return Err(format!("Список Bluetooth LE: {e}"));
            }
            break;
        }
        let mut data = info();
        // SP_DEVICE_INTERFACE_DETAIL_DATA_W has a trailing variable-length
        // UTF-16 device path. u32 storage satisfies its native alignment.
        let mut storage = [0u32; 1024];
        let raw = storage
            .as_mut_ptr()
            .cast::<SP_DEVICE_INTERFACE_DETAIL_DATA_W>();
        let bytes = std::mem::size_of_val(&storage);
        let path = unsafe {
            (*raw).cbSize = size_of::<SP_DEVICE_INTERFACE_DETAIL_DATA_W>() as u32;
            if SetupDiGetDeviceInterfaceDetailW(
                set.0,
                &item,
                Some(raw),
                bytes as u32,
                None,
                Some(&mut data),
            )
            .is_err()
            {
                continue;
            }
            let start = std::ptr::addr_of!((*raw).DevicePath).cast::<u16>();
            let words = std::slice::from_raw_parts(
                start,
                (bytes - std::mem::offset_of!(SP_DEVICE_INTERFACE_DETAIL_DATA_W, DevicePath)) / 2,
            );
            let Some(end) = words.iter().position(|v| *v == 0) else {
                continue;
            };
            OsString::from_wide(&words[..end])
        };
        let Some(key) = instance(data.DevInst) else {
            continue;
        };
        candidates.push((device(data.DevInst, key), path));
    }
    pool(tx, candidates, 6, probe)
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn mixed_case_bluetooth_parents_stop_at_the_radio() {
        for kind in ["bthenum", "BtHle", "bthledevice", "bthhfenum"] {
            assert!(remote(&format!(r"{kind}\DEV_AA11BB22CC33\7&0")));
        }
        assert!(!remote(r"BthUsb\radio\0"));
        assert!(!remote(r"USB\BTHLE\0"));
    }
    #[test]
    fn only_standard_battery_uuids() {
        let short = BTH_LE_UUID {
            IsShortUuid: true,
            Value: BTH_LE_UUID_0 { ShortUuid: LEVEL },
        };
        let long = BTH_LE_UUID {
            IsShortUuid: false,
            Value: BTH_LE_UUID_0 {
                LongUuid: GUID::from_u128(0x0000_180f_0000_1000_8000_0080_5f9b_34fb),
            },
        };
        assert!(uuid_matches(&short, LEVEL));
        assert!(uuid_matches(&long, SERVICE));
        assert!(!uuid_matches(&long, LEVEL));
    }
    #[test]
    fn disconnected_or_unknown_ble_cache_is_skipped() {
        for connected in [None, Some(false), Some(true)] {
            let item = Device {
                key: "BTHLE".into(),
                name: "Тест".into(),
                connected,
                identity: Identity::default(),
            };
            assert_eq!(windows_reading(item, 43).is_some(), connected == Some(true));
        }
    }
    #[test]
    fn only_own_hid_device_id() {
        assert_eq!(
            hid_instance(r"\\?\hid#vid_19f5&pid_3247&col02#abc&0000#{guid}").as_deref(),
            Some(r"hid\vid_19f5&pid_3247&col02\abc&0000")
        );
        assert!(hid_instance(r"\\?\usb#vid_19f5&pid_3247#x#{guid}").is_none());
    }
}
