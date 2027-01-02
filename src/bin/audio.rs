#[path = "audio/dsp.rs"]
mod dsp;
#[path = "audio/identity.rs"]
mod identity;
#[path = "audio/policy.rs"]
mod policy;
#[path = "audio/router.rs"]
mod router;
#[path = "audio/stream.rs"]
mod stream;
#[path = "audio/virtualbus/mod.rs"]
mod virtualbus;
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
unsafe fn process_path(pid: u32) -> Option<String> {
    use windows::Win32::System::Threading::*;
    let mut buf = [0u16; 1024];
    let mut len = buf.len() as u32;
    if let Ok(h) = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid) {
        let res =
            QueryFullProcessImageNameW(h, PROCESS_NAME_WIN32, PWSTR(buf.as_mut_ptr()), &mut len);
        let _ = CloseHandle(h);
        if res.is_ok() {
            return Some(String::from_utf16_lossy(&buf[..len as usize]));
        }
    }
    None
}
unsafe fn process_name(pid: u32) -> String {
    process_path(pid)
        .and_then(|path| path.rsplit('\\').next().map(str::to_owned))
        .unwrap_or_else(|| format!("PID {pid}"))
}
unsafe fn our_stream(pid: u32) -> bool {
    if pid == std::process::id() {
        return true;
    }
    if pid == 0 {
        return false;
    }
    static SELF: std::sync::OnceLock<String> = std::sync::OnceLock::new();
    let path = SELF.get_or_init(|| {
        std::env::current_exe()
            .unwrap_or_default()
            .to_string_lossy()
            .into_owned()
    });
    !path.is_empty() && process_path(pid).is_some_and(|p| path.eq_ignore_ascii_case(&p))
}
use std::{
    collections::{HashMap, HashSet},
    ptr::null,
    time::Duration,
};
use windows::core::Result as Win;
fn pct(v: f32) -> i32 {
    (v * 100.).round() as i32
}
struct AppMixer {
    label: String,
    endpoint: String,
    endpoint_name: String,
    rank: u8,
    pids: std::collections::BTreeSet<u32>,
    volumes: Vec<ISimpleAudioVolume>,
}

fn app_identity(app: &str, pid: u32) -> String {
    hub::routes::application(app).unwrap_or_else(|| format!("pid:{pid}"))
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
        let calls = e.GetDefaultAudioEndpoint(flow, eCommunications)
            .and_then(|d| d.GetId()).map(|p| owned(p)).unwrap_or_default();
        let all = e.EnumAudioEndpoints(flow, DEVICE_STATE_ACTIVE)?;
        let mut apps = std::collections::BTreeMap::<String, AppMixer>::new();
        for i in 0..all.GetCount()? {
            let Ok(d) = all.Item(i) else { continue };
            let Ok(raw_id) = d.GetId() else { continue };
            let id = owned(raw_id);
            let key = format!("{prefix}:{id}");
            let name = identity::label(e, &d).unwrap_or_else(|_| format!("{label} {}", i + 1));
            let title = format!(
                "{} · {name}",
                if id == default && id == calls {
                    format!("{label} • основной и связь")
                } else if id == default {
                    format!("{label} • основной")
                } else if id == calls {
                    format!("{label} • связь")
                } else {
                    label.into()
                }
            );
            let (level, muted) = if let Ok(v) = d.Activate::<IAudioEndpointVolume>(CLSCTX_ALL, None)
            {
                if r.key == key {
                    match r.action.as_str() {
                        "mute-set" if matches!(r.value, 0 | 1) => {
                            v.SetMute(r.value == 1, null())?
                        }
                        "mute" => v.SetMute(!v.GetMute()?.as_bool(), null())?,
                        "set" => v.SetMasterVolumeLevelScalar(gain, null())?,
                        _ => {}
                    }
                }
                match (v.GetMasterVolumeLevelScalar(), v.GetMute()) {
                    (Ok(level), Ok(muted)) => (pct(level), muted.as_bool()),
                    _ => (-1, false),
                }
            } else {
                (-1, false)
            };
            rows.push(Item(key.clone(), title, level, muted));
            let Ok(sessions) = sessions(&d, &key) else { continue };
            let rank = if hub::routes::virtual_id(&name).is_some() {
                2
            } else {
                u8::from(id == default || id == calls)
            };
            for (_, volume, _, pid) in sessions {
                if our_stream(pid) {
                    continue;
                }
                let app = if pid == 0 { "Системные звуки".into() } else { process_name(pid) };
                let group = app_identity(&app, pid);
                let mixer = apps.entry(group).or_insert_with(|| AppMixer {
                    label: app,
                    endpoint: key.clone(),
                    endpoint_name: name.clone(),
                    rank,
                    pids: Default::default(),
                    volumes: Vec::new(),
                });
                if rank > mixer.rank || rank == mixer.rank && key < mixer.endpoint {
                    mixer.endpoint.clone_from(&key);
                    mixer.endpoint_name.clone_from(&name);
                    mixer.rank = rank;
                }
                if pid != 0 {
                    mixer.pids.insert(pid);
                }
                mixer.volumes.push(volume);
            }
        }
        for (group, mixer) in apps {
            let key = app_group_key(prefix, &group);
            let mut readings = mixer.volumes.iter().filter_map(|v| {
                Some((v.GetMasterVolume().ok()?, v.GetMute().ok()?.as_bool()))
            }).peekable();
            if readings.peek().is_none() {
                continue;
            }
            let (mut gain_read, mut muted) = readings.fold(
                (0.0_f32, true),
                |(max_gain, all_muted), (gain, muted)| (max_gain.max(gain), all_muted && muted),
            );
            if r.key == key {
                match r.action.as_str() {
                    "mute" => {
                        muted = !muted;
                        for volume in &mixer.volumes {
                            volume.SetMute(muted, null())?;
                        }
                    }
                    "set" => {
                        for volume in &mixer.volumes {
                            volume.SetMasterVolume(gain, null())?;
                        }
                        gain_read = gain;
                    }
                    _ => {}
                }
            }
            let pids = mixer.pids.iter().map(u32::to_string).collect::<Vec<_>>().join(",");
            rows.push(Item(
                key,
                format!("{}\n{}\n{}\n{pids}", mixer.label, mixer.endpoint_name, mixer.endpoint),
                pct(gain_read),
                muted,
            ));
        }
    }
    Ok(rows)
}
type Session = (
    String,
    ISimpleAudioVolume,
    Option<IAudioMeterInformation>,
    u32,
);
fn session_key(endpoint: &str, instance: &str, pid: u32) -> String {
    format!("app:{}:{endpoint}{instance}|{pid}", endpoint.len())
}
fn app_group_key(direction: &str, group: &str) -> String {
    format!("app:mixer:{direction}:{group}")
}

unsafe fn sessions(d: &IMMDevice, endpoint: &str) -> Win<Vec<Session>> {
    let mgr: IAudioSessionManager2 = d.Activate(CLSCTX_ALL, None)?;
    let all = mgr.GetSessionEnumerator()?;
    let mut list = vec![];
    for i in 0..all.GetCount()? {
        let Ok(s) = all.GetSession(i) else { continue };
        let Ok(c) = s.cast::<IAudioSessionControl2>() else {
            continue;
        };
        if c.GetState().is_ok_and(|s| s == AudioSessionStateExpired) {
            continue;
        }
        if let (Ok(id), Ok(v), m, Ok(pid)) = (
            c.GetSessionInstanceIdentifier().map(|id| owned(id)),
            c.cast::<ISimpleAudioVolume>(),
            c.cast::<IAudioMeterInformation>().ok(),
            c.GetProcessId(),
        ) {
            let key = session_key(endpoint, &id, pid);
            if !list.iter().any(|entry: &Session| entry.0 == key) {
                list.push((key, v, m, pid));
            }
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
                let Ok(id) = d.GetId() else { continue };
                let endpoint = format!("out:{}", owned(id));
                let Ok(list) = sessions(&d, &endpoint) else { continue };
                for (key, vol, meter, pid) in list {
                    // A missing meter only disables automatic limiting.
                    // Such sessions are still adjustable in the mixer.
                    let Some(meter) = meter else { continue };
                    if our_stream(pid) || manual.contains(&key) {
                        continue;
                    }
                    if !manual.is_empty() {
                        let group = if pid == 0 { "pid:0".into() } else {
                            app_identity(&process_name(pid), pid)
                        };
                        if manual.contains(&app_group_key("out", &group)) {
                            continue;
                        }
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

#[test]
fn session_controls_do_not_share_keys_between_endpoints() {
    assert_ne!(session_key("out:gaming", "session", 18), session_key("in:mic", "session", 18));
    assert_ne!(session_key("out:gaming", "session", 18), session_key("out:chat", "session", 18));
    assert!(session_key("out:game", "session", 18).ends_with("|18"));
    assert_ne!(app_group_key("out", "discord.exe"), app_group_key("in", "discord.exe"));
    assert_eq!(app_group_key("out", &app_identity("Discord.exe", 18)), app_group_key("out", &app_identity("DISCORD.EXE", 21)));
    assert_ne!(app_group_key("out", "discord.exe"), app_group_key("out", "sample.exe"));
}
unsafe fn run(r: Request) -> Win<Vec<Item>> {
    let e: IMMDeviceEnumerator = CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL)?;
    if r.action == "guard" {
        guard(&e, r.value.clamp(5, 100) as f32 / 100.)?;
        Ok(vec![])
    } else {
        if r.action == "prefer-virtual" {
            prefer_virtual(&e)?;
        } else if matches!(r.action.as_str(), "prefer" | "prefer-calls") {
            select(&e, &r.key, r.action == "prefer-calls")?;
        }
        enumerate(&e, &r)
    }
}
fn listen(
    input: impl std::io::BufRead,
    mut output: impl std::io::Write,
    run: impl Fn(Request) -> Output,
) -> std::io::Result<()> {
    for line in input.lines() {
        let line = line?;
        let result = serde_json::from_str::<Request>(&line)
            .map_err(|e| e.to_string())
            .and_then(|r| {
                if matches!(
                    r.action.as_str(),
                    "" | "set" | "prefer" | "prefer-calls" | "prefer-virtual" | "mute"
                ) || r.action == "mute-set"
                    && matches!(r.value, 0 | 1)
                    && (r.key.starts_with("in:") || r.key.starts_with("out:"))
                {
                    run(r)
                } else {
                    Err("Нет такой команды".to_owned())
                }
            });
        serde_json::to_writer(&mut output, &result)?;
        output.write_all(b"\n")?;
        output.flush()?;
    }
    Ok(())
}
#[test]
fn explicit_mute_is_endpoint_only_and_boolean() {
    for (key, value, valid) in [
        ("in:mic", 1, true),
        ("out:speaker", 0, true),
        ("app:1", 1, false),
        ("in:mic", 2, false),
    ] {
        let request = Request {
            key: key.into(),
            action: "mute-set".into(),
            value,
        };
        let input = serde_json::to_vec(&request).unwrap();
        let mut output = Vec::new();
        listen(&input[..], &mut output, |r| {
            assert_eq!(r.key, key);
            assert_eq!(r.value, value);
            Ok(vec![])
        })
        .unwrap();
        assert_eq!(
            serde_json::from_slice::<Output>(&output).unwrap().is_ok(),
            valid
        );
    }
}
#[test]
fn endpoint_control_frames_stay_synchronized() {
    let mut input = b"bad\n".to_vec();
    for action in ["mute", "guard", "set", ""] {
        let r = Request {
            key: "Сеанс\nтест".into(),
            action: action.into(),
            value: 55,
        };
        serde_json::to_writer(&mut input, &r).unwrap();
        input.push(b'\n');
    }
    let mut output = Vec::new();
    listen(&input[..], &mut output, |r| {
        Ok(vec![Item(r.key, r.action, r.value, false)])
    })
    .unwrap();
    let data = String::from_utf8(output).unwrap();
    let replies = data
        .lines()
        .map(|s| serde_json::from_str::<Output>(s).unwrap())
        .collect::<Vec<_>>();
    assert_eq!(replies.len(), 5);
    assert!(replies[0].is_err() && replies[2].is_err());
    assert_eq!(replies[1].as_ref().unwrap()[0].1, "mute");
    assert_eq!(replies[3].as_ref().unwrap()[0].0, "Сеанс\nтест");
    assert!(replies[4].is_ok());
}
fn main() {
    match std::env::args().nth(1).as_deref() {
        Some("--listen") => unsafe {
            if CoInitializeEx(None, COINIT_MULTITHREADED).is_err() {
                std::process::exit(2);
            }
            let result = listen(std::io::stdin().lock(), std::io::stdout().lock(), |r| {
                run(r).map_err(|e| e.to_string())
            });
            CoUninitialize();
            if let Err(e) = result {
                eprintln!("Опрос звука: {e}");
            }
            return;
        },
        Some("--probe-virtual-audio") => std::process::exit(virtualbus::install::main(false)),
        Some("--install-virtual-audio") => std::process::exit(virtualbus::install::main(true)),
        _ => {}
    }
    if std::env::args().nth(1).as_deref() == Some("router") {
        unsafe {
            router::main();
        }
        return;
    }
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
unsafe fn policy_config() -> Win<Policy> {
    CoCreateInstance(
        &windows::core::GUID::from_u128(0x870af99c_171d_4f9e_af0d_e63df40c2bc9),
        None,
        CLSCTX_ALL,
    )
}

unsafe fn prefer_virtual(e: &IMMDeviceEnumerator) -> Win<()> {
    use windows::core::{Error, HSTRING, PCWSTR};
    let rows = enumerate(e, &Request::default())?;
    let [game, chat, mic] = hub::routes::virtual_endpoint_keys(&rows).ok_or_else(|| {
        Error::new(
            E_FAIL,
            "Windows не вернула однозначные Gaming, Chat и микрофон sTools.",
        )
    })?;
    let mut changes = Vec::new();
    let mut mutes = Vec::new();
    for (key, flow, roles) in [
        (game, eRender, &[eMultimedia, eConsole][..]),
        (chat, eRender, &[eCommunications][..]),
        (mic, eCapture, &[eMultimedia, eConsole, eCommunications][..]),
    ] {
        let (_, new) = key
            .split_once(':')
            .ok_or_else(|| Error::from_hresult(E_INVALIDARG))?;
        let endpoint = e.GetDevice(&HSTRING::from(new))?;
        if endpoint.GetState()? != DEVICE_STATE_ACTIVE
            || endpoint.cast::<IMMEndpoint>()?.GetDataFlow()? != flow
        {
            return Err(Error::new(E_FAIL, "Виртуальное устройство отключилось."));
        }
        let current = e.GetDefaultAudioEndpoint(flow, eMultimedia)?;
        if current
            .Activate::<IAudioEndpointVolume>(CLSCTX_ALL, None)?
            .GetMute()?
            .as_bool()
        {
            let volume = endpoint.Activate::<IAudioEndpointVolume>(CLSCTX_ALL, None)?;
            if !volume.GetMute()?.as_bool() {
                mutes.push(volume);
            }
        }
        for &role in roles {
            let old = owned(e.GetDefaultAudioEndpoint(flow, role)?.GetId()?);
            if old != new {
                changes.push(((flow, role), old, new.to_owned()));
            }
        }
    }
    let policy = policy_config()?;
    let mut muted = 0;
    let result = (|| {
        for volume in &mutes {
            volume.SetMute(true, null())?;
            muted += 1;
        }
        let set = |(flow, role), expected: &str, id: &str, restoring: bool| {
            let current = owned(e.GetDefaultAudioEndpoint(flow, role)?.GetId()?);
            if current == id {
                return Ok(());
            }
            if current != expected {
                return if restoring {
                    Ok(())
                } else {
                    Err(Error::new(
                        E_FAIL,
                        "Роль устройства изменилась в Windows. Повторите назначение.",
                    ))
                };
            }
            let value = HSTRING::from(id);
            (policy.vtable().set)(policy.as_raw(), PCWSTR(value.as_ptr()), role).ok()?;
            if owned(e.GetDefaultAudioEndpoint(flow, role)?.GetId()?) != id {
                return Err(Error::new(
                    E_FAIL,
                    "Windows не подтвердила смену устройства по умолчанию.",
                ));
            }
            Ok(())
        };
        apply_defaults(&changes, set)
    })();
    if result.is_err() {
        for volume in mutes[..muted].iter().rev() {
            if let Err(e) = volume.SetMute(false, null()) {
                eprintln!("Не удалось вернуть состояние звука: {e}");
            }
        }
    }
    result
}

fn apply_defaults<T: Copy>(
    changes: &[(T, String, String)],
    mut set: impl FnMut(T, &str, &str, bool) -> Win<()>,
) -> Win<()> {
    for (index, (role, old, next)) in changes.iter().enumerate() {
        if let Err(error) = set(*role, old, next, false) {
            let mut restored = true;
            for (role, old, attempted) in changes[..=index].iter().rev() {
                restored &= set(*role, attempted, old, true).is_ok();
            }
            return if restored {
                Err(error)
            } else {
                Err(windows::core::Error::new(
                    E_FAIL,
                    format!("Не удалось назначить каналы sTools и восстановить все прежние роли. {error}"),
                ))
            };
        }
    }
    Ok(())
}
#[test]
fn default_audio_roles_restore_after_partial_failure() {
    let changes = [
        (0, "speakers".into(), "gaming".into()),
        (1, "headset".into(), "chat".into()),
        (2, "input".into(), "microphone".into()),
    ];
    let mut roles = [String::from("speakers"), "headset".into(), "input".into()];
    let result = apply_defaults(&changes, |role, expected, name, _| {
        assert_eq!(roles[role], expected);
        roles[role] = name.into();
        if name == "chat" {
            Err(windows::core::Error::from_hresult(E_FAIL))
        } else {
            Ok(())
        }
    });
    assert!(result.is_err());
    assert_eq!(roles, ["speakers", "headset", "input"]);
    apply_defaults(&changes, |role, expected, name, _| {
        assert_eq!(roles[role], expected);
        roles[role] = name.into();
        Ok(())
    })
    .unwrap();
    assert_eq!(roles, ["gaming", "chat", "microphone"]);
}

unsafe fn select(e: &IMMDeviceEnumerator, key: &str, calls: bool) -> Win<()> {
    use windows::core::{Error, HSTRING};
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
    let policy = policy_config()?;
    let roles = if calls { &[eCommunications][..] } else if flow == eCapture {
        &[eMultimedia, eConsole, eCommunications][..]
    } else { &[eMultimedia, eConsole][..] };
    let changes = roles.iter().map(|&role| {
        let old = owned(e.GetDefaultAudioEndpoint(flow, role)?.GetId()?);
        Ok((role, old, id.to_owned()))
    }).collect::<Win<Vec<_>>>()?;
    apply_defaults(&changes, |role, expected, target, restoring| {
        let current = owned(e.GetDefaultAudioEndpoint(flow, role)?.GetId()?);
        if current == target || restoring && current != expected {
            return Ok(());
        }
        if current != expected {
            return Err(Error::new(E_FAIL, "Устройство по умолчанию изменилось в Windows."));
        }
        let target = HSTRING::from(target);
        (policy.vtable().set)(policy.as_raw(), windows::core::PCWSTR(target.as_ptr()), role).ok()?;
        if owned(e.GetDefaultAudioEndpoint(flow, role)?.GetId()?) != target.to_string_lossy() {
            return Err(Error::new(E_FAIL, "Windows не подтвердила выбор звукового устройства."));
        }
        Ok(())
    })?;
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
