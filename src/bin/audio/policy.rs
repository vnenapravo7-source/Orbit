//! Windows' per-application endpoint policy. Windows exposes this through
//! Windows.Media.Internal.AudioPolicyConfig, the same versioned ABI used by
//! EarTrumpet. If unavailable, keep the current route and report the error.
use super::*;
use std::ffi::c_void;
use windows::{
    core::{IInspectable_Vtbl, HRESULT, HSTRING},
    Win32::System::WinRT::RoGetActivationFactory,
};
#[repr(C)]
pub struct PolicyVtbl {
    base: IInspectable_Vtbl,
    // These are the unrelated context, volume, ringer and preferred chat APIs.
    before_endpoint: [usize; 19],
    set: unsafe extern "system" fn(*mut c_void, u32, EDataFlow, ERole, *mut c_void) -> HRESULT,
    get: unsafe extern "system" fn(*mut c_void, u32, EDataFlow, ERole, *mut HSTRING) -> HRESULT,
}
windows::core::imp::define_interface!(Policy21, PolicyVtbl, 0xab3d4648_e242_459f_b02f_541c70306324);
windows::core::imp::define_interface!(
    LegacyPolicy,
    PolicyVtbl,
    0x2a59116d_6c4f_45e0_a74f_707e3fef9258
);
fn packed(id: &str, flow: EDataFlow) -> HSTRING {
    if id.is_empty() {
        HSTRING::new()
    } else {
        let category = if flow == eCapture { "2eef81be-33fa-4800-9670-1cd474972c3f" } else { "e6327cad-dcec-4949-ae8a-991e976a79d2" };
        format!(r"\\?\SWD#MMDEVAPI#{id}#{{{category}}}").into()
    }
}
enum Api {
    Current(Policy21),
    Legacy(LegacyPolicy),
}
impl Api {
    unsafe fn open() -> Win<Self> {
        let class = HSTRING::from("Windows.Media.Internal.AudioPolicyConfig");
        RoGetActivationFactory(&class)
            .map(Self::Current)
            .or_else(|_| RoGetActivationFactory(&class).map(Self::Legacy))
    }
    fn parts(&self) -> (*mut c_void, &PolicyVtbl) {
        match self {
            Self::Current(p) => (p.as_raw(), p.vtable()),
            Self::Legacy(p) => (p.as_raw(), p.vtable()),
        }
    }
    unsafe fn read(&self, pid: u32, flow: EDataFlow, role: ERole) -> Win<HSTRING> {
        let (p, v) = self.parts();
        let mut h = HSTRING::new();
        let hr = (v.get)(p, pid, flow, role, &mut h);
        if hr != ERROR_NOT_FOUND.to_hresult() && hr != ERROR_FILE_NOT_FOUND.to_hresult() {
            hr.ok()?;
        }
        Ok(h)
    }
    unsafe fn write(&self, pid: u32, flow: EDataFlow, role: ERole, h: &HSTRING) -> Win<()> {
        let (p, v) = self.parts();
        // Borrow the WinRT string for the duration of this synchronous call.
        (v.set)(p, pid, flow, role, std::mem::transmute_copy(h)).ok()
    }
    unsafe fn roles(&self, pid: u32, flow: EDataFlow) -> Win<[HSTRING; 3]> {
        Ok([
            self.read(pid, flow, eConsole)?,
            self.read(pid, flow, eMultimedia)?,
            self.read(pid, flow, eCommunications)?,
        ])
    }
    unsafe fn assign(&self, pid: u32, flow: EDataFlow, before: &[HSTRING; 3], dest: &[HSTRING; 3]) -> Win<()> {
        let roles = [eConsole, eMultimedia, eCommunications];
        for i in 0..roles.len() {
            if before[i] == dest[i] {
                continue;
            }
            if let Err(e) = self.write(pid, flow, roles[i], &dest[i]) {
                for j in (0..i).rev() {
                    if before[j] != dest[j] {
                        let _ = self.write(pid, flow, roles[j], &before[j]);
                    }
                }
                return Err(e);
            }
        }
        Ok(())
    }
}
pub(super) type Apps = HashMap<String, std::collections::BTreeSet<u32>>;
struct Saved {
    app: String,
    before: [HSTRING; 3],
    last: HSTRING,
    pids: std::collections::BTreeSet<u32>,
}
// Windows stores role preferences by application identity. Keep the
// original per executable *path* in memory even if several processes share
// that preference. Only the EXE name is persisted in the user's rules.
fn group(
    app: &str,
    candidates: impl IntoIterator<Item = u32>,
    mut lookup: impl FnMut(u32) -> Option<String>,
) -> Apps {
    let mut groups = Apps::default();
    for pid in candidates {
        if pid == 0 || pid == std::process::id() {
            continue;
        }
        let Some(path) = lookup(pid).map(|p| p.to_lowercase()) else {
            continue;
        };
        if path.rsplit('\\').next() == Some(app) {
            groups.entry(path).or_default().insert(pid);
        }
    }
    groups
}
fn restore(current: &[HSTRING; 3], saved: &Saved) -> [HSTRING; 3] {
    std::array::from_fn(|i| {
        if current[i] == saved.last {
            saved.before[i].clone()
        } else {
            current[i].clone()
        }
    })
}
pub(super) struct Mapper {
    flow: EDataFlow,
    api: Option<Api>,
    saved: HashMap<String, Saved>,
}
impl Mapper {
    pub(super) fn new(flow: EDataFlow) -> Self {
        Self { flow, api: None, saved: HashMap::new() }
    }

    pub(super) unsafe fn apply(
        &mut self,
        apps: &Apps,
        targets: &HashMap<String, String>,
    ) -> Result<(), String> {
        if self.saved.is_empty() && targets.is_empty() {
            return Ok(());
        }
        if self.api.is_none() {
            self.api = Some(Api::open().map_err(|e| {
                format!("Windows не предоставила управление звуком приложений ({e}).")
            })?);
        }
        let api = self.api.as_ref().unwrap();
        let mut problem = None;
        let mut keys: HashSet<_> = targets.keys().cloned().collect();
        let mut seen = Apps::default();
        for v in self.saved.values() {
            keys.insert(v.app.clone());
            seen.entry(v.app.clone()).or_default().extend(&v.pids);
        }
        for app in keys {
            let mut candidates = seen.remove(&app).unwrap_or_default();
            if let Some(active) = apps.get(&app) {
                candidates.extend(active);
            }
            let next = targets.get(&app).map(|dest| packed(dest, self.flow));
            for (image, pids) in group(&app, candidates, |pid| process_path(pid)) {
                if let Some(saved) = self.saved.get_mut(&image) {
                    saved.pids.retain(|pid| pids.contains(pid));
                }
                let mut success = true;
                for pid in pids {
                    if self
                        .saved
                        .get(&image)
                        .is_some_and(|s| Some(&s.last) == next.as_ref() && s.pids.contains(&pid))
                    {
                        continue;
                    }
                    // Revalidate after the enumeration and before a policy change.
                    if process_path(pid).is_none_or(|p| p.to_lowercase() != image) {
                        continue;
                    }
                    let result = (|| -> Win<()> {
                        if let Some(dest) = &next {
                            let before = api.roles(pid, self.flow)?;
                            api.assign(pid, self.flow, &before, &std::array::from_fn(|_| dest.clone()))?;
                            let saved = self.saved.entry(image.clone()).or_insert_with(|| Saved {
                                app: app.clone(),
                                before,
                                last: dest.clone(),
                                pids: Default::default(),
                            });
                            if saved.last != *dest {
                                saved.pids.clear();
                                saved.last = dest.clone();
                            }
                            saved.pids.insert(pid);
                        } else if let Some(saved) = self.saved.get(&image) {
                            let before = api.roles(pid, self.flow)?;
                            api.assign(pid, self.flow, &before, &restore(&before, saved))?;
                        }
                        Ok(())
                    })();
                    if let Err(e) = result {
                        success = false;
                        problem = Some(format!("{app} · Windows не изменила устройство ({e})."));
                    }
                }
                if next.is_none() && success {
                    self.saved.remove(&image);
                }
            }
        }
        problem.map_or(Ok(()), Err)
    }
}
#[test]
fn route_instances_and_preserve_windows_edits() {
    let groups = group("call.exe", [0, 1, 2, 3, 4, 5], |id| match id {
        1 | 2 => Some(r"C:\App\Call.exe".to_owned()),
        3 => Some(r"D:\Tools\call.exe".to_owned()),
        4 => Some(r"C:\app\other.exe".to_owned()),
        _ => None,
    });
    assert_eq!(groups.len(), 2);
    assert_eq!(groups[r"c:\app\call.exe"], [1, 2].into_iter().collect());
    let saved = Saved {
        app: "call.exe".into(),
        before: ["a", "b", "c"].map(HSTRING::from),
        last: "game".into(),
        pids: Default::default(),
    };
    assert_eq!(
        restore(&["game", "manual", "game"].map(HSTRING::from), &saved),
        ["a", "manual", "c"].map(HSTRING::from)
    );
}
#[test]
fn format_endpoint_id() {
    assert!(packed("", eRender).is_empty());
    assert_eq!(
        packed("{0.0.0.0}.{id}", eRender).to_string_lossy(),
        r"\\?\SWD#MMDEVAPI#{0.0.0.0}.{id}#{e6327cad-dcec-4949-ae8a-991e976a79d2}"
    );
}
