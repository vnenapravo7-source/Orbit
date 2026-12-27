use super::*;
use windows::{
    core::HSTRING,
    Win32::{
        Media::Audio::{
            Endpoints::IAudioMeterInformation, IMMDeviceEnumerator, MMDeviceEnumerator,
        },
        System::Com::*,
    },
};

// Owned by the winit thread. Release endpoint interfaces when leaving the hub.
#[derive(Default)]
pub struct Peaks {
    meters: HashMap<String, IAudioMeterInformation>,
    retry: u8,
    initialized: bool,
}
impl Peaks {
    fn finish(&mut self) {
        if self.initialized {
            unsafe { CoUninitialize() };
            self.initialized = false;
        }
    }
    pub fn tick(&mut self, ui: &Hub) {
        if ui.get_page() != "audio" || ui.get_mixer() || !ui.window().is_visible() {
            self.meters.clear();
            self.retry = 0;
            self.finish();
            return;
        }
        if !self.initialized {
            self.initialized = unsafe { CoInitializeEx(None, COINIT_APARTMENTTHREADED).is_ok() };
        }
        let devices = ui.get_devices();
        self.meters
            .retain(|k, _| devices.iter().any(|d| d.key == k.as_str()));
        if self.retry == 0 {
            self.retry = 20;
            unsafe {
                if let Ok(e) = CoCreateInstance::<_, IMMDeviceEnumerator>(
                    &MMDeviceEnumerator,
                    None,
                    CLSCTX_ALL,
                ) {
                    for d in devices.iter().filter(|d| !d.session) {
                        if self.meters.contains_key(d.key.as_str()) {
                            continue;
                        }
                        let Some((_, id)) = d.key.split_once(':') else {
                            continue;
                        };
                        if let Ok(m) = e.GetDevice(&HSTRING::from(id)).and_then(|dev| {
                            dev.Activate::<IAudioMeterInformation>(CLSCTX_ALL, None)
                        }) {
                            self.meters.insert(d.key.to_string(), m);
                        }
                    }
                }
            }
        }
        self.retry -= 1;
        let peaks: Vec<_> = devices
            .iter()
            .map(|d| {
                let Some(m) = self.meters.get(d.key.as_str()) else {
                    return -1;
                };
                match unsafe { m.GetPeakValue() } {
                    Ok(v) => (v.clamp(0., 1.).sqrt() * 100.).round() as i32,
                    Err(_) => {
                        self.meters.remove(d.key.as_str());
                        -1
                    }
                }
            })
            .collect();
        if !ui.get_peaks().iter().eq(peaks.iter().copied()) {
            ui.set_peaks(Rc::new(VecModel::from(peaks)).into());
        }
    }
}
impl Drop for Peaks {
    fn drop(&mut self) {
        self.meters.clear();
        self.finish();
    }
}
