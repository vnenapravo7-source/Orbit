#[path = "battery/history.rs"]
mod history;
use hidapi::{DeviceInfo, HidApi, HidDevice};
use hub::core::*;
use sha2::{Digest, Sha256};
use std::sync::{mpsc, Arc};
use std::time::{Duration, Instant};
use windows::Win32::Devices::Bluetooth::*;
use windows::{
    core::{GUID, PCWSTR},
    Win32::{
        Devices::{DeviceAndDriverInstallation::*, Properties::*},
        Foundation::DEVPROPKEY,
    },
};
fn address(key: &str) -> Option<u64> {
    key.split(['\\', '_', '&']).find_map(|s| {
        if s.len() == 12 {
            u64::from_str_radix(s, 16).ok().filter(|v| *v != 0)
        } else {
            None
        }
    })
}
unsafe fn connected(set: HDEVINFO, info: &SP_DEVINFO_DATA, key: &str) -> bool {
    if key.starts_with("BTHENUM") {
        if let Some(addr) = address(key) {
            let mut device = BLUETOOTH_DEVICE_INFO {
                dwSize: std::mem::size_of::<BLUETOOTH_DEVICE_INFO>() as u32,
                ..Default::default()
            };
            device.Address.Anonymous.ullLong = addr;
            if BluetoothGetDeviceInfo(None, &mut device) == 0 {
                return device.fConnected.as_bool();
            }
        }
    }
    let mut value = [0u8];
    let mut kind = DEVPROPTYPE::default();
    SetupDiGetDevicePropertyW(
        set,
        info,
        &DEVPKEY_DeviceContainer_IsConnected,
        &mut kind,
        Some(&mut value),
        None,
        0,
    )
    .is_ok()
        && kind == DEVPROP_TYPE_BOOLEAN
        && value[0] != 0
}

unsafe fn bluetooth() -> windows::core::Result<Vec<Item>> {
    let set = SetupDiGetClassDevsW(None, PCWSTR::null(), None, DIGCF_PRESENT | DIGCF_ALLCLASSES)?;
    let mut out = vec![];
    let mut info = SP_DEVINFO_DATA {
        cbSize: std::mem::size_of::<SP_DEVINFO_DATA>() as u32,
        ..Default::default()
    };
    let prop = DEVPROPKEY {
        fmtid: GUID::from_u128(0x104ea319_6ee2_4701_bd47_8ddbf425bbe5),
        pid: 2,
    };
    for i in 0.. {
        if let Err(e) = SetupDiEnumDeviceInfo(set, i, &mut info) {
            if e.code() != windows::Win32::Foundation::ERROR_NO_MORE_ITEMS.to_hresult() {
                SetupDiDestroyDeviceInfoList(set)?;
                return Err(e);
            }
            break;
        }
        let mut id = [0; 512];
        if SetupDiGetDeviceInstanceIdW(set, &info, Some(&mut id), None).is_err() {
            continue;
        }
        let key = String::from_utf16_lossy(&id)
            .trim_end_matches('\0')
            .to_string();
        if !key.starts_with("BTH") {
            continue;
        }
        let mut pct = [0u8; 1];
        let mut kind = DEVPROPTYPE::default();
        if SetupDiGetDevicePropertyW(set, &info, &prop, &mut kind, Some(&mut pct), None, 0).is_err()
            || kind != DEVPROP_TYPE_BYTE
            || pct[0] > 100
        {
            continue;
        }
        let mut name = "Устройство".to_string();
        for p in [DEVPKEY_Device_FriendlyName, DEVPKEY_Device_DeviceDesc] {
            let mut data = [0u8; 512];
            if SetupDiGetDevicePropertyW(set, &info, &p, &mut kind, Some(&mut data), None, 0)
                .is_ok()
                && kind == DEVPROP_TYPE_STRING
            {
                name = String::from_utf16_lossy(
                    &data
                        .chunks_exact(2)
                        .map(|p| u16::from_le_bytes([p[0], p[1]]))
                        .take_while(|x| *x != 0)
                        .collect::<Vec<_>>(),
                );
                break;
            }
        }
        let live = connected(set, &info, &key);
        let name = format!("{name} · Bluetooth");
        out.push(Item(
            key,
            name,
            if live { pct[0] as i32 } else { -1 },
            false,
        ))
    }
    SetupDiDestroyDeviceInfoList(set)?;
    Ok(out)
}
fn listen(d: &HidDevice, parse: impl Fn(&[u8]) -> Option<i32>) -> Option<i32> {
    let start = Instant::now();
    let mut b = [0; 65];
    while start.elapsed() < Duration::from_millis(550) {
        let n = d.read_timeout(&mut b, 50).ok()?;
        if let Some(level) = parse(&b[..n]) {
            return Some(level);
        }
    }
    None
}
fn has(d: &HidDevice, id: u8) -> bool {
    let mut desc = [0; 4096];
    let Ok(n) = d.get_report_descriptor(&mut desc) else {
        return false;
    };
    let mut i = 0;
    while i + 1 < n {
        let k = desc[i];
        if k == 0x85 && desc[i + 1] == id {
            return true;
        }
        i += if k == 0xfe {
            3 + desc[i + 1] as usize
        } else {
            1 + [0, 1, 2, 4][(k & 3) as usize]
        };
    }
    false
}
fn compx(b: &[u8], id: u8) -> Option<i32> {
    if b.len() != 17
        || b[..3] != [id, 4, 0]
        || b[6] > 100
        || b[7] > 2
        || (id == 9 && b[5..8] == [0, 0, 0])
        || b.iter().fold(0u8, |a, v| a.wrapping_add(*v)) != 0x55
    {
        return None;
    }
    Some(b[6] as i32)
}
fn wl(b: &[u8]) -> Option<i32> {
    b.strip_prefix(&[0])
        .unwrap_or(b)
        .get(..8)
        .filter(|s| matches!(s[0], 0xa1 | 0xa2) && s[3..6] == [2, 0, 0x83] && s[7] <= 100)
        .map(|s| s[7] as i32)
}
fn beast(d: &HidDevice) -> Option<i32> {
    let mut q = [0; 65];
    q[1..7].copy_from_slice(&[0, 0, 2, 2, 0, 0x83]);
    d.send_feature_report(&q).ok()?;
    for _ in 0..10 {
        std::thread::sleep(Duration::from_millis(50));
        let mut b = [0; 65];
        if let Ok(n) = d.get_feature_report(&mut b) {
            if let Some(v) = wl(&b[..n]) {
                return Some(v);
            }
        }
    }
    None
}
fn yogo(d: &HidDevice) -> Option<i32> {
    for (cmd, seq) in [(16, 1), (48, 2)] {
        let mut b = [0; 33];
        b[1] = 0xaa;
        b[2] = cmd;
        b[6] = seq;
        if d.write(&b).ok()? != 33 {
            return None;
        }
    }
    listen(d, |b| {
        let b = b.strip_prefix(&[0]).unwrap_or(b);
        if b.len() == 32 && b[..2] == [0xaa, 48] && b[5] == 2 && b[8] <= 100 && b[9] <= 2 {
            Some(b[8] as i32)
        } else {
            None
        }
    })
}
#[derive(Clone, Copy, PartialEq, Eq)]
enum Model {
    Beast,
    Yogo,
    Kick,
    Lamzu,
    Compx,
    Graphite,
}
fn model(i: &DeviceInfo) -> Option<Model> {
    let product = i
        .product_string()
        .unwrap_or("")
        .to_ascii_uppercase()
        .replace([' ', '-'], "");
    Some(match (i.vendor_id(), i.product_id(), i.usage_page()) {
        (0x36a7, 0xa860, 0xffff) => Model::Beast,
        (0x373b, _, 0xff60) if product.contains("YOGO75") && i.usage() == 0x61 => Model::Yogo,
        (0x19f5, 0x3247, 12) if i.usage() == 1 && product.contains("KICK75") => Model::Kick,
        (0x3554, 0xf50d | 0xf510, 0xff00..=0xffff) => Model::Lamzu,
        (0x25a7, 0xfa7c, 0xff01) if i.interface_number() == 1 => Model::Compx,
        (0x10d6, 0x4801, _) => Model::Graphite,
        _ => return None,
    })
}

// Windows assigns separate HID paths to top-level collections on the same receiver.
fn receiver(path: &str) -> String {
    let path = path.to_ascii_lowercase();
    let Some((head, tail)) = path.split_once("&col") else {
        return path;
    };
    let Some((col, instance)) = tail.split_once('#') else {
        return path;
    };
    if col.len() != 2 || u8::from_str_radix(col, 16).is_err() {
        return path;
    }
    let id = instance.split('#').next().unwrap_or_default();
    let Some((stem, num)) = id.rsplit_once('&') else {
        return path;
    };
    if num.len() != 4 || u16::from_str_radix(num, 16).is_err() {
        return path;
    }
    format!("{head}#{stem}")
}

fn measure(api: &HidApi, i: &DeviceInfo, m: Model) -> Option<i32> {
    if m == Model::Graphite {
        return None;
    }
    let d = i.open_device(api).ok()?;
    let mut query = [0; 17];
    query[0] = 8;
    query[1] = 4;
    query[16] = 0x49;
    match m {
        Model::Beast => beast(&d),
        Model::Yogo => yogo(&d),
        Model::Kick => listen(&d, |b| match b {
            [3, n, 3] if *n <= 100 => Some(*n as i32),
            [3, _, 4] => Some(-2),
            _ => None,
        }),
        Model::Lamzu if has(&d, 8) && d.write(&query).ok() == Some(17) => {
            listen(&d, |b| compx(b, 8))
        }
        Model::Compx => {
            let id = receiver(&i.path().to_string_lossy());
            let mut peers = api.device_list().filter(|j| {
                j.vendor_id() == 0x25a7
                    && j.product_id() == 0xfa7c
                    && j.usage_page() == 0xff02
                    && j.interface_number() == 1
                    && receiver(&j.path().to_string_lossy()) == id
            });
            let tx = peers.next()?;
            if peers.next().is_some() {
                return None;
            }
            let tx = tx.open_device(api).ok()?;
            if !has(&tx, 8) || !has(&d, 9) {
                return None;
            }
            tx.send_feature_report(&query).ok()?;
            listen(&d, |b| compx(b, 9))
        }
        _ => None,
    }
}

fn hid() -> Output {
    let api = Arc::new(HidApi::new().map_err(|e| e.to_string())?);
    let mut groups = std::collections::BTreeMap::<String, Vec<_>>::new();
    for i in api.device_list() {
        if let Some(m) = model(i) {
            groups
                .entry(receiver(&i.path().to_string_lossy()))
                .or_default()
                .push((i.clone(), m));
        }
    }
    let mut out = vec![];
    let (send, recv) = mpsc::channel();
    for (path, devices) in groups {
        let m = devices[0].1;
        let hash = format!("{:x}", Sha256::digest(path.as_bytes()));
        let id = &hash[..5];
        let title = match m {
            Model::Beast => format!("WLmouse Beast G · USB {id}"),
            Model::Yogo => "ATK YOGO 75 Pro · HID".into(),
            Model::Kick => "NuPhy Kick75 · QMK".into(),
            Model::Lamzu => "Lamzu Atlantis OG V2 PRO · HID".into(),
            Model::Compx => format!("CompX · 2,4 ГГц {id}"),
            Model::Graphite => "IO Graphite 2 FE · не поддерживается".into(),
        };
        let index = out.len();
        out.push(Item(format!("hid:{hash}"), title, -1, false));
        if m == Model::Graphite {
            continue;
        }
        let api = api.clone();
        let send = send.clone();
        std::thread::Builder::new()
            .spawn(move || {
                let result = devices.iter().find_map(|(i, m)| measure(&api, i, *m));
                let _ = send.send((index, result));
            })
            .map_err(|e| e.to_string())?;
    }
    drop(send);
    // A blocked feature report must not hold up the other receivers. The worker
    // process exits after one scan, closing outstanding handles.
    collect_readings(
        &mut out,
        &recv,
        Instant::now() + Duration::from_millis(1300),
    );
    Ok(out)
}

fn collect_readings(
    out: &mut [Item],
    recv: &mpsc::Receiver<(usize, Option<i32>)>,
    deadline: Instant,
) {
    while let Ok((index, result)) =
        recv.recv_timeout(deadline.saturating_duration_since(Instant::now()))
    {
        out[index].2 = result.unwrap_or(-1)
    }
}

fn scan() -> Output {
    let (send, recv) = mpsc::channel();
    for reader in [hid as fn() -> Output, || unsafe {
        bluetooth().map_err(|e| e.to_string())
    }] {
        let tx = send.clone();
        std::thread::spawn(move || {
            let _ = tx.send(reader());
        });
    }
    drop(send);
    let deadline = Instant::now() + Duration::from_secs(4);
    let mut rows = vec![];
    let mut errors = vec![];
    for _ in 0..2 {
        match recv.recv_timeout(deadline.saturating_duration_since(Instant::now())) {
            Ok(Ok(items)) => rows.extend(items),
            Ok(Err(e)) => errors.push(e),
            Err(_) => {
                errors.push("Источник заряда не ответил".into());
                break;
            }
        }
    }
    rows.sort_by(|a, b| a.0.cmp(&b.0));
    if let Err(e) = history::update(&mut rows) {
        eprintln!("История заряда: {e}");
        errors.push(e);
    }
    if rows.is_empty() && !errors.is_empty() {
        return Err(errors.join(" · "));
    }
    Ok(rows)
}

fn main() {
    worker(|_| scan())
}
#[test]
fn validate() {
    assert_eq!(wl(&[0, 0xa1, 0, 0, 2, 0, 0x83, 0, 67]), Some(67));
    assert_eq!(wl(&[0xa1, 0, 0, 2, 0, 0x83, 0, 255]), None);
    assert_eq!(wl(&[1, 0xa1, 0, 0, 2, 0, 0x83, 0, 67]), None);
    assert_eq!(compx(&[0; 17], 9), None);
    let mut packet = [0u8; 17];
    packet[0] = 9;
    packet[1] = 4;
    packet[6] = 35;
    packet[16] = 0x55 - 9 - 4 - 35;
    assert_eq!(compx(&packet, 9), Some(35));
    packet[6] = 34;
    assert_eq!(compx(&packet, 9), None);
}
#[test]
fn distinct_receivers_share_only_their_own_collections() {
    let rx = receiver(r"hid#vid_25a7&pid_fa7c&mi_01&col01#7&abcd&0&0000#{guid}");
    assert_eq!(
        rx,
        receiver(r"HID#VID_25A7&PID_FA7C&MI_01&COL02#7&abcd&0&0001#{guid}")
    );
    assert_ne!(
        rx,
        receiver(r"hid#vid_25a7&pid_fa7c&mi_01&col01#7&abce&0&0000#{guid}")
    );
}
#[test]
fn bluetooth_instance() {
    assert_eq!(
        address(r"BTHENUM\DEV_AABBCCDDEEFF\7&fa&0"),
        Some(0xaabbccddeeff)
    );
    assert_eq!(address(r"BTHENUM\DEV_000000000000\7&fa&0"), None);
}

#[test]
fn silent_receiver_does_not_discard_successful_readings() {
    let (sender, receiver) = mpsc::channel();
    let mut rows = [
        Item("a".into(), "A".into(), -1, false),
        Item("b".into(), "B".into(), -1, false),
    ];
    sender.send((1, Some(64))).unwrap();
    // A keeps its sender open but returns nothing before the deadline.
    collect_readings(
        &mut rows,
        &receiver,
        Instant::now() + Duration::from_millis(10),
    );
    assert_eq!((rows[0].2, rows[1].2), (-1, 64));
    sender.send((0, Some(25))).unwrap();
    assert_eq!(rows[0].2, -1);
}
