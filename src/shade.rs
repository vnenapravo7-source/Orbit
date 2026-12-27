//! Reversible, per-desktop software dimming. This is deliberately separate
//! from WMI/DDC: no gamma/LUT change, no global profile and no persisted shade.
use super::*;
use windows::{
    core::{w, BOOL},
    Win32::{Foundation::*, Graphics::Gdi::*, UI::WindowsAndMessaging::*},
};

#[derive(Default)]
pub struct Shades(HashMap<String, Shade>);
struct Shade {
    hwnd: HWND,
    percent: i32,
    area: RECT,
}
unsafe extern "system" fn shade_proc(h: HWND, msg: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    DefWindowProcW(h, msg, w, l)
}
impl Drop for Shade {
    fn drop(&mut self) {
        unsafe {
            if let Err(e) = DestroyWindow(self.hwnd) {
                eprintln!("Окно яркости: {e}");
            }
        }
    }
}

unsafe extern "system" fn collect(h: HMONITOR, _: HDC, _: *mut RECT, ctx: LPARAM) -> BOOL {
    let mut info = MONITORINFOEXW::default();
    info.monitorInfo.cbSize = std::mem::size_of::<MONITORINFOEXW>() as u32;
    if GetMonitorInfoW(h, std::ptr::addr_of_mut!(info).cast()).as_bool() {
        let source =
            String::from_utf16_lossy(info.szDevice.split(|c| *c == 0).next().unwrap_or_default());
        let list = &mut *(ctx.0 as *mut Vec<(String, RECT)>);
        list.push((source, info.monitorInfo.rcMonitor));
    }
    BOOL(1)
}
pub fn desktop() -> Vec<(String, RECT)> {
    let mut result = vec![];
    unsafe {
        if !EnumDisplayMonitors(
            None,
            None,
            Some(collect),
            LPARAM(std::ptr::addr_of_mut!(result) as isize),
        )
        .as_bool()
        {
            eprintln!("Не удалось обновить расположение экранов");
        }
    }
    result
}
fn source(key: &str) -> Option<&str> {
    key.strip_prefix("shade:")?
        .split_once('|')
        .map(|(name, _)| name)
        .filter(|s| !s.is_empty())
}
// A quick GDI result may acquire a real monitor identity after the slower
// probe. Keep the existing overlay only for that same desktop rectangle.
// A known target identity must never migrate to a different known display.
fn same_screen(before: &str, after: &str, same_area: bool) -> bool {
    let Some((old_source, old_id)) = before
        .strip_prefix("shade:")
        .and_then(|v| v.split_once('|'))
    else {
        return false;
    };
    let Some((new_source, new_id)) = after.strip_prefix("shade:").and_then(|v| v.split_once('|'))
    else {
        return false;
    };
    let same_output = old_source.eq_ignore_ascii_case(new_source);
    if old_source.is_empty() || new_source.is_empty() || old_id.is_empty() || new_id.is_empty() {
        return false;
    }
    if old_id == "gdi" || new_id == "gdi" {
        return same_output && same_area;
    }
    old_id == new_id
        && (same_output || old_id.starts_with("ddc:") && !old_id.starts_with(r"ddc:\\.\DISPLAY"))
}
impl Shade {
    fn move_to(&mut self, area: RECT) -> Status {
        if self.area == area {
            return Ok(());
        }
        let (width, height) = (area.right - area.left, area.bottom - area.top);
        if width <= 0 || height <= 0 {
            return Err("Пустая область монитора".into());
        }
        unsafe {
            SetWindowPos(
                self.hwnd,
                Some(HWND_TOPMOST),
                area.left,
                area.top,
                width,
                height,
                SWP_NOACTIVATE | SWP_SHOWWINDOW,
            )
            .map_err(err)?;
        }
        self.area = area;
        Ok(())
    }
}
fn opacity(percent: i32) -> u8 {
    // Leave enough light to find the control even at the bottom of the slider.
    ((100 - percent.clamp(0, 100)) * 230 / 100) as u8
}
impl Shades {
    pub fn clear(&mut self) {
        self.0.clear();
    }
    pub fn reconcile(&mut self, rows: &mut [Item]) {
        let mut previous = std::mem::take(&mut self.0);
        let screens = if previous.is_empty() {
            vec![]
        } else {
            desktop()
        };
        for row in rows {
            let Some(name) = source(&row.0) else {
                continue;
            };
            row.2 = 100;
            let Some((_, area)) = screens.iter().find(|(s, _)| s.eq_ignore_ascii_case(name)) else {
                continue;
            };
            let mut candidates = previous
                .iter()
                .filter(|(id, shade)| same_screen(id, &row.0, shade.area == *area));
            let Some((id, _)) = candidates.next() else {
                continue;
            };
            if candidates.next().is_some() {
                continue;
            }
            let id = id.clone();
            let Some(mut shade) = previous.remove(&id) else {
                continue;
            };
            if let Err(message) = shade.move_to(*area) {
                eprintln!("Перемещение затемнения: {message}");
                continue;
            }
            if row.0.ends_with("|gdi") {
                row.0 = id;
            }
            row.2 = shade.percent;
            self.0.insert(row.0.clone(), shade);
        }
    }
    pub fn change(&mut self, key: &str, v: i32) -> Status {
        let name = source(key).ok_or("Не определён экран")?;
        let value = v.clamp(0, 100);
        if value == 100 {
            self.0.remove(key);
            return Ok(());
        }
        let area = desktop()
            .into_iter()
            .find(|(s, _)| s == name)
            .map(|p| p.1)
            .ok_or("Экран отключён")?;
        let (w, h) = (area.right - area.left, area.bottom - area.top);
        if w < 1 || h < 1 {
            return Err("Изменилось разрешение экрана".into());
        }
        unsafe {
            if let Some(shade) = self.0.get_mut(key) {
                shade.move_to(area)?;
                SetLayeredWindowAttributes(shade.hwnd, COLORREF(0), opacity(value), LWA_ALPHA)
                    .map_err(err)?;
                shade.percent = value;
                return Ok(());
            }
            // SS_BLACKRECT uses COLOR_WINDOWFRAME, which can be gray or
            // bright in a custom theme. This brush must always be pure black.
            let instance =
                windows::Win32::System::LibraryLoader::GetModuleHandleW(None).map_err(err)?;
            let class = WNDCLASSW {
                lpfnWndProc: Some(shade_proc),
                hInstance: instance.into(),
                hbrBackground: HBRUSH(GetStockObject(BLACK_BRUSH).0),
                lpszClassName: w!("sTools.Shade"),
                ..Default::default()
            };
            if RegisterClassW(&class) == 0 && GetLastError() != ERROR_CLASS_ALREADY_EXISTS {
                return Err("Не удалось создать окно затемнения".into());
            }
            let hwnd = CreateWindowExW(
                WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
                class.lpszClassName,
                w!("sTools · Программное затемнение"),
                WS_POPUP,
                area.left,
                area.top,
                w,
                h,
                None,
                None,
                Some(class.hInstance),
                None,
            )
            .map_err(err)?;
            let shade = Shade {
                hwnd,
                area,
                percent: value,
            };
            SetLayeredWindowAttributes(hwnd, COLORREF(0), opacity(value), LWA_ALPHA)
                .map_err(err)?;
            SetWindowPos(
                hwnd,
                Some(HWND_TOPMOST),
                area.left,
                area.top,
                w,
                h,
                SWP_SHOWWINDOW | SWP_NOACTIVATE,
            )
            .map_err(err)?;
            self.0.insert(key.to_owned(), shade);
        }
        Ok(())
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn no_blackout_or_wrong_target() {
        assert_eq!(opacity(100), 0);
        assert!(opacity(0) < 255);
        assert_eq!(opacity(-10), opacity(0));
        assert_eq!(source("ddc:DEL1234"), None);
        assert_eq!(
            source(r"shade:\\.\DISPLAY2|ddc:DELL1234"),
            Some(r"\\.\DISPLAY2")
        );
        assert_eq!(source("shade:|"), None);
    }
    #[test]
    fn software_dimming_is_bound_to_the_actual_monitor() {
        let quick = r"shade:\\.\DISPLAY1|gdi";
        let known = r"shade:\\.\DISPLAY1|ddc:ABC:123";
        let replacement = r"shade:\\.\DISPLAY1|ddc:ABC:321";
        let moved = r"shade:\\.\DISPLAY3|ddc:ABC:123";
        assert!(same_screen(quick, known, true));
        assert!(same_screen(known, quick, true));
        assert!(!same_screen(quick, known, false));
        assert!(!same_screen(known, replacement, true));
        assert!(same_screen(known, moved, false));
        assert!(!same_screen(moved, quick, true));
        assert!(!same_screen(known, "ddc:ABC:123", true));
    }
    #[test]
    fn can_dark_and_restore_on_desktop() {
        let Some((name, _)) = desktop().into_iter().next() else {
            return;
        };
        let mut group = Shades::default();
        let key = format!("shade:{name}|gdi");
        group.change(&key, 99).unwrap();
        let handle = group.0[&key].hwnd;
        assert!(unsafe { IsWindow(Some(handle)).as_bool() });
        let canonical = format!("shade:{name}|ddc:ABC:123");
        let mut rows = [Item(canonical.clone(), String::new(), -1, false)];
        group.reconcile(&mut rows);
        assert_eq!(rows[0].2, 99);
        assert_eq!(group.0[&canonical].hwnd, handle);
        rows[0].0 = key;
        group.reconcile(&mut rows);
        assert_eq!(rows[0].0, canonical);
        assert_eq!(rows[0].2, 99);
        group.change(&canonical, 100).unwrap();
        assert!(!unsafe { IsWindow(Some(handle)).as_bool() });
        group.change(&canonical, 99).unwrap();
        let handle = group.0[&canonical].hwnd;
        rows[0].0 = format!("shade:{name}|ddc:ABC:321");
        group.reconcile(&mut rows);
        assert_eq!(rows[0].2, 100);
        assert!(group.0.is_empty());
        assert!(!unsafe { IsWindow(Some(handle)).as_bool() });
    }
}
