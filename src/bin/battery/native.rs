// Windows can return the HID parser's preprocessed data from a metadata-only
// handle. Do that in a per-receiver worker. In particular there is no initial
// HidApi::new() that must synchronously open every HID on the machine.
use super::{paths, Model};
use std::fs::{File, OpenOptions};
use std::mem::{size_of, size_of_val};
use std::os::windows::{fs::OpenOptionsExt, io::AsRawHandle};
use windows::Win32::{
    Devices::HumanInterfaceDevice::*,
    Foundation::{ERROR_IO_PENDING, HANDLE, WAIT_TIMEOUT},
    Storage::FileSystem::{ReadFile, WriteFile, FILE_FLAG_OVERLAPPED},
    System::IO::{CancelIoEx, GetOverlappedResult, GetOverlappedResultEx, OVERLAPPED},
};

struct Parsed(PHIDP_PREPARSED_DATA);
impl Drop for Parsed {
    fn drop(&mut self) {
        // SAFETY: exactly one matching call for each successful GetPreparsedData.
        if !unsafe { HidD_FreePreparsedData(self.0) } {
            eprintln!("Не удалось закрыть описание HID.");
        }
    }
}
#[derive(Clone, Copy, PartialEq, Eq)]
enum Access {
    Metadata,
    Read,
    Query,
}

pub(super) struct HidDevice {
    pub path: String,
    pub vid: u16,
    pub pid: u16,
    pub interface: i32,
    pub caps: HIDP_CAPS,
    parsed: Parsed,
    file: File,
    access: Access,
}

impl Access {
    fn open(self, path: &str) -> std::io::Result<File> {
        let mut options = OpenOptions::new();
        options.share_mode(3).custom_flags(FILE_FLAG_OVERLAPPED.0);
        match self {
            Self::Metadata => options.access_mode(0),
            Self::Read => options.read(true),
            Self::Query => options.read(true).write(true),
        }
        .open(path)
    }
}
impl HidDevice {
    pub(super) fn inspect(path: &str) -> Option<Self> {
        if paths::vendor_pair(path) == Some((0x10d6, 0x4801)) {
            return None;
        }
        Self::open(path, Access::Metadata)
    }
    fn open(path: &str, access: Access) -> Option<Self> {
        let file = access.open(path).ok()?;
        let handle = HANDLE(file.as_raw_handle());
        let mut attrs = HIDD_ATTRIBUTES {
            Size: size_of::<HIDD_ATTRIBUTES>() as u32,
            ..Default::default()
        };
        let mut data = PHIDP_PREPARSED_DATA::default();
        // SAFETY: handle stays open throughout these calls. HID owns the
        // preparsed allocation until Parsed::drop, before file is destroyed.
        if !unsafe { HidD_GetAttributes(handle, &mut attrs) }
            || !unsafe { HidD_GetPreparsedData(handle, &mut data) }
        {
            return None;
        }
        let parsed = Parsed(data);
        let mut caps = HIDP_CAPS::default();
        if unsafe { HidP_GetCaps(parsed.0, &mut caps) } != HIDP_STATUS_SUCCESS {
            return None;
        }
        Some(Self {
            path: path.into(),
            vid: attrs.VendorID,
            pid: attrs.ProductID,
            interface: paths::interface(path),
            caps,
            parsed,
            file,
            access,
        })
    }
    fn handle(&self) -> HANDLE {
        HANDLE(self.file.as_raw_handle())
    }
    pub(super) fn vendor_path(&self) -> bool {
        paths::vendor_pair(&self.path) == Some((self.vid, self.pid)) && paths::known(&self.path)
    }
    pub(super) fn name(&self) -> Option<String> {
        let mut text = [0u16; 126];
        if !unsafe {
            HidD_GetProductString(
                self.handle(),
                text.as_mut_ptr().cast(),
                size_of_val(&text) as u32,
            )
        } {
            return None;
        }
        let n = text.iter().position(|v| *v == 0)?;
        let name = String::from_utf16_lossy(&text[..n]);
        (!name.trim().is_empty()).then_some(name)
    }
    pub(super) fn for_reading(&self, model: Model) -> Option<Self> {
        let access = match model {
            Model::Kick | Model::Standard | Model::Compx => Access::Read,
            Model::Headset(h) if h.passive() => Access::Read,
            _ if self.vendor_path() => Access::Query,
            _ => return None,
        };
        let open = self.reopen(access)?;
        // A hot swap at the same USB port must not reuse stale assumptions.
        if super::model(&open) != Some(model) {
            return None;
        }
        Some(open)
    }
    pub(super) fn compx_request(&self) -> Option<Self> {
        if !self.is_compx_sender() {
            return None;
        }
        self.reopen(Access::Query).filter(Self::is_compx_sender)
    }
    pub(super) fn is_compx_sender(&self) -> bool {
        self.vendor_path()
            && (self.vid, self.pid, self.caps.UsagePage, self.interface)
                == (0x25a7, 0xfa7c, 0xff02, 1)
    }
    fn reopen(&self, access: Access) -> Option<Self> {
        let open = Self::open(&self.path, access)?;
        (self.vid == open.vid
            && self.pid == open.pid
            && self.caps.UsagePage == open.caps.UsagePage
            && self.caps.Usage == open.caps.Usage)
            .then_some(open)
    }
    pub(super) fn caps(
        &self,
        kind: HIDP_REPORT_TYPE,
    ) -> Option<(Vec<HIDP_VALUE_CAPS>, Vec<HIDP_BUTTON_CAPS>)> {
        let (mut n, mut b) = if kind == HidP_Input {
            (
                self.caps.NumberInputValueCaps,
                self.caps.NumberInputButtonCaps,
            )
        } else if kind == HidP_Feature {
            (
                self.caps.NumberFeatureValueCaps,
                self.caps.NumberFeatureButtonCaps,
            )
        } else {
            (
                self.caps.NumberOutputValueCaps,
                self.caps.NumberOutputButtonCaps,
            )
        };
        if n > 512 || b > 512 {
            return None;
        }
        let mut values = vec![HIDP_VALUE_CAPS::default(); n as usize];
        let mut buttons = vec![HIDP_BUTTON_CAPS::default(); b as usize];
        // SAFETY: number of writable elements is the exact size allocated.
        if n != 0
            && unsafe { HidP_GetValueCaps(kind, values.as_mut_ptr(), &mut n, self.parsed.0) }
                != HIDP_STATUS_SUCCESS
        {
            return None;
        }
        if b != 0
            && unsafe { HidP_GetButtonCaps(kind, buttons.as_mut_ptr(), &mut b, self.parsed.0) }
                != HIDP_STATUS_SUCCESS
        {
            return None;
        }
        values.truncate(n as usize);
        buttons.truncate(b as usize);
        Some((values, buttons))
    }
    pub(super) fn has(&self, kind: HIDP_REPORT_TYPE, id: u8) -> bool {
        self.caps(kind).is_some_and(|(values, buttons)| {
            values.iter().any(|v| v.ReportID == id) || buttons.iter().any(|v| v.ReportID == id)
        })
    }
    pub(super) fn usage(
        &self,
        kind: HIDP_REPORT_TYPE,
        field: &HIDP_VALUE_CAPS,
        usage: u16,
        report: &[u8],
    ) -> Option<u32> {
        let mut value = 0;
        let status = unsafe {
            HidP_GetUsageValue(
                kind,
                field.UsagePage,
                Some(field.LinkCollection),
                usage,
                &mut value,
                self.parsed.0,
                report,
            )
        };
        (status == HIDP_STATUS_SUCCESS).then_some(value)
    }
    pub(super) fn get_report(&self, feature: bool, id: u8) -> Option<Vec<u8>> {
        let size = if feature {
            self.caps.FeatureReportByteLength
        } else {
            self.caps.InputReportByteLength
        };
        if self.access == Access::Metadata || !(2..=1025).contains(&size) {
            return None;
        }
        let mut report = vec![0u8; size as usize];
        report[0] = id;
        // SAFETY: the OS is given a full buffer of the size declared by the
        // corresponding descriptor. Neither function writes to the device.
        let result = unsafe {
            if feature {
                HidD_GetFeature(self.handle(), report.as_mut_ptr().cast(), size.into())
            } else {
                HidD_GetInputReport(self.handle(), report.as_mut_ptr().cast(), size.into())
            }
        };
        (result && report[0] == id).then_some(report)
    }
    pub(super) fn send_feature_report(&self, query: &[u8]) -> Option<()> {
        if self.access != Access::Query || query.len() != self.caps.FeatureReportByteLength as usize
        {
            return None;
        }
        unsafe { HidD_SetFeature(self.handle(), query.as_ptr().cast(), query.len() as u32) }
            .then_some(())
    }
    pub(super) fn write(&self, data: &[u8]) -> Option<usize> {
        if self.access != Access::Query {
            return None;
        }
        let expected = usize::from(self.caps.OutputReportByteLength);
        if expected < data.len() || expected > 1025 || data.is_empty() {
            return None;
        }
        let mut packet = vec![0; expected];
        packet[..data.len()].copy_from_slice(data);
        let mut op = OVERLAPPED::default();
        // SAFETY: each file has only one active operation. finish() drains
        // a pending request, including after cancellation, before buffers drop.
        let result = unsafe { WriteFile(self.handle(), Some(&packet), None, Some(&mut op)) };
        (self.finish(result, &op, 400)? == expected).then_some(data.len())
    }
    pub(super) fn read_timeout(&self, buffer: &mut [u8], ms: u32) -> Option<usize> {
        let n = usize::from(self.caps.InputReportByteLength);
        if self.access == Access::Metadata || n < 2 || n > buffer.len() {
            return None;
        }
        let mut op = OVERLAPPED::default();
        let result =
            unsafe { ReadFile(self.handle(), Some(&mut buffer[..n]), None, Some(&mut op)) };
        self.finish(result, &op, ms)
    }
    fn finish(
        &self,
        result: windows::core::Result<()>,
        op: &OVERLAPPED,
        timeout: u32,
    ) -> Option<usize> {
        if result.is_err_and(|e| e.code() != ERROR_IO_PENDING.to_hresult()) {
            return None;
        }
        let mut transferred = 0;
        match unsafe { GetOverlappedResultEx(self.handle(), op, &mut transferred, timeout, false) }
        {
            Ok(()) => Some(transferred as usize),
            Err(error) => {
                // Cancellation is asynchronous and can race successful input.
                // Keep both the OVERLAPPED and data buffers alive until final
                // completion. A broken driver is bounded by the outer worker.
                let _ = unsafe { CancelIoEx(self.handle(), Some(op)) };
                let complete =
                    unsafe { GetOverlappedResult(self.handle(), op, &mut transferred, true) };
                if complete.is_ok() {
                    return Some(transferred as usize);
                }
                (error.code()
                    == windows::Win32::Foundation::WIN32_ERROR(WAIT_TIMEOUT.0).to_hresult())
                .then_some(0)
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn metadata_open_works_without_read_or_write_permissions() {
        // A regular file exercises std's Windows OpenOptions without HID I/O.
        let path = std::env::current_exe().unwrap();
        let handle = Access::Metadata.open(path.to_str().unwrap()).unwrap();
        assert!(handle.metadata().unwrap().len() > 0);
    }
}
