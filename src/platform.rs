use slint::ComponentHandle;
use windows::Win32::Foundation::*;
use windows::{
    core::w,
    Win32::{
        System::LibraryLoader::GetModuleHandleW,
        UI::{Shell::*, WindowsAndMessaging::*},
    },
};
thread_local! {static ROOT:std::cell::RefCell<Option<slint::Weak<crate::Hub>>>=const{std::cell::RefCell::new(None)};}
pub(crate) fn client_animations() -> bool {
    let mut enabled = windows::core::BOOL(0);
    unsafe {
        SystemParametersInfoW(
            SPI_GETCLIENTAREAANIMATION,
            0,
            Some((&mut enabled as *mut windows::core::BOOL).cast()),
            SYSTEM_PARAMETERS_INFO_UPDATE_FLAGS(0),
        )
    }
    .is_ok() && enabled.as_bool()
}
unsafe extern "system" fn handler(h: HWND, msg: u32, wp: WPARAM, lp: LPARAM) -> LRESULT {
    if msg == WM_DISPLAYCHANGE
        || msg == WM_POWERBROADCAST && wp.0 == PBT_APMRESUMEAUTOMATIC as usize
    {
        ROOT.with(|r| {
            if let Some(weak) = r.borrow().as_ref() {
                let _ = weak.upgrade_in_event_loop(|ui| {
                    ui.invoke_action("display-environment-changed".into(), "".into(), 0);
                });
            }
        });
    }
    if msg == WM_SETTINGCHANGE && wp.0 == SPI_SETCLIENTAREAANIMATION.0 as usize {
        ROOT.with(|r| {
            if let Some(ui) = r.borrow().as_ref().and_then(slint::Weak::upgrade) {
                ui.global::<crate::Theme>().set_motion(client_animations());
            }
        });
    }
    if msg == WM_APP + 1 {
        if wp.0 == 6 {
            let pid = lp.0 as i32;
            ROOT.with(|r| {
                if let Some(weak) = r.borrow().as_ref() {
                    let _ = weak.upgrade_in_event_loop(move |ui| ui.invoke_action("module-keys-pid".into(), "".into(), pid));
                }
            });
            return LRESULT(0);
        }
        let page = match wp.0 {
            1 => "audio",
            2 => "battery",
            3 => "brightness",
            4 => "camera",
            5 => "",
            _ => return LRESULT(0),
        };
        ROOT.with(|r| {
            if let Some(weak) = r.borrow().as_ref() {
                let _ = weak.upgrade_in_event_loop(move |ui| {
                    if page == "camera" {
                        ui.invoke_action("show-camera".into(), "".into(), 0);
                    } else {
                        let _ = crate::chrome::show(&ui);
                        ui.window().set_minimized(false);
                        ui.invoke_nav(page.into());
                    }
                });
            }
        });
        return LRESULT(0);
    }
    if msg == WM_HOTKEY && (1..=crate::shortcuts::AUDIO_COUNT).contains(&wp.0) {
        ROOT.with(|r| {
            if let Some(ui) = r.borrow().as_ref().and_then(|v| v.upgrade()) {
                if wp.0 == 1 {
                    ui.invoke_action("guard".into(), "".into(), 0);
                } else if wp.0 == crate::shortcuts::AUDIO_COUNT {
                    ui.invoke_action("route-cycle-all".into(), "".into(), 0);
                } else {
                    ui.invoke_action("route-cycle".into(), "".into(), wp.0 as i32 - 2);
                }
            }
        });
        return LRESULT(0);
    }
    if msg == WM_APP && (lp.0 as u32 == WM_LBUTTONUP || lp.0 as u32 == WM_RBUTTONUP) {
        ROOT.with(|r| {
            if let Some(ui) = r.borrow().as_ref().and_then(|v| v.upgrade()) {
                if lp.0 as u32 == WM_RBUTTONUP {
                    let _ = menu(h, &ui);
                    return;
                }
                if wp.0 == 1 {
                    ui.invoke_action("panel".into(), "".into(), 0);
                } else {
                    let _ = crate::chrome::show(&ui);
                    ui.window().set_minimized(false);
                }
            }
        });
        return LRESULT(0);
    }
    DefWindowProcW(h, msg, wp, lp)
}
pub struct Tray(NOTIFYICONDATAW);
impl Drop for Tray {
    fn drop(&mut self) {
        unsafe {
            let _ = Shell_NotifyIconW(NIM_DELETE, &self.0);
            let _ = DestroyWindow(self.0.hWnd);
        }
    }
}
pub fn existing(camera: bool) -> bool {
    unsafe {
        if let Ok(h) = FindWindowW(w!("sTools_Tray_v031"), None) {
            if camera {
                return PostMessageW(Some(h), WM_APP + 1, WPARAM(4), LPARAM(0)).is_ok();
            }
            return PostMessageW(Some(h), WM_APP, WPARAM(0), LPARAM(WM_LBUTTONUP as isize)).is_ok();
        }
        false
    }
}
pub fn tray(ui: &crate::Hub, state: App) -> windows::core::Result<Tray> {
    unsafe {
        let instance = HINSTANCE(GetModuleHandleW(None)?.0);
        let class = WNDCLASSW {
            lpfnWndProc: Some(handler),
            hInstance: instance,
            lpszClassName: w!("sTools_Tray_v031"),
            ..Default::default()
        };
        if RegisterClassW(&class) == 0 {
            return Err(windows::core::Error::from_win32());
        }
        let icon = LoadIconW(
            Some(instance),
            windows::core::PCWSTR(std::ptr::without_provenance(1)),
        )
        .or_else(|_| LoadIconW(None, IDI_APPLICATION))?;
        let hwnd = CreateWindowExW(
            WINDOW_EX_STYLE(0),
            class.lpszClassName,
            w!("sTools Tray"),
            WS_POPUP,
            0,
            0,
            0,
            0,
            None,
            None,
            Some(instance),
            None,
        )?;
        let mut data = NOTIFYICONDATAW {
            cbSize: std::mem::size_of::<NOTIFYICONDATAW>() as u32,
            hWnd: hwnd,
            uID: 1,
            uFlags: NIF_ICON | NIF_TIP | NIF_MESSAGE,
            uCallbackMessage: WM_APP,
            hIcon: icon,
            ..Default::default()
        };
        for (i, c) in "sTools".encode_utf16().enumerate() {
            data.szTip[i] = c
        }
        let tray = Tray(data);
        APP.with(|a| a.replace(Some(state)));
        Shell_NotifyIconW(NIM_ADD, &tray.0).ok()?;
        ROOT.with(|r| r.replace(Some(ui.as_weak())));
        Ok(tray)
    }
}
// The brightness panel can also be opened from the hub. In that case
// the mouse is over a button, not over the notification area.
pub fn tray_center() -> Option<POINT> {
    unsafe {
        let icon = NOTIFYICONIDENTIFIER {
            cbSize: std::mem::size_of::<NOTIFYICONIDENTIFIER>() as u32,
            hWnd: FindWindowW(w!("sTools_Tray_v031"), None).ok()?,
            uID: 1,
            ..Default::default()
        };
        let rect = Shell_NotifyIconGetRect(&icon).ok()?;
        (rect.right > rect.left && rect.bottom > rect.top).then(|| POINT {
            x: rect.left + (rect.right - rect.left) / 2,
            y: rect.top + (rect.bottom - rect.top) / 2,
        })
    }
}
pub fn settings() {
    use windows::{
        core::w,
        Win32::UI::{Shell::ShellExecuteW, WindowsAndMessaging::SW_SHOW},
    };
    unsafe {
        ShellExecuteW(
            None,
            w!("open"),
            w!("control.exe"),
            w!("mmsys.cpl,,2"),
            None,
            SW_SHOW,
        );
    }
}
type App = std::rc::Rc<std::cell::RefCell<crate::State>>;
thread_local! {static APP:std::cell::RefCell<Option<App>>=const{std::cell::RefCell::new(None)};}
unsafe fn menu(hwnd: HWND, ui: &crate::Hub) -> windows::core::Result<()> {
    use windows::core::HSTRING;
    let mut buttons = vec![("Открыть sTools".to_string(), "open".to_string(), 0)];
    APP.with(|a| {
        if let Some(app) = a.borrow().as_ref() {
            let Ok(state) = app.try_borrow() else { return };
            if state.active("audio") {
                buttons.push((
                    if ui.get_guarded() {
                        "Остановить автогромкость"
                    } else {
                        "Включить автогромкость"
                    }
                    .into(),
                    "guard".into(),
                    0,
                ));
            }
            if let Some(items) = state.cache.get("brightness") {
                for item in items {
                    for delta in [-10, 10] {
                        let val = (item.2 + delta).clamp(0, 100);
                        buttons.push((
                            format!("{} · {}%   →   {val}%", item.1, item.2),
                            item.0.clone(),
                            val,
                        ));
                    }
                }
            }
            if let Some(items) = state.cache.get("battery") {
                for item in items {
                    buttons.push((
                        format!(
                            "{} · {}",
                            item.1,
                            if item.2 == -2 {
                                "Заряжается".into()
                            } else if item.2 < 0 {
                                "—".into()
                            } else {
                                format!("{}%", item.2)
                            }
                        ),
                        "battery".into(),
                        0,
                    ));
                }
            }
            for m in hub::core::CATALOG {
                if state.active(m.0) {
                    buttons.push((m.1.into(), m.0.into(), 0))
                }
            }
        }
    });
    buttons.push(("Выход".into(), "exit".into(), 0));
    let menu = CreatePopupMenu()?;
    let mut p = POINT::default();
    let choice = (|| -> windows::core::Result<i32> {
        for (i, (label, _, _)) in buttons.iter().enumerate() {
            AppendMenuW(
                menu,
                MF_STRING,
                i + 1,
                &HSTRING::from(label.replace('&', "&&")),
            )?
        }
        GetCursorPos(&mut p)?;
        let _ = SetForegroundWindow(hwnd);
        Ok(TrackPopupMenu(
            menu,
            TPM_RETURNCMD | TPM_RIGHTBUTTON,
            p.x,
            p.y,
            None,
            hwnd,
            None,
        )
        .0)
    })();
    DestroyMenu(menu)?;
    if let Some((_, id, v)) = buttons.get((choice? - 1) as usize) {
        match id.as_str() {
            "exit" | "guard" => ui.invoke_action(id.as_str().into(), "".into(), 0),
            "open" => {
                let _ = crate::chrome::show(ui);
                ui.window().set_minimized(false);
            }
            k if hub::core::available(k) => {
                if crate::native(k) {
                    let _ = crate::chrome::show(ui);
                    ui.window().set_minimized(false);
                }
                ui.invoke_nav(k.into());
            }
            _ => ui.invoke_action("screen".into(), id.as_str().into(), *v),
        }
    }
    Ok(())
}

pub fn low_battery(message: &str) -> windows::core::Result<()> {
    unsafe {
        let mut data = NOTIFYICONDATAW {
            cbSize: std::mem::size_of::<NOTIFYICONDATAW>() as u32,
            hWnd: FindWindowW(w!("sTools_Tray_v031"), None)?,
            uID: 1,
            uFlags: NIF_INFO,
            dwInfoFlags: NIIF_WARNING,
            ..Default::default()
        };
        for (dst, ch) in data
            .szInfoTitle
            .iter_mut()
            .zip("sTools · Низкий заряд".encode_utf16())
        {
            *dst = ch;
        }
        for (dst, ch) in data.szInfo.iter_mut().take(255).zip(message.encode_utf16()) {
            *dst = ch;
        }
        Shell_NotifyIconW(NIM_MODIFY, &data).ok()
    }
}

pub fn audio_hotkey(
    id: i32,
    binding: Option<crate::shortcuts::Binding>,
) -> windows::core::Result<()> {
    use windows::Win32::UI::Input::KeyboardAndMouse::*;
    unsafe {
        let h = FindWindowW(w!("sTools_Tray_v031"), None)?;
        if let Some((m, k)) = binding {
            RegisterHotKey(Some(h), id, HOT_KEY_MODIFIERS(m) | MOD_NOREPEAT, k)
        } else {
            UnregisterHotKey(Some(h), id)
        }
    }
}

pub fn old_version() -> bool {
    unsafe {
        FindWindowW(w!("OrbitHub_Tray_v1"), None).is_ok()
            || FindWindowW(w!("OrbitHub_Tray_v03"), None).is_ok()
    }
}

// Some drivers repeatedly wake the event loop with no window events.
// Back off only after a burst of empty wakes, and never past a timer deadline.
use slint::winit_030::{winit, CustomApplicationHandler, EventResult};
#[derive(Default)]
pub struct IdleGuard(u8);
impl CustomApplicationHandler for IdleGuard {
    fn window_event(
        &mut self,
        _: &winit::event_loop::ActiveEventLoop,
        _: winit::window::WindowId,
        _: Option<&winit::window::Window>,
        _: Option<&slint::Window>,
        _: &winit::event::WindowEvent,
    ) -> EventResult {
        self.0 = 0;
        EventResult::Propagate
    }
    fn new_events(
        &mut self,
        _: &winit::event_loop::ActiveEventLoop,
        cause: winit::event::StartCause,
    ) -> EventResult {
        use std::time::{Duration, Instant};
        if let winit::event::StartCause::WaitCancelled {
            start,
            requested_resume,
        } = cause
        {
            let budget = requested_resume.map_or(Duration::from_millis(25), |at| {
                at.saturating_duration_since(Instant::now())
            });
            if start.elapsed() < Duration::from_millis(1) && !budget.is_zero() {
                self.0 = self.0.saturating_add(1);
                if self.0 > 4 {
                    unsafe {
                        let _ = MsgWaitForMultipleObjectsEx(
                            None,
                            budget.as_millis().clamp(1, 25) as u32,
                            QS_ALLINPUT,
                            MSG_WAIT_FOR_MULTIPLE_OBJECTS_EX_FLAGS(0),
                        );
                    }
                }
                return EventResult::Propagate;
            }
        }
        self.0 = 0;
        EventResult::Propagate
    }
}
