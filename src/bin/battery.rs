use hidapi::{HidApi, HidDevice};
use hub::core::*;
use std::time::{Duration, Instant};
use windows::{
    core::{GUID, PCWSTR},
    Win32::{
        Devices::{DeviceAndDriverInstallation::*, Properties::*},
        Foundation::DEVPROPKEY,
    },
};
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
        if SetupDiEnumDeviceInfo(set, i, &mut info).is_err() {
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
        let mut name = "Bluetooth".to_string();
        for p in [DEVPKEY_Device_FriendlyName, DEVPKEY_Device_DeviceDesc] {
            let mut data = [0u8; 512];
            if SetupDiGetDevicePropertyW(set, &info, &p, &mut kind, Some(&mut data), None, 0)
                .is_ok()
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
        out.push(Item(
            key,
            format!("{name} · Bluetooth"),
            pct[0] as i32,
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
    b.windows(8)
        .find(|s| matches!(s[0], 0xa1 | 0xa2) && s[3..6] == [2, 0, 0x83] && s[7] <= 100)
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
fn hid() -> Output {
    let api = HidApi::new().map_err(|e| e.to_string())?;
    let mut out = vec![];
    let mut seq = 0;
    let mut query = [0; 17];
    query[0] = 8;
    query[1] = 4;
    query[16] = 0x49;
    for i in api.device_list() {
        let product = i
            .product_string()
            .unwrap_or("")
            .to_ascii_uppercase()
            .replace([' ', '-'], "");
        let device = || i.open_device(&api).ok();
        let (name, level) = match (i.vendor_id(), i.product_id(), i.usage_page()) {
            (0x36a7, 0xa860, 0xffff) => {
                seq += 1;
                (
                    format!("WLmouse Beast G · USB {seq}"),
                    device().as_ref().and_then(beast),
                )
            }
            (0x373b, _, 0xff60) if product.contains("YOGO75") && i.usage() == 0x61 => {
                ("ATK YOGO 75 Pro".into(), device().as_ref().and_then(yogo))
            }
            (0x19f5, 0x3247, 12) if i.usage() == 1 && product.contains("KICK75") => (
                "NuPhy Kick75".into(),
                device().and_then(|d| {
                    listen(&d, |b| match b {
                        [3, n, 3] if *n <= 100 => Some(*n as i32),
                        [3, _, 4] => Some(-2),
                        _ => None,
                    })
                }),
            ),
            (0x3554, 0xf50d | 0xf510, 0xff00..=0xffff) => {
                let Some(d) = device() else { continue };
                if !has(&d, 8) {
                    continue;
                }
                (
                    "Lamzu Atlantis".into(),
                    if d.write(&query).ok() == Some(17) {
                        listen(&d, |b| compx(b, 8))
                    } else {
                        None
                    },
                )
            }
            (0x25a7, 0xfa7c, 0xff01) if i.interface_number() == 1 => {
                let mut peers = api.device_list().filter(|j| {
                    j.vendor_id() == 0x25a7
                        && j.product_id() == 0xfa7c
                        && j.usage_page() == 0xff02
                        && j.interface_number() == 1
                });
                let Some(tx) = peers.next() else { continue };
                if peers.next().is_some() {
                    continue;
                }
                let (Some(rx), Ok(tx)) = (device(), tx.open_device(&api)) else {
                    continue;
                };
                if !has(&tx, 8) || !has(&rx, 9) {
                    continue;
                }
                (
                    "CompX · 2,4 ГГц".into(),
                    if tx.send_feature_report(&query).is_ok() {
                        listen(&rx, |b| compx(b, 9))
                    } else {
                        None
                    },
                )
            }
            _ => continue,
        };
        out.push(Item(
            i.path().to_string_lossy().into(),
            name,
            level.unwrap_or(-1),
            false,
        ))
    }
    Ok(out)
}
fn main() {
    worker(|_| {
        let bt = std::thread::spawn(|| unsafe { bluetooth() });
        let usb = hid();
        let radio = bt.join().map_err(|_| "Bluetooth")?;
        match (usb, radio) {
            (Ok(mut a), Ok(b)) => {
                a.extend(b);
                Ok(a)
            }
            (Ok(a), Err(_)) | (Err(_), Ok(a)) if !a.is_empty() => Ok(a),
            (Err(e), _) => Err(e),
            (_, Err(e)) => Err(e.to_string()),
        }
    })
}
#[test]
fn validate() {
    assert_eq!(wl(&[0, 0xa1, 0, 0, 2, 0, 0x83, 0, 67]), Some(67));
    assert_eq!(wl(&[0xa1, 0, 0, 2, 0, 0x83, 0, 255]), None);
    assert_eq!(compx(&[0; 17], 9), None);
}
