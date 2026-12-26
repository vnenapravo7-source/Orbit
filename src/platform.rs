use hub::core::*;
use std::{
    io::Read,
    os::windows::process::CommandExt,
    process::{Command, Stdio},
    time::{Duration, Instant},
};
use windows::{
    core::{Interface, BOOL, PWSTR},
    Win32::{
        Devices::Display::*,
        Foundation::*,
        Graphics::Gdi::*,
        Media::Audio::{Endpoints::IAudioEndpointVolume, *},
        System::Com::*,
    },
};

unsafe fn owned(p: PWSTR) -> String {
    let name = p.to_string().unwrap_or_default();
    CoTaskMemFree(Some(p.0.cast()));
    name
}
unsafe fn mix(req: &Request) -> windows::core::Result<Vec<Item>> {
    let e: IMMDeviceEnumerator = CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL)?;
    let mut list = vec![];
    let gain = req.value.clamp(0, 100) as f32 / 100.;
    for (flow, label) in [(eRender, "Выход"), (eCapture, "Микрофон")] {
        let Ok(dev) = e.GetDefaultAudioEndpoint(flow, eMultimedia) else {
            continue;
        };
        let id = owned(dev.GetId()?);
        let vol: IAudioEndpointVolume = dev.Activate(CLSCTX_ALL, None)?;
        if req.key == id {
            if req.action == "mute" {
                vol.SetMute(!vol.GetMute()?.as_bool(), std::ptr::null())?
            }
            if req.action == "set" {
                vol.SetMasterVolumeLevelScalar(gain, std::ptr::null())?
            }
        }
        list.push(Item(
            id,
            label.into(),
            (vol.GetMasterVolumeLevelScalar()? * 100.).round() as i32,
            vol.GetMute()?.as_bool(),
        ));
        if flow == eCapture {
            continue;
        }
        let mgr: IAudioSessionManager2 = dev.Activate(CLSCTX_ALL, None)?;
        let sessions = mgr.GetSessionEnumerator()?;
        for i in 0..sessions.GetCount()? {
            let Ok(session) = sessions.GetSession(i) else {
                continue;
            };
            let ctl: IAudioSessionControl2 = session.cast()?;
            let id = owned(ctl.GetSessionInstanceIdentifier()?);
            let v: ISimpleAudioVolume = session.cast()?;
            let null = std::ptr::null();
            if req.key == id {
                if req.action == "set" {
                    v.SetMasterVolume(gain, null)?
                }
                if req.action == "mute" {
                    v.SetMute(!v.GetMute()?.as_bool(), null)?
                }
            }
            let pid = ctl.GetProcessId()?;
            let mut name = owned(ctl.GetDisplayName()?);
            if name.is_empty() || name.starts_with('@') {
                name = if pid == 0 {
                    "Системные звуки".into()
                } else {
                    process_name(pid)
                }
            }
            list.push(Item(
                id,
                name,
                (v.GetMasterVolume()? * 100.).round() as i32,
                v.GetMute()?.as_bool(),
            ))
        }
    }
    Ok(list)
}
unsafe fn process_name(pid: u32) -> String {
    use windows::Win32::System::Threading::*;
    let mut buf = [0u16; 1024];
    let mut len = buf.len() as u32;
    if let Ok(h) = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid) {
        let res =
            QueryFullProcessImageNameW(h, PROCESS_NAME_WIN32, PWSTR(buf.as_mut_ptr()), &mut len);
        let _ = CloseHandle(h);
        if res.is_ok() {
            return String::from_utf16_lossy(&buf[..len as usize])
                .rsplit('\\')
                .next()
                .unwrap_or_default()
                .into();
        }
    }
    format!("PID {pid}")
}
unsafe extern "system" fn collect(h: HMONITOR, _: HDC, _: *mut RECT, p: LPARAM) -> BOOL {
    (*(p.0 as *mut Vec<HMONITOR>)).push(h);
    BOOL(1)
}
unsafe fn screens(req: &Request) -> Output {
    let mut handles: Vec<HMONITOR> = vec![];
    let mut list = vec![];
    EnumDisplayMonitors(
        None,
        None,
        Some(collect),
        LPARAM(std::ptr::addr_of_mut!(handles) as isize),
    )
    .ok()
    .map_err(|e| e.to_string())?;
    for h in handles {
        let mut count = 0;
        if GetNumberOfPhysicalMonitorsFromHMONITOR(h, &mut count).is_err() || count == 0 {
            continue;
        }
        let mut monitors = vec![PHYSICAL_MONITOR::default(); count as usize];
        if GetPhysicalMonitorsFromHMONITOR(h, &mut monitors).is_err() {
            continue;
        }
        let mut failed = false;
        for (i, m) in monitors.iter().enumerate() {
            let desc = m.szPhysicalMonitorDescription;
            let name = String::from_utf16_lossy(&desc)
                .trim_end_matches('\0')
                .to_string();
            let key = format!("{:?}-{i}-{name}", h.0);
            let (mut low, mut cur, mut high) = (0, 0, 0);
            let dev = m.hPhysicalMonitor;
            if GetMonitorBrightness(dev, &mut low, &mut cur, &mut high) == 0 || high <= low {
                continue;
            }
            if req.key == key && req.action == "set" {
                let target = low
                    + (((high - low) as f64 * req.value.clamp(0, 100) as f64 / 100.).round()
                        as u32);
                if SetMonitorBrightness(dev, target) == 0
                    || GetMonitorBrightness(dev, &mut low, &mut cur, &mut high) == 0
                    || high <= low
                {
                    failed = true;
                    continue;
                }
            }
            let pct = (cur.saturating_sub(low) as f64 * 100. / (high - low) as f64).round() as i32;
            list.push(Item(
                key,
                format!("{} · {name}", list.len() + 1),
                pct,
                false,
            ))
        }
        DestroyPhysicalMonitors(&monitors).map_err(|e| e.to_string())?;
        if failed {
            return Err("Монитор не подтвердил изменение".into());
        }
    }
    Ok(list)
}
fn ps(code: &str) -> Result<String, String> {
    let root = std::env::var("SystemRoot").map_err(|e| e.to_string())?;
    let mut child = Command::new(format!(
        r"{root}\System32\WindowsPowerShell\v1.0\powershell.exe"
    ))
    .creation_flags(0x08000000)
    .args([
        "-NoProfile",
        "-NonInteractive",
        "-Command",
        &format!(
            "$ErrorActionPreference='Stop';[Console]::OutputEncoding=[Text.Encoding]::UTF8;{code}"
        ),
    ])
    .stdout(Stdio::piped())
    .stderr(Stdio::null())
    .spawn()
    .map_err(|e| e.to_string())?;
    let mut stream = child.stdout.take().unwrap();
    let reader = std::thread::spawn(move || {
        let mut buf = String::new();
        stream.read_to_string(&mut buf).map(|_| buf)
    });
    let start = Instant::now();
    loop {
        if let Some(status) = child.try_wait().map_err(|e| e.to_string())? {
            if !status.success() {
                return Err("Windows не предоставила данные".into());
            }
            return reader
                .join()
                .map_err(|_| "Ошибка чтения")?
                .map_err(|e| e.to_string());
        }
        if start.elapsed() > Duration::from_secs(10) {
            let _ = child.kill();
            let _ = child.wait();
            return Err("Истекло время ожидания Windows".into());
        }
        std::thread::sleep(Duration::from_millis(40))
    }
}
fn batteries() -> Output {
    let data = ps(
        r#"Get-PnpDevice -PresentOnly -Class Bluetooth | ForEach-Object {
$d=$_; $p=Get-PnpDeviceProperty -InstanceId $d.InstanceId -KeyName '{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2' -ErrorAction SilentlyContinue
if($null -ne $p.Data){"$($p.Data)|$($d.InstanceId)|$($d.FriendlyName)"}
}"#,
    )?;
    Ok(data
        .lines()
        .filter_map(|line| {
            let mut parts = line.splitn(3, '|');
            let n = parts.next()?.parse().ok()?;
            if !(0..=100).contains(&n) {
                return None;
            }
            Some(Item(parts.next()?.into(), parts.next()?.into(), n, false))
        })
        .collect())
}
pub fn run(page: &str, req: Request) -> Output {
    match page {
        "battery" => batteries(),
        "brightness" => brightness(&req),
        "audio" => unsafe {
            CoInitializeEx(None, COINIT_MULTITHREADED)
                .ok()
                .map_err(|e| e.to_string())?;
            let res = mix(&req);
            CoUninitialize();
            res.map_err(|e| e.to_string())
        },
        _ => Err("Нет адаптера".into()),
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
            w!("ms-settings:sound"),
            None,
            None,
            SW_SHOW,
        );
    }
}
use slint::ComponentHandle;
use windows::{
    core::w,
    Win32::{
        System::LibraryLoader::GetModuleHandleW,
        UI::{Input::KeyboardAndMouse::GetAsyncKeyState, Shell::*, WindowsAndMessaging::*},
    },
};
thread_local! {static ROOT:std::cell::RefCell<Option<slint::Weak<crate::Hub>>>=const{std::cell::RefCell::new(None)};}
unsafe extern "system" fn handler(h: HWND, msg: u32, wp: WPARAM, lp: LPARAM) -> LRESULT {
    if msg == WM_APP && (lp.0 as u32 == WM_LBUTTONUP || lp.0 as u32 == WM_RBUTTONUP) {
        ROOT.with(|r| {
            if let Some(ui) = r.borrow().as_ref().and_then(|v| v.upgrade()) {
                let _ = ui.show();
                ui.window().set_minimized(false);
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
pub fn existing() -> bool {
    unsafe {
        if let Ok(h) = FindWindowW(w!("OrbitHub_Tray_v1"), None) {
            return PostMessageW(Some(h), WM_APP, WPARAM(0), LPARAM(WM_LBUTTONUP as isize)).is_ok();
        }
        false
    }
}
pub fn tray(ui: &crate::Hub) -> windows::core::Result<Tray> {
    unsafe {
        let instance = HINSTANCE(GetModuleHandleW(None)?.0);
        let class = WNDCLASSW {
            lpfnWndProc: Some(handler),
            hInstance: instance,
            lpszClassName: w!("OrbitHub_Tray_v1"),
            ..Default::default()
        };
        if RegisterClassW(&class) == 0 {
            return Err(windows::core::Error::from_win32());
        }
        let icon = LoadIconW(None, IDI_APPLICATION)?;
        let hwnd = CreateWindowExW(
            WINDOW_EX_STYLE(0),
            class.lpszClassName,
            w!("Orbit Tray"),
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
        for (i, c) in "Orbit".encode_utf16().enumerate() {
            data.szTip[i] = c
        }
        let tray = Tray(data);
        Shell_NotifyIconW(NIM_ADD, &tray.0).ok()?;
        ROOT.with(|r| r.replace(Some(ui.as_weak())));
        Ok(tray)
    }
}
pub fn explorer() -> Option<usize> {
    unsafe {
        let h = GetForegroundWindow();
        let mut buf = [0; 64];
        let len = GetClassNameW(h, &mut buf);
        if String::from_utf16_lossy(&buf[..len as usize]) != "CabinetWClass" {
            return None;
        }
        Some(h.0 as usize)
    }
}
pub fn down(key: i32) -> bool {
    unsafe { GetAsyncKeyState(key) < 0 }
}
pub fn selected(h: usize) -> Result<String, String> {
    let code = r#"Add-Type -AssemblyName UIAutomationClient
$f=[Windows.Automation.AutomationElement]::FocusedElement
if ($f.Current.ControlType -ne [Windows.Automation.ControlType]::ListItem) {exit}
$items=@((New-Object -ComObject Shell.Application).Windows() | Where-Object {$_.HWND -eq TARGET})
if($items.Count -eq 1){$s=$items[0].Document.SelectedItems();if($s.Count -eq 1){$s.Item(0).Path}}"#;
    ps(&code.replace("TARGET", &h.to_string())).map(|s| s.trim().into())
}
pub fn foreground() -> bool {
    unsafe {
        let mut pid = 0;
        GetWindowThreadProcessId(GetForegroundWindow(), Some(&mut pid));
        pid == std::process::id()
    }
}
fn brightness(req: &Request) -> Output {
    let external = unsafe { screens(req) }?;
    let mut rows = external;
    let script = r#"$screens=Get-CimInstance -Namespace root/wmi -ClassName WmiMonitorBrightness -ErrorAction SilentlyContinue
foreach($s in $screens){if($s.Active){"$($s.CurrentBrightness)|$($s.InstanceName)"}}"#;
    if req.key.starts_with("panel:") && req.action == "set" {
        let instance = req.key.trim_start_matches("panel:").replace('\'', "''");
        ps(&format!(
            r#"$m=@(Get-CimInstance -Namespace root/wmi -ClassName WmiMonitorBrightnessMethods | Where-Object {{$_.Active -and $_.InstanceName -eq '{instance}'}})
if($m.Count -ne 1){{throw 'Display disconnected'}}
Invoke-CimMethod -InputObject $m[0] -MethodName WmiSetBrightness -Arguments @{{Timeout=[uint32]0;Brightness=[byte]{}}}"#,
            req.value.clamp(0, 100)
        ))?;
    }
    match ps(script) {
        Ok(s) => {
            for line in s.lines() {
                if let Some((n, id)) = line.split_once('|') {
                    if let Ok(level) = n.parse() {
                        rows.push(Item(
                            format!("panel:{id}"),
                            "Встроенный экран".into(),
                            level,
                            false,
                        ))
                    }
                }
            }
        }
        Err(e) if rows.is_empty() => return Err(e),
        Err(_) => {}
    }
    Ok(rows)
}

pub struct Guard {
    stop: std::sync::mpsc::Sender<()>,
    thread: Option<std::thread::JoinHandle<()>>,
}
impl Drop for Guard {
    fn drop(&mut self) {
        let _ = self.stop.send(());
        if let Some(worker) = self.thread.take() {
            let _ = worker.join();
        }
    }
}
pub fn protect(ui: &crate::Hub, target: i32) -> Guard {
    let weak = ui.as_weak();
    let (stop, rx) = std::sync::mpsc::channel();
    let thread = std::thread::spawn(move || unsafe {
        let result = CoInitializeEx(None, COINIT_MULTITHREADED)
            .ok()
            .and_then(|_| {
                let res = limit_loop(&rx, target as f32 / 100.);
                CoUninitialize();
                res
            });
        if let Err(e) = result {
            let _ = weak.upgrade_in_event_loop(move |ui| {
                ui.set_guarded(false);
                if ui.get_page() == "audio" {
                    ui.set_status(format!("Ограничение остановлено • {e}").into())
                }
            });
        }
    });
    Guard {
        stop,
        thread: Some(thread),
    }
}
unsafe fn limit_loop(rx: &std::sync::mpsc::Receiver<()>, target: f32) -> windows::core::Result<()> {
    use windows::Win32::Media::Audio::Endpoints::IAudioMeterInformation;
    let e: IMMDeviceEnumerator = CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL)?;
    let dev = e.GetDefaultAudioEndpoint(eRender, eMultimedia)?;
    let meter: IAudioMeterInformation = dev.Activate(CLSCTX_ALL, None)?;
    let vol: IAudioEndpointVolume = dev.Activate(CLSCTX_ALL, None)?;
    loop {
        if !matches!(
            rx.recv_timeout(Duration::from_millis(75)),
            Err(std::sync::mpsc::RecvTimeoutError::Timeout)
        ) {
            return Ok(());
        }
        let old = vol.GetMasterVolumeLevelScalar()?;
        let new = limited_gain(meter.GetPeakValue()?, old, target);
        if new + 0.005 < old {
            vol.SetMasterVolumeLevelScalar(new, std::ptr::null())?
        }
    }
}
