//! Only an active isochronous transfer starts a physical endpoint.
//! WASAPI objects and filter state stay on their owning MTA thread.
use super::*;
use crate::virtualbus::wire::Audio;
use hub::routes::{virtual_id, Settings};
use std::sync::{Arc, Mutex};
use windows::Win32::Media::{timeBeginPeriod, timeEndPeriod};

#[derive(Debug, Clone, Default, PartialEq)]
pub struct Route {
    pub target: String,
    mic: bool,
    bus: usize,
    ceiling: u8,
    stages: [Profile; 3],
}
impl Route {
    pub fn from(settings: &Settings, items: &[Item], index: usize, target: &str) -> Self {
        let mic = index == 2;
        let endpoint = items
            .iter()
            .find(|it| {
                it.0.starts_with(if mic { "in:" } else { "out:" })
                    && virtual_id(&it.1) == Some(index)
            })
            .and_then(|it| settings.profiles.get(&it.0));
        let hardware = settings.profiles.get(target).cloned().unwrap_or_default();
        let stages = if mic {
            // Run voice preprocessing once. Bypassing the hardware EQ must not
            // bypass the virtual microphone, nor should a disabled virtual
            // profile turn off or change a physical microphone's noise gate.
            let mut first = hardware;
            let mut second = endpoint.cloned().unwrap_or_default();
            let voice = endpoint.filter(|p| !p.bypass);
            let active = (!first.bypass).then_some(&first);
            let pre = Profile {
                denoise: voice.or(active).map_or(0, |p| p.denoise),
                gate: voice
                    .filter(|p| p.gate > 0)
                    .or(active)
                    .map_or(0, |p| p.gate),
                ..Default::default()
            };
            first.denoise = 0;
            second.denoise = 0;
            first.gate = 0;
            second.gate = 0;
            [pre, first, second]
        } else {
            [Profile::default(), endpoint.cloned().unwrap_or_default(), hardware]
        };
        Self {
            mic,
            bus: index,
            ceiling: if mic {
                100
            } else {
                settings.ceiling.unwrap_or(100).clamp(5, 100)
            },
            target: target.to_owned(),
            stages,
        }
    }
}
enum Port {
    Source(Client, IAudioCaptureClient),
    Sink(mixer::Output),
}
struct Link {
    port: Port,
    bus: usize,
    ceiling: u8,
    precise_clock: bool,
    input: VecDeque<[f32; 2]>,
    output: VecDeque<[f32; 2]>,
    filters: [Processor; 3],
}
impl Drop for Link {
    fn drop(&mut self) {
        if self.precise_clock {
            unsafe {
                timeEndPeriod(1);
            }
        }
    }
}
fn pack(queue: &mut VecDeque<[f32; 2]>, pcm: &mut [u8]) {
    let count = queue.len().min(pcm.len() / 4);
    for (out, samples) in pcm.chunks_exact_mut(4).zip(queue.drain(..count)) {
        for (pair, v) in out.chunks_exact_mut(2).zip(samples) {
            let quant = (v * 32768.).round() as i16;
            pair.copy_from_slice(&quant.to_le_bytes());
        }
    }
}
fn unpack(queue: &mut VecDeque<[f32; 2]>, pcm: &[u8]) {
    queue.extend(pcm.chunks_exact(4).map(|p| {
        [
            i16::from_le_bytes([p[0], p[1]]) as f32 / 32768.,
            i16::from_le_bytes([p[2], p[3]]) as f32 / 32768.,
        ]
    }));
}
fn cap_size(queue: &mut VecDeque<[f32; 2]>) {
    if queue.len() > BLOCK * 8 {
        queue.drain(..queue.len() - BLOCK * 2);
    }
}
impl Link {
    unsafe fn open(route: &Route, outputs: &mixer::Outputs) -> Result<Self> {
        let port = if route.mic {
            let e: IMMDeviceEnumerator = CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL)?;
            let d = device(&e, &route.target, eCapture)?;
            if route.target.is_empty()
                || identity::label(&e, &d).map_or(true, |s| virtual_id(&s).is_some())
            {
                return Err("Для маршрута нужен физический микрофон".into());
            }
            let source = open(&d)?;
            let capture_client: IAudioCaptureClient = source.0.GetService()?;
            source.0.Start()?;
            Port::Source(source, capture_client)
        } else {
            Port::Sink(outputs.connect(&route.target)?)
        };
        let filters =
            std::array::from_fn(|i| Processor::new(&route.stages[i], i == 0 && route.mic));
        Ok(Self {
            port,
            bus: route.bus,
            ceiling: route.ceiling,
            input: VecDeque::with_capacity(BLOCK * 10),
            output: VecDeque::with_capacity(if route.mic { BLOCK * 10 } else { 0 }),
            filters,
            precise_clock: timeBeginPeriod(1) == 0,
        })
    }
    unsafe fn finish(&mut self) -> Result<()> {
        if !matches!(self.port, Port::Sink(_)) {
            return Ok(());
        }
        // A USB transfer can end between two 10 ms processing blocks.
        // Pad the final block with silence and drain it before Stop().
        if !self.input.is_empty() {
            self.input.resize(BLOCK, [0.; 2]);
        }
        self.transfer(&[], &mut [])
    }
    unsafe fn transfer(&mut self, src: &[u8], dst: &mut [u8]) -> Result<()> {
        match &self.port {
            Port::Source(_keep_alive, reader) => capture(reader, &mut self.input)?,
            Port::Sink(_) => unpack(&mut self.input, src),
        }
        while self.input.len() >= BLOCK {
            let mut data = std::array::from_fn(|_| self.input.pop_front().unwrap());
            if let Port::Sink(speaker) = &self.port {
                for filter in &mut self.filters {
                    filter.process_float(&mut data);
                }
                speaker.submit(self.bus, self.ceiling, data)?;
            } else {
                for filter in &mut self.filters {
                    filter.process(&mut data);
                }
                self.output.extend(data);
            }
        }
        if matches!(self.port, Port::Source(..)) {
            pack(&mut self.output, dst);
            cap_size(&mut self.output);
        }
        Ok(())
    }
}
pub struct Bridge {
    outputs: mixer::Outputs,
    link: Option<Link>,
    route: Route,
    rx: mpsc::Receiver<Route>,
    retry: Instant,
    error: Arc<Mutex<String>>,
    ready_target: Arc<Mutex<Option<String>>>,
}
impl Bridge {
    pub fn new(
        rx: mpsc::Receiver<Route>,
        error: Arc<Mutex<String>>,
        ready_target: Arc<Mutex<Option<String>>>,
        outputs: mixer::Outputs,
    ) -> Self {
        Self {
            outputs,
            link: None,
            route: Route::default(),
            rx,
            retry: Instant::now(),
            error,
            ready_target,
        }
    }
    fn update_route(&mut self) {
        if let Some(update) = self.rx.try_iter().last() {
            if self.route.target != update.target {
                self.link = None;
                self.retry = Instant::now();
                self.error.lock().unwrap().clear();
                *self.ready_target.lock().unwrap() = None;
            } else if let Some(link) = self.link.as_mut() {
                link.ceiling = update.ceiling;
                for (i, p) in update.stages.iter().enumerate() {
                    if *p != self.route.stages[i] {
                        link.filters[i].update(p);
                    }
                }
            }
            self.route = update;
        }
    }

    fn failed(&mut self, error: impl std::fmt::Display) {
        self.link = None;
        self.retry = Instant::now() + Duration::from_secs(2);
        *self.ready_target.lock().unwrap() = None;
        *self.error.lock().unwrap() = format!("Проверьте доступ к аудиоустройству ({error})");
    }

    fn confirm_target(&self) {
        self.error.lock().unwrap().clear();
        *self.ready_target.lock().unwrap() = Some(self.route.target.clone());
    }

    fn probe(&mut self) {
        if self.route.target.is_empty() || self.retry > Instant::now() ||
            self.ready_target.lock().unwrap().is_some() {
            return;
        }
        let result = unsafe {
            (|| -> Result<()> {
                let enumerator: IMMDeviceEnumerator = CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL)?;
                let flow = if self.route.mic { eCapture } else { eRender };
                let endpoint = device(&enumerator, &self.route.target, flow)?;
                if identity::label(&enumerator, &endpoint).map_or(true, |s| virtual_id(&s).is_some()) {
                    return Err("Для маршрута нужно физическое аудиоустройство".into());
                }
                let client = open(&endpoint)?;
                if self.route.mic {
                    let _: IAudioCaptureClient = client.0.GetService()?;
                } else {
                    let _: IAudioRenderClient = client.0.GetService()?;
                }
                Ok(())
            })()
        };
        match result {
            Ok(()) => self.confirm_target(),
            Err(error) => self.failed(error),
        }
    }

    fn transfer(&mut self, src: &[u8], dst: &mut [u8]) {
        self.update_route();
        if self.route.target.is_empty() || self.retry > Instant::now() {
            return;
        }
        let opening = self.link.is_none();
        let result = unsafe {
            (|| -> Result<()> {
                if self.link.is_none() {
                    self.link = Some(Link::open(&self.route, &self.outputs)?);
                }
                self.link.as_mut().unwrap().transfer(src, dst)
            })()
        };
        match result {
            Ok(()) if opening => self.confirm_target(),
            Ok(()) => {}
            Err(error) => self.failed(error),
        }
    }
}
impl Audio for Bridge {
    fn playback(&mut self, pcm: &[u8]) {
        self.transfer(pcm, &mut []);
    }
    fn capture(&mut self, pcm: &mut [u8]) {
        self.transfer(&[], pcm);
    }
    fn idle(&mut self) {
        if let Some(mut link) = self.link.take() {
            if let Err(e) = unsafe { link.finish() } {
                self.failed(e);
            }
        }
        self.update_route();
        self.probe();
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn pcm_round_trip_and_silence() {
        let mut q = VecDeque::new();
        let input = [0, 128, 255, 127, 7, 0, 1, 128];
        unpack(&mut q, &input);
        let mut out = [0u8; 12];
        pack(&mut q, &mut out);
        assert_eq!(&out[..8], input);
        assert_eq!(&out[8..], [0; 4]);
        assert!(q.is_empty());
        q.resize(48000, [1.; 2]);
        cap_size(&mut q);
        assert_eq!(q.len(), 2 * BLOCK);
    }
    #[test]
    fn bypass_respects_independent_microphone_processing() {
        let items = [Item(
            "in:v".into(),
            "Microphone (sTools Microphone)".into(),
            100,
            false,
        )];
        for (physical_off, virtual_off, expected) in [
            (true, true, (0, 0)),
            (true, false, (77, 31)),
            (false, true, (15, 13)),
            (false, false, (77, 31)),
        ] {
            let mut s = Settings::default();
            s.profiles.insert(
                "in:h".into(),
                Profile {
                    bypass: physical_off,
                    denoise: 15,
                    gate: 13,
                    preamp: 1,
                    ..Default::default()
                },
            );
            s.profiles.insert(
                "in:v".into(),
                Profile {
                    bypass: virtual_off,
                    denoise: 77,
                    gate: 31,
                    preamp: 2,
                    ..Default::default()
                },
            );
            let r = Route::from(&s, &items, 2, "in:h");
            let [pre, physical, virtual_in] = r.stages;
            assert_eq!((pre.denoise, pre.gate), expected);
            assert!(!pre.bypass);
            assert_eq!(
                (physical.bypass, virtual_in.bypass),
                (physical_off, virtual_off)
            );
            assert_eq!((physical.preamp, virtual_in.preamp), (1, 2));
            assert_eq!(
                physical.denoise + physical.gate + virtual_in.denoise + virtual_in.gate,
                0
            );
        }
    }
    #[test]
    fn playback_uses_only_the_channel_and_device_eq() {
        let mut s = Settings::default();
        for key in ["global", "out:key", "out:v"] {
            s.profiles.insert(
                key.into(),
                Profile {
                    preamp: -6,
                    ..Default::default()
                },
            );
        }
        let items = [Item(
            "out:v".into(),
            "Speakers (sTools Chat)".into(),
            100,
            false,
        )];
        let r = Route::from(&s, &items, 1, "out:key");
        let mut test = [[0.5; 2]; BLOCK];
        for p in &r.stages {
            Processor::new(p, false).process(&mut test);
        }
        assert!((test[BLOCK - 1][1] - 0.12559).abs() < 0.0001);
        let mic = Route::from(&s, &items, 2, "in:key");
        assert!(mic.stages.iter().all(|p| p.preamp == 0));
    }
}
