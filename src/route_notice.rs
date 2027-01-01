//! A short desktop banner for manual audio route changes.
use std::cell::{Cell, RefCell};
use windows::{
    core::{w, Error, Result},
    Win32::{
        Foundation::*,
        Graphics::{Dwm::*, Gdi::*},
        System::LibraryLoader::GetModuleHandleW,
        UI::{
            HiDpi::{GetDpiForMonitor, GetDpiForWindow, MDT_EFFECTIVE_DPI},
            WindowsAndMessaging::*,
        },
    },
};

struct Banner {
    hwnd: HWND,
    channel: String,
    device: String,
    dark: bool,
    mint: bool,
}

thread_local! {
    static REGISTERED: Cell<bool> = const { Cell::new(false) };
    static BANNER: RefCell<Option<Banner>> = const { RefCell::new(None) };
}

fn scale(value: i32, dpi: u32) -> i32 {
    (value * dpi.max(96) as i32 + 48) / 96
}

unsafe fn dismiss(hwnd: HWND) {
    let _ = KillTimer(Some(hwnd), 1);
    let _ = DestroyWindow(hwnd);
}

unsafe extern "system" fn event(hwnd: HWND, message: u32, wp: WPARAM, lp: LPARAM) -> LRESULT {
    match message {
        WM_MOUSEACTIVATE => return LRESULT(MA_NOACTIVATE as isize),
        WM_TIMER if wp.0 == 1 => dismiss(hwnd),
        WM_LBUTTONUP => {
            let mut size = RECT::default();
            let x = lp.0 as i16 as i32;
            let y = (lp.0 >> 16) as i16 as i32;
            let close = scale(35, GetDpiForWindow(hwnd));
            if GetClientRect(hwnd, &mut size).is_ok() && x >= size.right - close && y < close {
                dismiss(hwnd);
            }
        }
        WM_PAINT => paint(hwnd),
        WM_ERASEBKGND => return LRESULT(1),
        WM_NCDESTROY => {
            BANNER.with(|slot| {
                if slot.borrow().as_ref().is_some_and(|b| b.hwnd == hwnd) {
                    slot.borrow_mut().take();
                }
            });
            return DefWindowProcW(hwnd, message, wp, lp);
        }
        _ => return DefWindowProcW(hwnd, message, wp, lp),
    }
    LRESULT(0)
}

fn color(rgb: u32) -> COLORREF {
    COLORREF(((rgb & 255) << 16) | (rgb & 0xff00) | ((rgb >> 16) & 255))
}

unsafe fn paint(hwnd: HWND) {
    let mut ps = PAINTSTRUCT::default();
    let dc = BeginPaint(hwnd, &mut ps);
    BANNER.with(|slot| {
        let slot = slot.borrow();
        let Some(banner) = slot.as_ref().filter(|b| b.hwnd == hwnd) else {
            return;
        };
        let dpi = GetDpiForWindow(hwnd);
        let px = |value| scale(value, dpi);
        let mut area = RECT::default();
        if GetClientRect(hwnd, &mut area).is_err() {
            return;
        }
        let (paper, ink, secondary) = if banner.dark {
            (0x22252c, 0xf1f3f6, 0xbec5ce)
        } else {
            (0xf9fafc, 0x222630, 0x505664)
        };
        let accent = match (banner.mint, banner.dark) {
            (true, true) => 0x83dcca,
            (true, false) => 0x006b60,
            (false, true) => 0xff906b,
            (false, false) => 0xa92e10,
        };
        let background = CreateSolidBrush(color(paper));
        FillRect(dc, &area, background);
        let _ = DeleteObject(background.into());
        let dot = CreateSolidBrush(color(accent));
        let old_brush = SelectObject(dc, dot.into());
        let old_pen = SelectObject(dc, GetStockObject(NULL_PEN));
        let _ = Ellipse(dc, px(16), px(19), px(26), px(29));
        SelectObject(dc, old_brush);
        SelectObject(dc, old_pen);
        let _ = DeleteObject(dot.into());

        SetBkMode(dc, TRANSPARENT);
        let right = area.right - px(16);
        let text = |value: &str, x, y, end, size, weight, tint| {
            let font = CreateFontW(
                -px(size),
                0,
                0,
                0,
                weight,
                0,
                0,
                0,
                DEFAULT_CHARSET,
                OUT_DEFAULT_PRECIS,
                CLIP_DEFAULT_PRECIS,
                CLEARTYPE_QUALITY,
                0,
                w!("Segoe UI"),
            );
            let old = SelectObject(dc, font.into());
            SetTextColor(dc, color(tint));
            let mut rect = RECT {
                left: x,
                top: px(y),
                right: end,
                bottom: px(y + size + 8),
            };
            let mut utf16: Vec<_> = value.encode_utf16().collect();
            DrawTextW(
                dc,
                &mut utf16,
                &mut rect,
                DT_NOPREFIX | DT_SINGLELINE | DT_END_ELLIPSIS,
            );
            SelectObject(dc, old);
            let _ = DeleteObject(font.into());
        };
        text("Аудиохаб", px(37), 15, right - px(20), 14, 600, secondary);
        text(
            "×",
            (area.right - px(28)).max(0),
            10,
            area.right,
            20,
            400,
            secondary,
        );
        text(&banner.channel, px(37), 37, right, 14, 600, accent);
        text(&banner.device, px(37), 58, right, 16, 500, ink);
    });
    let _ = EndPaint(hwnd, &ps);
}

pub fn show(channel: &str, device: &str, dark: bool, mint: bool) -> Result<()> {
    unsafe {
        let instance = HINSTANCE(GetModuleHandleW(None)?.0);
        let class = w!("sTools_Route_Notice");
        REGISTERED.with(|registered| -> Result<()> {
            if registered.get() {
                return Ok(());
            }
            if RegisterClassW(&WNDCLASSW {
                lpfnWndProc: Some(event),
                lpszClassName: class,
                hInstance: instance,
                hCursor: LoadCursorW(None, IDC_ARROW)?,
                ..Default::default()
            }) == 0
            {
                return Err(Error::from_win32());
            }
            registered.set(true);
            Ok(())
        })?;
        let existing = BANNER.with(|slot| slot.borrow().as_ref().map(|b| b.hwnd));
        let hwnd = match existing {
            Some(hwnd) => hwnd,
            None => CreateWindowExW(
                WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST,
                class,
                w!("sTools · Аудиохаб"),
                WS_POPUP,
                0,
                0,
                0,
                0,
                None,
                None,
                Some(instance),
                None,
            )?,
        };
        let mut cursor = POINT::default();
        let _ = GetCursorPos(&mut cursor);
        let monitor = MonitorFromPoint(cursor, MONITOR_DEFAULTTONEAREST);
        let mut info = MONITORINFO {
            cbSize: std::mem::size_of::<MONITORINFO>() as u32,
            ..Default::default()
        };
        if !GetMonitorInfoW(monitor, &mut info).as_bool() {
            let error = Error::from_win32();
            dismiss(hwnd);
            return Err(error);
        }
        let (mut dpi, mut vertical) = (96, 96);
        let _ = GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, &mut dpi, &mut vertical);
        let width = scale(365, dpi).min(info.rcWork.right - info.rcWork.left);
        let height = scale(92, dpi);
        let margin = scale(17, dpi);
        BANNER.with(|slot| {
            *slot.borrow_mut() = Some(Banner {
                hwnd,
                channel: channel.to_owned(),
                device: device.to_owned(),
                dark,
                mint,
            });
        });
        let preference = DWMWCP_ROUND;
        if DwmSetWindowAttribute(
            hwnd,
            DWMWA_WINDOW_CORNER_PREFERENCE,
            std::ptr::addr_of!(preference).cast(),
            std::mem::size_of_val(&preference) as u32,
        ).is_err() {
            let radius = scale(25, dpi);
            let region = CreateRoundRectRgn(0, 0, width + 1, height + 1, radius, radius);
            if !region.is_invalid() && SetWindowRgn(hwnd, Some(region), true) == 0 {
                let _ = DeleteObject(region.into());
            }
        }
        if let Err(error) = SetWindowPos(
            hwnd,
            Some(HWND_TOPMOST),
            (info.rcWork.right - width - margin).max(info.rcWork.left),
            (info.rcWork.bottom - height - margin).max(info.rcWork.top),
            width,
            height,
            SWP_NOACTIVATE | SWP_SHOWWINDOW,
        ) {
            dismiss(hwnd);
            return Err(error);
        }
        if SetTimer(Some(hwnd), 1, 4200, None) == 0 {
            let error = Error::from_win32();
            dismiss(hwnd);
            return Err(error);
        }
        let _ = InvalidateRect(Some(hwnd), None, false);
        Ok(())
    }
}
