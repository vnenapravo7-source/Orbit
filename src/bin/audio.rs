#[path = "audio/dsp.rs"]
mod dsp;
#[path = "audio/hardware.rs"]
mod hardware;
#[path = "audio/stream.rs"]
mod stream;
use hub::core::*;
use windows::{
    core::{Interface, PWSTR},
    Win32::{
        Devices::FunctionDiscovery::PKEY_Device_FriendlyName,
        Foundation::*,
        Media::Audio::{Endpoints::*, *},
        System::Com::{StructuredStorage::*, *},
    },
};
unsafe fn owned(p: PWSTR) -> String {
    let name = p.to_string().unwrap_or_default();
    CoTaskMemFree(Some(p.0.cast()));
    name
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
use std::{
    collections::{HashMap, HashSet},
    ptr::null,
    time::Duration,
};
use windows::core::Result as Win;
unsafe fn friendly(d: &IMMDevice) -> Win<String> {
    let mut prop = d
        .OpenPropertyStore(STGM_READ)?
        .GetValue(&PKEY_Device_FriendlyName)?;
    let value = PropVariantToStringAlloc(&prop);
    PropVariantClear(&mut prop)?;
    Ok(owned(value?))
}
fn pct(v: f32) -> i32 {
    (v * 100.).round() as i32
}
unsafe fn enumerate(e: &IMMDeviceEnumerator, r: &Request) -> Win<Vec<Item>> {
    let mut rows = vec![];
    let gain = r.value.clamp(0, 100) as f32 / 100.;
    for (flow, prefix, label) in [(eRender, "out", "Выход"), (eCapture, "in", "Вход")] {
        let default = e
            .GetDefaultAudioEndpoint(flow, eMultimedia)
            .and_then(|d| d.GetId())
            .map(|p| owned(p))
            .unwrap_or_default();
        let all = e.EnumAudioEndpoints(flow, DEVICE_STATE_ACTIVE)?;
        for i in 0..all.GetCount()? {
            let Ok(d) = all.Item(i) else { continue };
            let id = owned(d.GetId()?);
            let key = format!("{prefix}:{id}");
            let name = friendly(&d).unwrap_or_else(|_| format!("{label} {}", i + 1));
            let title = format!(
                "{} · {name}",
                if id == default {
                    format!("{label} • основной")
                } else {
                    label.into()
                }
            );
            let Ok(v) = d.Activate::<IAudioEndpointVolume>(CLSCTX_ALL, None) else {
                rows.push(Item(key, title, -1, false));
                continue;
            };
            if r.key == key {
                match r.action.as_str() {
                    "mute" => v.SetMute(!v.GetMute()?.as_bool(), null())?,
                    "set" => v.SetMasterVolumeLevelScalar(gain, null())?,
                    _ => {}
                }
            }
            rows.push(Item(
                key,
                title,
                pct(v.GetMasterVolumeLevelScalar()?),
                v.GetMute()?.as_bool(),
            ));
            if flow == eCapture {
                continue;
            }
            let Ok(sessions) = sessions(&d) else { continue };
            for (key, vol, _, pid) in sessions {
                if r.key == key {
                    match r.action.as_str() {
                        "mute" => vol.SetMute(!vol.GetMute()?.as_bool(), null())?,
                        "set" => vol.SetMasterVolume(gain, null())?,
                        _ => {}
                    }
                }
                let app = if pid == 0 {
                    "Системные звуки".into()
                } else {
                    process_name(pid)
                };
                rows.push(Item(
                    key,
                    format!("    {app}   /   {name}"),
                    pct(vol.GetMasterVolume()?),
                    vol.GetMute()?.as_bool(),
                ));
            }
        }
    }
    Ok(rows)
}
type Session = (String, ISimpleAudioVolume, IAudioMeterInformation, u32);
unsafe fn sessions(d: &IMMDevice) -> Win<Vec<Session>> {
    let mgr: IAudioSessionManager2 = d.Activate(CLSCTX_ALL, None)?;
    let all = mgr.GetSessionEnumerator()?;
    let mut list = vec![];
    for i in 0..all.GetCount()? {
        let Ok(s) = all.GetSession(i) else { continue };
        let Ok(c) = s.cast::<IAudioSessionControl2>() else {
            continue;
        };
        if let (Ok(id), Ok(v), Ok(m), Ok(pid)) = (
            c.GetSessionInstanceIdentifier(),
            c.cast::<ISimpleAudioVolume>(),
            c.cast::<IAudioMeterInformation>(),
            c.GetProcessId(),
        ) {
            list.push((format!("app:{}", owned(id)), v, m, pid))
        }
    }
    Ok(list)
}
// One meter per render endpoint. A simultaneous burst can exceed the
// threshold even when every individual session is below it.
struct OutputMeter {
    meter: Option<IAudioMeterInformation>,
    peak: f32,
}
fn limit_mix(requested: f32, current: f32, session: f32, mix: f32, cap: f32) -> f32 {
    if mix.is_finite() && mix > cap && session > 0.001 {
        requested.min(current * cap / mix)
    } else {
        requested
    }
}
struct Track {
    output: usize,
    vol: ISimpleAudioVolume,
    meter: IAudioMeterInformation,
    base: f32,
    last: f32,
    envelope: f32,
}
fn follow(peak: f32, env: &mut f32, current: f32, base: f32, cap: f32) -> f32 {
    if !peak.is_finite() {
        return current;
    }
    *env = peak.max(*env * 0.955);
    let desired = base.min(cap / env.max(0.001));
    desired.min(current + 0.006).clamp(0., base)
}
impl Drop for Track {
    fn drop(&mut self) {
        unsafe {
            if let Ok(now) = self.vol.GetMasterVolume() {
                if (now - self.last).abs() < 0.002 && now < self.base {
                    let _ = self.vol.SetMasterVolume(self.base, null());
                }
            }
        }
    }
}
#[derive(serde::Deserialize)]
#[serde(untagged)]
enum GuardCommand {
    Limit(i32),
    Manual(HashSet<String>),
}
unsafe fn guard(e: &IMMDeviceEnumerator, mut cap: f32) -> Win<()> {
    use std::io::BufRead;
    let (tx, rx) = std::sync::mpsc::channel();
    std::thread::spawn(move || {
        for line in std::io::stdin().lock().lines().map_while(Result::ok) {
            let Ok(value) = serde_json::from_str::<GuardCommand>(&line) else {
                break;
            };
            if tx.send(value).is_err() {
                break;
            }
        }
    });
    let mut manual = HashSet::new();
    let mut active: HashMap<String, Track> = HashMap::new();
    let mut outputs = Vec::new();
    let mut tick = 0;
    loop {
        if tick == 0 {
            let all = e.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE)?;
            let mut next = HashMap::new();
            outputs.clear();
            for i in 0..all.GetCount()? {
                let Ok(d) = all.Item(i) else { continue };
                let output = outputs.len();
                outputs.push(OutputMeter {
                    meter: d.Activate::<IAudioMeterInformation>(CLSCTX_ALL, None).ok(),
                    peak: 0.,
                });
                let Ok(list) = sessions(&d) else { continue };
                for (key, vol, meter, _) in list {
                    if manual.contains(&key) {
                        continue;
                    }
                    let Ok(base) = vol.GetMasterVolume() else {
                        continue;
                    };
                    let mut t = active.remove(&key).unwrap_or(Track {
                        output,
                        vol,
                        meter,
                        base,
                        last: base,
                        envelope: 0.,
                    });
                    t.output = output;
                    next.insert(key, t);
                }
            }
            active = next;
        }
        for output in &mut outputs {
            output.peak = output
                .meter
                .as_ref()
                .and_then(|m| m.GetPeakValue().ok())
                .unwrap_or_default();
        }
        for t in active.values_mut() {
            let (Ok(current), Ok(peak)) = (t.vol.GetMasterVolume(), t.meter.GetPeakValue()) else {
                continue;
            };
            if (current - t.last).abs() > 0.002 {
                t.base = current;
                t.last = current;
            }
            let target = follow(peak, &mut t.envelope, current, t.base, cap);
            let target = limit_mix(target, current, peak, outputs[t.output].peak, cap);
            if (target - current).abs() > 0.001 && t.vol.SetMasterVolume(target, null()).is_ok() {
                t.last = target;
            }
        }
        tick = (tick + 1) % 40;
        match rx.recv_timeout(Duration::from_millis(25)) {
            Ok(GuardCommand::Limit(level)) => cap = level.clamp(5, 100) as f32 / 100.,
            Ok(GuardCommand::Manual(keys)) => {
                manual = keys;
                tick = 0;
            }
            Err(std::sync::mpsc::RecvTimeoutError::Timeout) => (),
            Err(std::sync::mpsc::RecvTimeoutError::Disconnected) => break,
        }
    }
    Ok(())
}
unsafe fn run(r: Request) -> Win<Vec<Item>> {
    let e: IMMDeviceEnumerator = CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL)?;
    if r.action.starts_with("hw:") {
        return hardware::probe(&e, &r);
    }
    if r.action == "guard" {
        guard(&e, r.value.clamp(5, 100) as f32 / 100.)?;
        Ok(vec![])
    } else {
        if r.action == "prefer" {
            select(&e, &r.key)?;
        }
        enumerate(&e, &r)
    }
}
fn main() {
    let voice = std::env::args().nth(1).as_deref() == Some("voice");
    if voice || std::env::args().nth(1).as_deref() == Some("stream") {
        stream::main(&std::env::args().nth(2).unwrap_or_default(), voice);
        return;
    }
    worker(|r| unsafe {
        CoInitializeEx(None, COINIT_MULTITHREADED)
            .ok()
            .map_err(|e| e.to_string())?;
        let res = run(r);
        CoUninitialize();
        res.map_err(|e| e.to_string())
    })
}
#[test]
fn burst_and_recovery() {
    let mut e = 0.;
    let mut v = follow(1., &mut e, 0.8, 0.8, 0.35);
    assert_eq!(v, 0.35);
    for _ in 0..200 {
        v = follow(0.1, &mut e, v, 0.8, 0.35);
        assert!(v <= 0.8)
    }
    assert_eq!(v, 0.8);
    assert_eq!(follow(0.1, &mut e, 0., 0., 0.35), 0.);
}

// Windows has no documented Core Audio setter for default endpoints.
// Use only the known IPolicyConfig IID, never assume another version has this ABI.
#[repr(C)]
pub struct PolicyVtbl {
    base: windows::core::IUnknown_Vtbl,
    other: [usize; 10],
    set: unsafe extern "system" fn(
        *mut std::ffi::c_void,
        windows::core::PCWSTR,
        ERole,
    ) -> windows::core::HRESULT,
}
windows::core::imp::define_interface!(Policy, PolicyVtbl, 0xf8679f50_850a_41cf_9c72_430f290290c8);
unsafe fn select(e: &IMMDeviceEnumerator, key: &str) -> Win<()> {
    use windows::core::{Error, GUID, HSTRING};
    let (flow, id) = if let Some(id) = key.strip_prefix("out:") {
        (eRender, id)
    } else if let Some(id) = key.strip_prefix("in:") {
        (eCapture, id)
    } else {
        return Err(Error::from_hresult(E_INVALIDARG));
    };
    let new = HSTRING::from(id);
    let endpoint = e.GetDevice(&new)?;
    if endpoint.GetState()? != DEVICE_STATE_ACTIVE
        || endpoint.cast::<IMMEndpoint>()?.GetDataFlow()? != flow
    {
        return Err(Error::from_hresult(E_INVALIDARG));
    }
    let policy: Policy = CoCreateInstance(
        &GUID::from_u128(0x870af99c_171d_4f9e_af0d_e63df40c2bc9),
        None,
        CLSCTX_ALL,
    )?;
    let old = e.GetDefaultAudioEndpoint(flow, eMultimedia)?;
    if old
        .Activate::<IAudioEndpointVolume>(CLSCTX_ALL, None)?
        .GetMute()?
        .as_bool()
    {
        endpoint
            .Activate::<IAudioEndpointVolume>(CLSCTX_ALL, None)?
            .SetMute(true, null())?;
    }
    let set = |role| {
        (policy.vtable().set)(policy.as_raw(), windows::core::PCWSTR(new.as_ptr()), role).ok()
    };
    set(eMultimedia)?;
    set(eConsole)?;
    if owned(e.GetDefaultAudioEndpoint(flow, eMultimedia)?.GetId()?) != id {
        return Err(Error::from_hresult(E_FAIL));
    }
    Ok(())
}

#[test]
fn shared_output_peak() {
    assert_eq!(limit_mix(0.8, 0.8, 0.4, 1.0, 0.5), 0.4);
    assert_eq!(limit_mix(0.8, 0.8, 0.4, 0.4, 0.5), 0.8);
    assert_eq!(limit_mix(0.8, 0.8, 0., 1., 0.5), 0.8);
    assert_eq!(limit_mix(0.3, 0.8, 0.4, 1.0, 0.5), 0.3);
}

#[test]
fn manual_sessions_are_unambiguous() {
    assert!(matches!(
        serde_json::from_str::<GuardCommand>("50").unwrap(),
        GuardCommand::Limit(50)
    ));
    assert!(
        matches!(serde_json::from_str::<GuardCommand>(r#"["app:foo"]"#).unwrap(),GuardCommand::Manual(set) if set.contains("app:foo"))
    );
}
