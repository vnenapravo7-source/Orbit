//! Optional interactive setup; runs only after a separate confirmation and
//! standard Windows UAC. No driver from the network, PATH or the command line.
use super::host;
use flate2::read::GzDecoder;
use sha2::{Digest, Sha256};
use std::fs::{self, File};
use std::io::{Read, Write};
use std::path::PathBuf;
use windows::core::{w, BOOL, GUID, HSTRING, PCWSTR};
use windows::Win32::{
    Devices::DeviceAndDriverInstallation::*,
    Foundation::ERROR_NO_MORE_ITEMS,
    System::Com::CoTaskMemFree,
    UI::Shell::{FOLDERID_ProgramFilesX64, SHGetKnownFolderPath, KF_FLAG_DEFAULT_PATH},
};
type Result<T> = std::result::Result<T, Box<dyn std::error::Error>>;
const USB: GUID = GUID::from_u128(0x36fc9e60_c465_11cf_8056_444553540000);
const ID: &str = r"ROOT\USBIP_WIN2\UDE";
macro_rules! file {
    ($name:literal) => {
        (
            $name,
            include_bytes!(concat!("../../../../assets/usbip/", $name, ".gz")) as &'static [u8],
        )
    };
}
const FILES: [(&str, &[u8]); 6] = [
    file!("usbip2_filter.inf"),
    file!("usbip2_filter.sys"),
    file!("usbip2_filter.cat"),
    file!("usbip2_ude.inf"),
    file!("usbip2_ude.sys"),
    file!("usbip2_ude.cat"),
];
fn unpack(name: &str, bytes: &[u8]) -> Result<Vec<u8>> {
    let mut buffer = Vec::new();
    GzDecoder::new(bytes)
        .take(256 * 1024)
        .read_to_end(&mut buffer)?;
    let checksum = format!("{:x}  {name}", Sha256::digest(&buffer));
    if !include_str!("../../../../assets/usbip/SHA256SUMS")
        .lines()
        .any(|line| line == checksum)
    {
        return Err("Повреждён пакет USB/IP".into());
    }
    Ok(buffer)
}

struct Stage(PathBuf);
impl Stage {
    fn new() -> Result<Self> {
        // A fresh directory under the protected Program Files root, never the
        // caller's cache or %TEMP%. No arbitrary source or destination arguments.
        let root = unsafe {
            let path = SHGetKnownFolderPath(&FOLDERID_ProgramFilesX64, KF_FLAG_DEFAULT_PATH, None)?;
            let root = path.to_string();
            CoTaskMemFree(Some(path.0.cast()));
            PathBuf::from(root?)
        };
        let mut random = [0u8; 16];
        getrandom::fill(&mut random).map_err(|e| e.to_string())?;
        let dir = root.join(format!("sTools-USB-{:032x}", u128::from_le_bytes(random)));
        fs::create_dir(&dir)?;
        let stage = Self(dir);
        for (name, bytes) in FILES {
            let raw = unpack(name, bytes)?;
            File::create_new(stage.0.join(name))?.write_all(&raw)?;
        }
        Ok(stage)
    }
}
impl Drop for Stage {
    fn drop(&mut self) {
        for (name, _) in FILES {
            let _ = fs::remove_file(self.0.join(name));
        }
        let _ = fs::remove_dir(&self.0);
    }
}
struct Devices(HDEVINFO);
impl Drop for Devices {
    fn drop(&mut self) {
        unsafe {
            let _ = SetupDiDestroyDeviceInfoList(self.0);
        }
    }
}
fn dev_data() -> SP_DEVINFO_DATA {
    SP_DEVINFO_DATA {
        cbSize: std::mem::size_of::<SP_DEVINFO_DATA>() as u32,
        ..Default::default()
    }
}
unsafe fn existing() -> Result<bool> {
    let set = Devices(SetupDiGetClassDevsW(
        None,
        w!("ROOT"),
        None,
        DIGCF_ALLCLASSES,
    )?);
    let mut data = dev_data();
    for index in 0.. {
        if let Err(e) = SetupDiEnumDeviceInfo(set.0, index, &mut data) {
            if e.code() == ERROR_NO_MORE_ITEMS.to_hresult() {
                break;
            }
            return Err(e.into());
        }
        let mut ids = [0u8; 8192];
        if SetupDiGetDeviceRegistryPropertyW(
            set.0,
            &data,
            SPDRP_HARDWAREID,
            None,
            Some(&mut ids),
            None,
        )
        .is_ok()
        {
            let units = ids
                .chunks_exact(2)
                .map(|p| u16::from_le_bytes([p[0], p[1]]))
                .take_while(|&ch| ch != 0)
                .collect::<Vec<_>>();
            if String::from_utf16_lossy(&units).eq_ignore_ascii_case(ID) {
                return Ok(true);
            }
        }
    }
    Ok(false)
}
unsafe fn install() -> Result<i32> {
    if host::controller()?.is_some() {
        return Ok(0);
    }
    // A prior device could be disabled or awaiting a Windows restart.
    // Avoid duplicate host controllers or downgrading an existing installation.
    if existing()? {
        return Ok(4);
    }
    let stage = Stage::new()?;
    let filter = HSTRING::from(stage.0.join("usbip2_filter.inf").as_os_str());
    let driver = HSTRING::from(stage.0.join("usbip2_ude.inf").as_os_str());
    // Stage the signed companion extension for the NEW root hub. Never force
    // an update of all existing USB hubs or request an automatic reboot.
    SetupCopyOEMInfW(
        &filter,
        PCWSTR::null(),
        SPOST_PATH,
        SP_COPY_STYLE(0),
        None,
        None,
        None,
    )?;
    let list = Devices(SetupDiCreateDeviceInfoList(Some(&USB), None)?);
    let mut dev = dev_data();
    SetupDiCreateDeviceInfoW(
        list.0,
        w!("USB"),
        &USB,
        PCWSTR::null(),
        None,
        DICD_GENERATE_ID,
        Some(&mut dev),
    )?;
    let id = ID
        .encode_utf16()
        .chain([0, 0])
        .flat_map(u16::to_le_bytes)
        .collect::<Vec<_>>();
    SetupDiSetDeviceRegistryPropertyW(list.0, &mut dev, SPDRP_HARDWAREID, Some(&id))?;
    SetupDiCallClassInstaller(DIF_REGISTERDEVICE, list.0, Some(&dev))?;
    let mut reboot = BOOL(0);
    let result = UpdateDriverForPlugAndPlayDevicesW(
        None,
        &HSTRING::from(ID),
        &driver,
        UPDATEDRIVERFORPLUGANDPLAYDEVICES_FLAGS(0),
        Some(&mut reboot),
    );
    if let Err(e) = result {
        // Roll back only our newly created device node.
        SetupDiCallClassInstaller(DIF_REMOVE, list.0, Some(&dev))?;
        return Err(e.into());
    }
    if reboot.as_bool() {
        return Ok(3010);
    }
    Ok(0)
}
pub fn main(setup: bool) -> i32 {
    if !setup {
        return match host::controller() {
            Ok(Some(_)) => 0,
            Ok(None) => 2,
            Err(_) => 3,
        };
    }
    match unsafe { install() } {
        Ok(code) => code,
        Err(e) => {
            eprintln!("{e}");
            e.downcast_ref::<windows::core::Error>()
                .map_or(5, |err| err.code().0)
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn only_embedded_originals() {
        for (name, b) in FILES {
            let decoded = unpack(name, b).unwrap();
            assert!(decoded.len() > 1000 && decoded.len() < 256 * 1024);
            assert!(unpack("other.inf", b).is_err());
            assert!(unpack(name, &b[..b.len() / 2]).is_err());
            if name.ends_with("ude.inf") {
                assert!(String::from_utf8_lossy(&decoded).contains(ID));
            }
        }
    }
}
