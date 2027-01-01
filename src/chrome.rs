//! Winit normally retains WS_CAPTION even in borderless mode, to support snap.
//! Suppress native captions before painting and on every style change. Keep
//! the hub's resize border, min/max commands and taskbar identity, while tray
//! popups must have no frame or taskbar button even when they lose focus.
use slint::winit_030::{
    winit::raw_window_handle::{HasWindowHandle, RawWindowHandle},
    WinitWindowAccessor,
};
use slint::ComponentHandle;
use windows::Win32::{
    Foundation::*,
    Graphics::{Dwm::*, Gdi::*},
    UI::{HiDpi::GetDpiForWindow, Shell::*, WindowsAndMessaging::*},
};
const SUBCLASS: usize = 0x5354;
const POPUP: usize = 1 << 12;
const FLAT: u32 =
    WS_CAPTION.0 | WS_THICKFRAME.0 | WS_SYSMENU.0 | WS_MINIMIZEBOX.0 | WS_MAXIMIZEBOX.0;
fn style_bits(old: u32, index: i32, popup: bool) -> u32 {
    if !popup {
        return if index == GWL_STYLE.0 {
            old & !WS_CAPTION.0
        } else if index == GWL_EXSTYLE.0 {
            old & !(WS_EX_WINDOWEDGE.0
                | WS_EX_CLIENTEDGE.0
                | WS_EX_DLGMODALFRAME.0
                | WS_EX_STATICEDGE.0)
        } else {
            old
        };
    }
    if index == GWL_STYLE.0 {
        (old & !FLAT) | WS_POPUP.0
    } else if index == GWL_EXSTYLE.0 {
        (old & !(WS_EX_APPWINDOW.0
            | WS_EX_WINDOWEDGE.0
            | WS_EX_CLIENTEDGE.0
            | WS_EX_DLGMODALFRAME.0
            | WS_EX_STATICEDGE.0))
            | WS_EX_TOOLWINDOW.0
    } else {
        old
    }
}
unsafe fn outline(h: HWND, options: usize) {
    if IsIconic(h).as_bool() {
        return;
    }
    if IsZoomed(h).as_bool() {
        SetWindowRgn(h, None, true);
        return;
    }
    // A custom region overrides the compositor and exposes hard pixel edges.
    let preference = DWMWCP_ROUND;
    if DwmSetWindowAttribute(
        h,
        DWMWA_WINDOW_CORNER_PREFERENCE,
        std::ptr::addr_of!(preference).cast(),
        std::mem::size_of_val(&preference) as u32,
    ).is_ok() {
        SetWindowRgn(h, None, true);
        return;
    }
    let mut bounds = RECT::default();
    if GetWindowRect(h, &mut bounds).is_err() {
        return;
    }
    let (width, height) = (bounds.right - bounds.left, bounds.bottom - bounds.top);
    if width <= 0 || height <= 0 {
        return;
    }
    let diameter = (((options & !POPUP) as i32 * 2 * GetDpiForWindow(h) as i32 + 48) / 96)
        .clamp(1, height.min(width));
    let region = CreateRoundRectRgn(0, 0, width + 1, height + 1, diameter, diameter);
    // SetWindowRgn takes ownership on success.
    if !region.is_invalid() && SetWindowRgn(h, Some(region), true) == 0 {
        let _ = DeleteObject(region.into());
    }
}
unsafe extern "system" fn frame(
    h: HWND,
    msg: u32,
    wp: WPARAM,
    lp: LPARAM,
    id: usize,
    options: usize,
) -> LRESULT {
    let popup = options & POPUP != 0;
    match msg {
        WM_STYLECHANGING if lp.0 != 0 => {
            let styles = &mut *(lp.0 as *mut STYLESTRUCT);
            styles.styleNew = style_bits(styles.styleNew, wp.0 as i32, popup);
        }
        // Winit constrains a maximized hub to rcWork in the extended
        // WM_NCCALCSIZE case. Do not bypass that or its focus tracking.
        WM_NCCALCSIZE if popup || wp.0 == 0 => return LRESULT(0),
        WM_NCPAINT => return LRESULT(0),
        WM_NCACTIVATE => return DefSubclassProc(h, msg, wp, LPARAM(-1)),
        WM_SIZE | WM_DPICHANGED => {
            let result = DefSubclassProc(h, msg, wp, lp);
            if IsWindow(Some(h)).as_bool() {
                outline(h, options);
            }
            return result;
        }
        WM_NCDESTROY => {
            let _ = RemoveWindowSubclass(h, Some(frame), id);
        }
        _ => (),
    }
    DefSubclassProc(h, msg, wp, lp)
}
/// A window shown during application startup may have no HWND until winit
/// resumes. Apply the non-client policy after that point as well.
pub fn popup<T: slint::ComponentHandle + 'static>(component: &T, radius: usize) {
    attach(component, true, radius);
}

pub fn show<T: ComponentHandle + 'static>(ui: &T) -> Result<(), slint::PlatformError> {
    ui.show()?;
    attach(ui, false, 17);
    Ok(())
}

fn attach<T: slint::ComponentHandle + 'static>(component: &T, popup: bool, radius: usize) {
    let window = component.window();
    if window.has_winit_window() {
        apply(window, popup, radius);
        return;
    }
    let weak = component.as_weak();
    if let Err(e) = slint::spawn_local(async move {
        let Some(ui) = weak.upgrade() else { return };
        if ui.window().winit_window().await.is_ok() && ui.window().is_visible() {
            apply(ui.window(), popup, radius);
        }
    }) {
        eprintln!("Оформление окна · {e}");
    }
}
fn apply(window: &slint::Window, popup: bool, radius: usize) {
    window.with_winit_window(|w| {
        let Ok(hwnd) = w.window_handle() else { return };
        let RawWindowHandle::Win32(raw) = hwnd.as_raw() else {
            return;
        };
        let h = HWND(raw.hwnd.get() as _);
        let options = radius | if popup { POPUP } else { 0 };
        unsafe {
            if !SetWindowSubclass(h, Some(frame), SUBCLASS, options).as_bool() {
                eprintln!(
                    "Не удалось настроить рамку окна: {}",
                    windows::core::Error::from_win32()
                );
                return;
            }
            let mut changed = false;
            for idx in [GWL_STYLE, GWL_EXSTYLE] {
                let old = GetWindowLongW(h, idx) as u32;
                let new = style_bits(old, idx.0, popup);
                if old != new {
                    SetWindowLongW(h, idx, new as i32);
                    changed = true;
                }
            }
            if changed {
                let _ = SetWindowPos(
                    h,
                    None,
                    0,
                    0,
                    0,
                    0,
                    SWP_FRAMECHANGED | SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER,
                );
            }
            outline(h, options);
        }
    });
}
#[test]
fn keep_popup_chromeless_across_focus_changes() {
    let initial = WS_CAPTION.0 | WS_THICKFRAME.0 | WS_VISIBLE.0 | WS_SYSMENU.0;
    let style = style_bits(initial, GWL_STYLE.0, true);
    assert_eq!(style & FLAT, 0);
    assert_eq!(style, WS_VISIBLE.0 | WS_POPUP.0);
    let ext = style_bits(
        WS_EX_APPWINDOW.0 | WS_EX_TOPMOST.0 | WS_EX_WINDOWEDGE.0,
        GWL_EXSTYLE.0,
        true,
    );
    assert_eq!(ext, WS_EX_TOPMOST.0 | WS_EX_TOOLWINDOW.0);
}

#[test]
fn keep_hub_resizable_and_on_taskbar_after_windows_restores_its_styles() {
    let keep = WS_THICKFRAME.0 | WS_VISIBLE.0 | WS_SYSMENU.0 | WS_MAXIMIZEBOX.0 | WS_MINIMIZEBOX.0;
    let ext = WS_EX_APPWINDOW.0 | WS_EX_ACCEPTFILES.0;
    for transition in [0, WS_MINIMIZE.0, WS_MAXIMIZE.0] {
        assert_eq!(
            style_bits(keep | transition | WS_CAPTION.0, GWL_STYLE.0, false),
            keep | transition
        );
    }
    assert_eq!(
        style_bits(ext | WS_EX_WINDOWEDGE.0, GWL_EXSTYLE.0, false),
        ext
    );
    assert_eq!(style_bits(keep, GWL_STYLE.0, false), keep);
}
