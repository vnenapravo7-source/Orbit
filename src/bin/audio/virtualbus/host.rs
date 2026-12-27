//! Minimal client for the BSD-licensed usbip-win2 VHCI ABI. The controller
//! gets an ephemeral loopback address, never the default public USB/IP port.
//! See assets/licenses/usbip-win2_BSD-2-Clause.txt, include/usbip/vhci.h.
use super::uac::SERIALS;
use std::fs::{File, OpenOptions};
use std::os::windows::{fs::OpenOptionsExt, io::AsRawHandle};
use windows::core::{GUID, PCWSTR};
use windows::Win32::{
    Devices::DeviceAndDriverInstallation::*, Foundation::HANDLE, System::IO::DeviceIoControl,
};

const INTERFACE: GUID = GUID::from_u128(0xb4030c06_dc5f_4fcc_87eb_e5515a0935c0);
const fn ioctl(id: u32) -> u32 {
    0x22c000 | (id << 2)
}
const ATTACH_ONCE: u32 = ioctl(0x806);
const DETACH: u32 = ioctl(0x801);
const IMPORTS: u32 = ioctl(0x802);
const IMPORT_BYTES: usize = 1128;
const PLUGIN_BYTES: usize = 1116;

pub fn controller() -> Result<Option<File>, String> {
    let mut count = 0u32;
    let flags = CM_GET_DEVICE_INTERFACE_LIST_PRESENT;
    unsafe {
        if CM_Get_Device_Interface_List_SizeW(&mut count, &INTERFACE, PCWSTR::null(), flags)
            != CR_SUCCESS
            || count > 65536
        {
            return Err("Не удалось опросить контроллер USB/IP".into());
        }
        if count <= 1 {
            return Ok(None);
        }
        let mut path = vec![0u16; count as usize];
        if CM_Get_Device_Interface_ListW(&INTERFACE, PCWSTR::null(), &mut path, flags) != CR_SUCCESS
        {
            return Err("Список контроллеров изменился. Повторите подключение.".into());
        }
        let mut last = None;
        for value in path.split(|v| *v == 0).filter(|v| !v.is_empty()) {
            let name = String::from_utf16(value).map_err(|e| e.to_string())?;
            match OpenOptions::new()
                .read(true)
                .write(true)
                .share_mode(3)
                .open(name)
            {
                Ok(handle) => return Ok(Some(handle)),
                Err(e) => last = Some(format!("Контроллер USB/IP недоступен ({e})")),
            }
        }
        last.map_or(Ok(None), Err)
    }
}
fn call(device: &File, code: u32, input: &[u8], output: &mut [u8]) -> Result<usize, String> {
    let mut bytes = 0;
    unsafe {
        DeviceIoControl(
            HANDLE(device.as_raw_handle()),
            code,
            Some(input.as_ptr().cast()),
            input.len() as u32,
            (!output.is_empty()).then_some(output.as_mut_ptr().cast()),
            output.len() as u32,
            Some(&mut bytes),
            None,
        )
        .map_err(|e| format!("USB/IP · {e}"))?;
    }
    Ok(bytes as usize)
}
pub fn token() -> Result<[u8; 32], String> {
    let mut entropy = [0u8; 14];
    getrandom::fill(&mut entropy).map_err(|e| e.to_string())?;
    let mut bytes = [0u8; 32];
    bytes[..2].copy_from_slice(b"1-");
    for (i, b) in entropy.iter().enumerate() {
        bytes[2 + i * 2..4 + i * 2].copy_from_slice(format!("{b:02x}").as_bytes());
    }
    Ok(bytes)
}
fn request(index: usize, port: u16, token: &[u8; 32]) -> [u8; PLUGIN_BYTES] {
    // Construct explicitly to zero ABI padding and avoid unaligned field references.
    let mut req = [0u8; PLUGIN_BYTES];
    req[..4].copy_from_slice(&(PLUGIN_BYTES as u32).to_le_bytes());
    req[8..40].copy_from_slice(token);
    let service = port.to_string();
    req[40..40 + service.len()].copy_from_slice(service.as_bytes());
    req[72..81].copy_from_slice(b"127.0.0.1");
    let serial = SERIALS[index];
    req[1100..1100 + serial.len()].copy_from_slice(serial.as_bytes());
    req
}
pub struct Attached {
    device: File,
    port: i32,
    token: [u8; 32],
}
impl Attached {
    pub fn new(device: File, bus: usize, service: u16, token: [u8; 32]) -> Result<Self, String> {
        let req = request(bus, service, &token);
        let mut reply = [0; 8];
        let len = call(&device, ATTACH_ONCE, &req, &mut reply)?;
        let port = i32::from_le_bytes(reply[4..].try_into().unwrap());
        if len != 8 || port <= 0 {
            return Err("Контроллер не выделил USB-порт".into());
        }
        Ok(Self {
            device,
            port,
            token,
        })
    }
    fn matches(&self) -> bool {
        let mut list = vec![0; 4 + IMPORT_BYTES * 128];
        let size = (4 + IMPORT_BYTES as u32).to_le_bytes();
        let Ok(len) = call(&self.device, IMPORTS, &size, &mut list) else {
            return false;
        };
        let Some(items) = list.get(4..len) else {
            return false;
        };
        items.chunks_exact(IMPORT_BYTES).any(|rec| {
            rec[..4] == self.port.to_le_bytes()
                && rec[4..36] == self.token
                && rec[68..78] == *b"127.0.0.1\0"
        })
    }
}
impl Drop for Attached {
    fn drop(&mut self) {
        // A port can be reused after resume. Never unplug another owner's USB.
        // On loss of the controller the non-persistent TCP session ends instead.
        if self.matches() {
            let mut out = [0u8; 8];
            out[..4].copy_from_slice(&8u32.to_le_bytes());
            out[4..].copy_from_slice(&self.port.to_le_bytes());
            let _ = call(&self.device, DETACH, &out, &mut []);
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_a_transient_local_device() {
        let key = token().unwrap();
        assert_ne!(key, token().unwrap());
        assert_eq!(key[31], 0);
        let req = request(0, 59450, &key);
        assert_eq!(&req[8..40], &key);
        assert_eq!(&req[40..46], b"59450\0");
        assert_eq!(&req[72..82], b"127.0.0.1\0");
        assert_eq!(&req[1100..1111], b"STGAMING01\0");
        assert_eq!(ATTACH_ONCE, 0x22e018);
        assert_eq!(DETACH, 0x22e004);
    }
}
