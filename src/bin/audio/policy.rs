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
fn packed(id: &str) -> HSTRING {
    if id.is_empty() {
        HSTRING::new()
    } else {
        format!(r"\\?\SWD#MMDEVAPI#{id}#{{e6327cad-dcec-4949-ae8a-991e976a79d2}}").into()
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
    unsafe fn read(&self, pid: u32, role: ERole) -> Win<HSTRING> {
        let (p, v) = self.parts();
        let mut h = HSTRING::new();
        let hr = (v.get)(p, pid, eRender, role, &mut h);
        if hr != ERROR_NOT_FOUND.to_hresult() && hr != ERROR_FILE_NOT_FOUND.to_hresult() {
            hr.ok()?;
        }
        Ok(h)
    }
    unsafe fn write(&self, pid: u32, role: ERole, h: &HSTRING) -> Win<()> {
        let (p, v) = self.parts();
        // Borrow the WinRT string for the duration of this synchronous call.
        (v.set)(p, pid, eRender, role, std::mem::transmute_copy(h)).ok()
    }
    unsafe fn roles(&self, pid: u32) -> Win<[HSTRING; 3]> {
        Ok([
            self.read(pid, eConsole)?,
            self.read(pid, eMultimedia)?,
            self.read(pid, eCommunications)?,
        ])
    }
    unsafe fn assign(&self, pid: u32, before: &[HSTRING; 3], dest: &[HSTRING; 3]) -> Win<()> {
        let roles = [eConsole, eMultimedia, eCommunications];
        for i in 0..roles.len() {
            if before[i] == dest[i] {
                continue;
            }
            if let Err(e) = self.write(pid, roles[i], &dest[i]) {
                for j in (0..i).rev() {
                    if before[j] != dest[j] {
                        let _ = self.write(pid, roles[j], &before[j]);
                    }
                }
                return Err(e);
            }
        }
        Ok(())
    }
}
struct Saved {
    before: [HSTRING; 3],
    last: HSTRING,
    pid: u32,
}
#[derive(Default)]
pub(super) struct Mapper {
    api: Option<Api>,
    saved: HashMap<String, Saved>,
}
impl Mapper {
    pub(super) unsafe fn apply(
        &mut self,
        apps: &HashMap<String, u32>,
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
        keys.extend(self.saved.keys().cloned());
        for app in keys {
            let pid = apps
                .get(&app)
                .copied()
                .or_else(|| self.saved.get(&app).map(|s| s.pid));
            let Some(pid) = pid else { continue };
            // Revalidate the identity after enumeration. A PID may have been reused.
            if pid == 0 || pid == std::process::id() || process_name(pid).to_lowercase() != app {
                continue;
            }
            let result = (|| -> Win<()> {
                if let Some(dest) = targets.get(&app) {
                    let next = packed(dest);
                    if self
                        .saved
                        .get(&app)
                        .is_some_and(|s| s.last == next && s.pid == pid)
                    {
                        return Ok(());
                    }
                    let before = api.roles(pid)?;
                    api.assign(pid, &before, &std::array::from_fn(|_| next.clone()))?;
                    self.saved
                        .entry(app.clone())
                        .and_modify(|s| {
                            s.pid = pid;
                            s.last = next.clone();
                        })
                        .or_insert(Saved {
                            before,
                            last: next,
                            pid,
                        });
                } else if let Some(saved) = self.saved.get(&app) {
                    let before = api.roles(pid)?;
                    // Do not undo a change the user made in the Windows mixer.
                    let original = std::array::from_fn(|i| {
                        if before[i] == saved.last {
                            saved.before[i].clone()
                        } else {
                            before[i].clone()
                        }
                    });
                    api.assign(pid, &before, &original)?;
                    self.saved.remove(&app);
                }
                Ok(())
            })();
            if let Err(e) = result {
                problem = Some(format!("{app} · Windows не изменила выход ({e})."));
            }
        }
        problem.map_or(Ok(()), Err)
    }
}
#[test]
fn format_endpoint_id() {
    assert!(packed("").is_empty());
    assert_eq!(
        packed("{0.0.0.0}.{id}").to_string_lossy(),
        r"\\?\SWD#MMDEVAPI#{0.0.0.0}.{id}#{e6327cad-dcec-4949-ae8a-991e976a79d2}"
    );
}
