use std::{ffi::CString, mem::size_of, os::raw::c_char};
use windows::{
    core::{s, w},
    Win32::{
        Foundation::{FreeLibrary, HMODULE},
        System::LibraryLoader::{GetProcAddress, LoadLibraryExW, LOAD_LIBRARY_SEARCH_SYSTEM32},
    },
};

use super::Status;

// NV_COLOR_DATA version 5 from NVIDIA's public NVAPI SDK. The nested
// record is aligned to four bytes, even though its first fields are bytes.
#[repr(C)]
#[derive(Clone, Copy, Default)]
struct ColorData {
    version: u32,
    size: u16,
    command: u8,
    _pad: u8,
    format: u8,
    colorimetry: u8,
    range: u8,
    _data_pad: u8,
    bpc: u32,
    policy: u32,
    desktop_depth: u32,
}
const _: [(); 24] = [(); size_of::<ColorData>()];
const GET: u8 = 1;
const SET: u8 = 2;
const IS_SUPPORTED: u8 = 3;

const DEPTHS: [(u32, u32); 5] = [(6, 1), (8, 2), (10, 3), (12, 4), (16, 5)];

type Query = unsafe extern "C" fn(u32) -> *const core::ffi::c_void;
type Initialize = unsafe extern "C" fn() -> i32;
type DisplayByName = unsafe extern "C" fn(*const c_char, *mut u32) -> i32;
type ColorControl = unsafe extern "C" fn(u32, *mut ColorData) -> i32;

struct Library(HMODULE);
impl Drop for Library {
    fn drop(&mut self) {
        unsafe {
            let _ = FreeLibrary(self.0);
        }
    }
}

struct Device {
    _library: Library,
    unload: Initialize,
    by_name: DisplayByName,
    color: ColorControl,
    source: CString,
    id: u32,
}
impl Drop for Device {
    fn drop(&mut self) {
        unsafe {
            (self.unload)();
        }
    }
}
impl Device {
    fn open(source: &str) -> Option<Self> {
        let source = CString::new(source).ok()?;
        let library = Library(unsafe {
            LoadLibraryExW(w!("nvapi64.dll"), None, LOAD_LIBRARY_SEARCH_SYSTEM32).ok()?
        });
        let query = unsafe {
            std::mem::transmute::<unsafe extern "system" fn() -> isize, Query>(GetProcAddress(
                library.0,
                s!("nvapi_QueryInterface"),
            )?)
        };
        // QueryInterface IDs are published in nvapi_interface.h.
        unsafe {
            let init = query(0x0150_e828);
            let unload = query(0xd22b_dd7e);
            let by_name = query(0xae45_7190);
            let color = query(0x92f9_d80d);
            if [init, unload, by_name, color]
                .iter()
                .any(|entry| entry.is_null())
                || std::mem::transmute::<_, Initialize>(init)() != 0
            {
                return None;
            }
            let mut device = Self {
                _library: library,
                unload: std::mem::transmute::<_, Initialize>(unload),
                by_name: std::mem::transmute::<_, DisplayByName>(by_name),
                color: std::mem::transmute::<_, ColorControl>(color),
                source,
                id: 0,
            };
            device.id = device.display()?;
            Some(device)
        }
    }

    fn display(&self) -> Option<u32> {
        let mut id = 0;
        (unsafe { (self.by_name)(self.source.as_ptr(), &mut id) } == 0 && id != 0).then_some(id)
    }

    fn invoke(&self, command: u8, mut value: ColorData) -> Result<ColorData, String> {
        if self.display() != Some(self.id) {
            return Err("Подключение монитора изменилось".into());
        }
        value.version = (5 << 16) | size_of::<ColorData>() as u32;
        value.size = size_of::<ColorData>() as u16;
        value.command = command;
        let result = unsafe { (self.color)(self.id, &mut value) };
        if result == 0 {
            Ok(value)
        } else {
            Err(format!("Драйвер NVIDIA отклонил глубину цвета ({result})"))
        }
    }

    fn read(&self) -> Result<ColorData, String> {
        self.invoke(GET, ColorData::default())
    }
}

fn selected_depth(mut original: ColorData, bpc: u32) -> ColorData {
    original.bpc = bpc;
    original.policy = 0; // NV_COLOR_SELECTION_POLICY_USER
    original
}

pub(super) fn choices(source: &str) -> Vec<u32> {
    let Some(device) = Device::open(source) else {
        return Vec::new();
    };
    let Ok(original) = device.read() else {
        return Vec::new();
    };
    DEPTHS
        .iter()
        .filter_map(|&(displayed, code)| {
            (code != original.bpc
                && device
                    .invoke(IS_SUPPORTED, selected_depth(original, code))
                    .is_ok())
            .then_some(displayed)
        })
        .collect()
}

pub(super) struct ColorChange {
    device: Device,
    original: ColorData,
    chosen: u32,
    committed: bool,
}
impl ColorChange {
    pub fn start(source: &str, depth: u32) -> Result<Self, String> {
        let code = DEPTHS
            .iter()
            .find(|&(bits, _)| *bits == depth)
            .map(|p| p.1)
            .ok_or("Недоступная глубина цвета")?;
        let device = Device::open(source).ok_or("Выход NVIDIA недоступен")?;
        let original = device.read()?;
        let proposed = selected_depth(original, code);
        device.invoke(IS_SUPPORTED, proposed)?;
        let change = Self {
            device,
            original,
            chosen: code,
            committed: false,
        };
        change.device.invoke(SET, proposed)?;
        if change.device.read()?.bpc != code {
            return Err("Драйвер не переключил глубину выходного сигнала".into());
        }
        Ok(change)
    }

    pub fn finish(mut self, keep: bool) -> Status {
        if !keep {
            self.device.invoke(SET, self.original)?;
        } else if self.device.read()?.bpc != self.chosen {
            return Err("Глубина выходного сигнала изменилась во время проверки".into());
        }
        self.committed = true;
        Ok(())
    }
}
impl Drop for ColorChange {
    fn drop(&mut self) {
        if !self.committed {
            if let Err(e) = self.device.invoke(SET, self.original) {
                eprintln!("Не удалось вернуть глубину цвета: {e}");
            }
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn nvapi_color_data_offsets_and_fields() {
        assert_eq!(std::mem::offset_of!(ColorData, format), 8);
        assert_eq!(std::mem::offset_of!(ColorData, bpc), 12);
        assert_eq!(std::mem::offset_of!(ColorData, desktop_depth), 20);
        let source = ColorData {
            format: 1,
            colorimetry: 8,
            range: 1,
            bpc: 2,
            policy: 1,
            desktop_depth: 4,
            ..Default::default()
        };
        let result = selected_depth(source, 3);
        assert_eq!(
            (
                result.format,
                result.colorimetry,
                result.range,
                result.desktop_depth
            ),
            (1, 8, 1, 4)
        );
        assert_eq!((result.bpc, result.policy), (3, 0));
    }
}
