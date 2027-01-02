use slint::{Image, Rgba8Pixel, SharedPixelBuffer};
use std::{cell::RefCell, collections::HashMap, mem::size_of};
use windows::{
    core::{PCWSTR, PWSTR},
    Win32::{
        Foundation::CloseHandle,
        Graphics::Gdi::*,
        Storage::FileSystem::FILE_FLAGS_AND_ATTRIBUTES,
        System::Threading::*,
        UI::{Shell::*, WindowsAndMessaging::*},
    },
};

const SIZE: u32 = 20;
thread_local! {
    static ICONS: RefCell<HashMap<Vec<u16>, Option<Image>>> = RefCell::new(HashMap::new());
}

fn executable(pid: u32) -> Option<Vec<u16>> {
    unsafe {
        let handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid).ok()?;
        let mut path = vec![0_u16; 32768];
        let mut length = path.len() as u32;
        let result = QueryFullProcessImageNameW(handle, PROCESS_NAME_WIN32, PWSTR(path.as_mut_ptr()), &mut length);
        let _ = CloseHandle(handle);
        result.ok()?;
        path.truncate(length as usize);
        // Keep lookups local. A mapped or network executable should not block the mixer.
        let root = [*path.first()?, *path.get(1)?, *path.get(2)?, 0];
        if root[1] != u16::from(b':') || root[2] != u16::from(b'\\') ||
            windows::Win32::Storage::FileSystem::GetDriveTypeW(PCWSTR(root.as_ptr())) != 3 {
            return None;
        }
        path.push(0);
        Some(path)
    }
}

pub(crate) fn for_process(pid: u32) -> Option<Image> {
    let path = executable(pid)?;
    ICONS.with(|icons| {
        let mut cache = icons.borrow_mut();
        if let Some(icon) = cache.get(&path) {
            return icon.clone();
        }
        if cache.len() >= 192 {
            cache.clear();
        }
        let icon = unsafe { load(&path) };
        cache.insert(path, icon.clone());
        icon
    })
}

unsafe fn load(path: &[u16]) -> Option<Image> {
    let mut info = SHFILEINFOW::default();
    if SHGetFileInfoW(PCWSTR(path.as_ptr()), FILE_FLAGS_AND_ATTRIBUTES(0), Some(&mut info),
        size_of::<SHFILEINFOW>() as u32, SHGFI_ICON | SHGFI_SMALLICON) == 0 || info.hIcon.is_invalid() {
        return None;
    }
    let image = render(info.hIcon);
    let _ = DestroyIcon(info.hIcon);
    image
}

unsafe fn render(icon: HICON) -> Option<Image> {
    let dc = CreateCompatibleDC(None);
    if dc.is_invalid() {
        return None;
    }
    let mut info = BITMAPINFO::default();
    info.bmiHeader.biSize = size_of::<BITMAPINFOHEADER>() as u32;
    info.bmiHeader.biWidth = SIZE as i32;
    info.bmiHeader.biHeight = -(SIZE as i32);
    info.bmiHeader.biPlanes = 1;
    info.bmiHeader.biBitCount = 32;
    let mut raw = std::ptr::null_mut();
    let result = match CreateDIBSection(Some(dc), &info, DIB_RGB_COLORS, &mut raw, None, 0) {
        Ok(bitmap) => {
            let previous = SelectObject(dc, bitmap.into());
            let image = if previous.is_invalid() || raw.is_null() {
                None
            } else {
                let bytes = std::slice::from_raw_parts_mut(raw.cast::<u8>(), (SIZE * SIZE * 4) as usize);
                bytes.fill(0);
                let read = DrawIconEx(dc, 0, 0, icon, SIZE as i32, SIZE as i32, 0, None, DI_NORMAL);
                let result = read.ok().and_then(|_| {
                    let mut pixels = SharedPixelBuffer::<Rgba8Pixel>::new(SIZE, SIZE);
                    let modern = bytes.chunks_exact(4).any(|p| p[3] != 0);
                    for (dst, src) in pixels.make_mut_slice().iter_mut().zip(bytes.chunks_exact(4)) {
                        *dst = Rgba8Pixel { r: src[2], g: src[1], b: src[0], a: src[3] };
                    }
                    if !modern {
                        bytes.fill(0);
                        DrawIconEx(dc, 0, 0, icon, SIZE as i32, SIZE as i32, 0, None, DI_MASK).ok()?;
                        for (dst, mask) in pixels.make_mut_slice().iter_mut().zip(bytes.chunks_exact(4)) {
                            if mask[0] == 0 {
                                dst.a = 255;
                            } else {
                                *dst = Rgba8Pixel::default();
                            }
                        }
                    }
                    Some(Image::from_rgba8_premultiplied(pixels))
                });
                SelectObject(dc, previous);
                result
            };
            let _ = DeleteObject(bitmap.into());
            image
        }
        Err(_) => None,
    };
    let _ = DeleteDC(dc);
    result
}
