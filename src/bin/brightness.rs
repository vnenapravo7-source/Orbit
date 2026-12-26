use hub::core::*;
use std::{
    io::Read,
    os::windows::process::CommandExt,
    process::{Command, Stdio},
    time::{Duration, Instant},
};
use windows::{
    core::BOOL,
    Win32::{Devices::Display::*, Foundation::*, Graphics::Gdi::*},
};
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
        let mut info = MONITORINFOEXW::default();
        info.monitorInfo.cbSize = std::mem::size_of::<MONITORINFOEXW>() as u32;
        if !GetMonitorInfoW(h, &mut info.monitorInfo).as_bool() {
            continue;
        }
        let port = String::from_utf16_lossy(&info.szDevice)
            .trim_end_matches('\0')
            .trim_start_matches(r"\\.\")
            .to_owned();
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
            let mut d = DISPLAY_DEVICEW {
                cb: std::mem::size_of::<DISPLAY_DEVICEW>() as u32,
                ..Default::default()
            };
            let ok = EnumDisplayDevicesW(
                windows::core::PCWSTR(info.szDevice.as_ptr()),
                i as u32,
                &mut d,
                0,
            )
            .as_bool();
            let ident = String::from_utf16_lossy(&d.DeviceID)
                .trim_end_matches('\0')
                .to_owned();
            let model = if ok {
                ident.split('\\').nth(1).unwrap_or(&name)
            } else {
                &name
            };
            let key = format!("{port}|{ident}|{i}");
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
                format!("{model}  ·  {port}  ·  {name}"),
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
        if start.elapsed() > Duration::from_secs(3) {
            let _ = child.kill();
            let _ = child.wait();
            return Err("Истекло время ожидания Windows".into());
        }
        std::thread::sleep(Duration::from_millis(40))
    }
}
fn brightness(req: &Request) -> Output {
    let external = unsafe { screens(req) }?;
    let mut rows = external;

    let script = r#"$ids=Get-CimInstance -Namespace root/wmi -ClassName WmiMonitorID -ErrorAction SilentlyContinue
foreach($m in $ids){if($m.Active){$n=-join ($m.UserFriendlyName | Where-Object {$_} | ForEach-Object {[char]$_}); if($n){"name|$($m.InstanceName)|$n"}}}
$screens=Get-CimInstance -Namespace root/wmi -ClassName WmiMonitorBrightness -ErrorAction SilentlyContinue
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
                if let Some((instance, model)) =
                    line.strip_prefix("name|").and_then(|v| v.split_once('|'))
                {
                    if let Some(code) = instance.split('\\').nth(1) {
                        for row in rows.iter_mut().filter(|r| r.1.starts_with(code)) {
                            row.1 =
                                format!("{model}  ·  {}", row.0.split('|').next().unwrap_or(code));
                        }
                    }
                    continue;
                }
                if let Some((n, id)) = line.split_once('|') {
                    if let Ok(level) = n.parse() {
                        rows.push(Item(
                            format!("panel:{id}"),
                            format!("Встроенный экран · {id}"),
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

fn main() {
    worker(|req| brightness(&req))
}
