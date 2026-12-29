//! One WASAPI render client per active physical output. Gaming and Chat have
//! independent filters but share the output clock and the final peak ceiling.
use super::*;
use hub::routes::virtual_id;
use std::sync::{Arc, Mutex, Weak};
use std::thread::JoinHandle;

type Block = [[f32; 2]; BLOCK];
const QUANTUM: Duration = Duration::from_millis(10);
const BUFFER: usize = 6;

struct Limiter {
    gain: f32,
    hold: usize,
}
impl Default for Limiter {
    fn default() -> Self {
        Self { gain: 1., hold: 0 }
    }
}
impl Limiter {
    fn process(&mut self, data: &mut Block, ceiling: u8) {
        let cap = ceiling.clamp(5, 100) as f32 * 0.01;
        // Look ahead inside the existing 10 ms quantum, without adding a
        // further delay. A first-sample transient still cannot cross the cap.
        let mut target = [1f32; BLOCK];
        let mut next = 1f32;
        for (frame, goal) in data.iter_mut().zip(target.iter_mut()).rev() {
            for s in &mut *frame {
                if !s.is_finite() {
                    *s = 0.;
                }
            }
            let peak = frame[0].abs().max(frame[1].abs());
            let required = if peak > cap { cap / peak } else { 1. };
            *goal = required.min(next + 1. / 144.);
            next = *goal;
        }
        for (frame, goal) in data.iter_mut().zip(target) {
            if goal < self.gain {
                self.gain = goal;
                self.hold = BLOCK * 2;
            } else if self.hold != 0 {
                self.hold -= 1;
            } else {
                // 180 ms release, linked channels keep the stereo image.
                self.gain = (self.gain + (1. - self.gain) / 8640.).min(goal);
                if self.gain > 0.9995 && goal == 1. {
                    self.gain = 1.;
                }
            }
            for sample in frame {
                *sample = (*sample * self.gain).clamp(-cap, cap);
            }
        }
    }
}

struct Chunk {
    bus: usize,
    ceiling: u8,
    frames: Block,
}
struct Mix {
    pending: [VecDeque<Chunk>; 2],
    ceiling: u8,
    limiter: Limiter,
}
impl Default for Mix {
    fn default() -> Self {
        Self {
            pending: std::array::from_fn(|_| VecDeque::with_capacity(BUFFER)),
            ceiling: 100,
            limiter: Limiter::default(),
        }
    }
}
impl Mix {
    fn push(&mut self, chunk: Chunk) {
        self.ceiling = chunk.ceiling;
        let queue = &mut self.pending[chunk.bus];
        if queue.len() == BUFFER {
            queue.pop_front();
        }
        queue.push_back(chunk);
    }
    fn empty(&self) -> bool {
        self.pending.iter().all(VecDeque::is_empty)
    }
    fn render(&mut self) -> Option<Block> {
        // The two USB lanes receive a limit change independently. A late
        // packet with the previous, higher limit must not raise the cap of
        // a queued block. Apply a newly lowered limit immediately as well.
        let (mut mix, ceiling) = match (self.pending[0].pop_front(), self.pending[1].pop_front()) {
            (None, None) => return None,
            (Some(one), None) | (None, Some(one)) => (one.frames, one.ceiling),
            (Some(mut a), Some(b)) => {
                for (left, right) in a
                    .frames
                    .iter_mut()
                    .flatten()
                    .zip(b.frames.into_iter().flatten())
                {
                    *left += right;
                }
                (a.frames, a.ceiling.min(b.ceiling))
            }
        };
        self.limiter.process(&mut mix, self.ceiling.min(ceiling));
        Some(mix)
    }
}

struct Endpoint {
    // Audio is queued independently per bus. This channel only wakes the
    // output thread, so a late device cannot stall both USB/IP streams.
    wake: Option<mpsc::SyncSender<()>>,
    pending: Arc<Mutex<Mix>>,
    worker: Option<JoinHandle<()>>,
    error: Arc<Mutex<String>>,
}
impl Drop for Endpoint {
    fn drop(&mut self) {
        // Only the last producer shuts down this endpoint. All COM objects
        // are released on the render thread before it exits.
        self.wake.take();
        if self.worker.take().is_some_and(|job| job.join().is_err()) {
            eprintln!("Не удалось завершить поток воспроизведения");
        }
    }
}
impl Endpoint {
    fn start(key: String) -> Result<Self> {
        let (wake, rx) = mpsc::sync_channel(1);
        let pending = Arc::new(Mutex::new(Mix::default()));
        let mix = pending.clone();
        let error = Arc::new(Mutex::new(String::new()));
        let problem = error.clone();
        let worker = std::thread::Builder::new()
            .name("stools-render".into())
            .spawn(move || {
                let result = (|| -> Result<()> {
                    unsafe {
                        CoInitializeEx(None, COINIT_MULTITHREADED).ok()?;
                        let res = play(&key, &rx, &mix);
                        CoUninitialize();
                        res
                    }
                })();
                if let Err(e) = result {
                    *problem.lock().unwrap() = e.to_string();
                }
            })?;
        Ok(Self {
            wake: Some(wake),
            pending,
            worker: Some(worker),
            error,
        })
    }
}
unsafe fn play(key: &str, rx: &mpsc::Receiver<()>, mix: &Mutex<Mix>) -> Result<()> {
    let enumerator: IMMDeviceEnumerator = CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL)?;
    let target = device(&enumerator, key, eRender)?;
    if key.is_empty()
        || identity::label(&enumerator, &target).map_or(true, |s| virtual_id(&s).is_some())
    {
        return Err("Для маршрута нужен физический выход".into());
    }
    let speaker = Playback::new(&target)?;
    let mut queue = VecDeque::with_capacity(BLOCK * 10);
    let mut ending = None;
    // The USB/IP source submits 480 frames every 10 ms. Refill on the
    // physical device's clock so a late second lane cannot double the speed.
    queue.resize(BLOCK * 2, [0.; 2]);
    loop {
        let now = Instant::now();
        if ending.is_some_and(|end| now >= end) {
            break;
        }
        speaker.pump(&mut queue)?;
        let padding = speaker.client.0.GetCurrentPadding()? as usize;
        if queue.is_empty() && padding <= BLOCK {
            // The producer lock never covers a WASAPI call or a wait.
            let block = mix.lock().map_err(|_| "Микшер остановлен")?.render();
            if let Some(data) = block {
                queue.extend(data);
                speaker.pump(&mut queue)?;
            } else if ending.is_some() && padding == 0 {
                break;
            }
        }
        if ending.is_some() {
            std::thread::sleep(Duration::from_millis(2));
            continue;
        }
        let wait = if queue.is_empty() && mix.lock().map_err(|_| "Микшер остановлен")?.empty()
        {
            QUANTUM
        } else {
            Duration::from_millis(2)
        };
        match rx.recv_timeout(wait) {
            Ok(()) => (),
            Err(mpsc::RecvTimeoutError::Disconnected) => {
                ending = Some(Instant::now() + Duration::from_millis(105))
            }
            Err(mpsc::RecvTimeoutError::Timeout) => (),
        }
    }
    Ok(())
}

pub struct Output(Arc<Endpoint>);
impl Output {
    pub fn submit(&self, bus: usize, ceiling: u8, frames: Block) -> Result<()> {
        if bus >= 2 {
            return Err("Вход не подключается к микшеру выходов".into());
        }
        self.0
            .pending
            .lock()
            .map_err(|_| "Микшер остановлен")?
            .push(Chunk {
                bus,
                ceiling,
                frames,
            });
        match self.0.wake.as_ref().unwrap().try_send(()) {
            // A wakeup is already pending. Reconnecting on a burst would
            // silence both lanes for the two-second device retry interval.
            Ok(()) | Err(mpsc::TrySendError::Full(())) => Ok(()),
            Err(mpsc::TrySendError::Disconnected(_)) => {
                let reason = self.0.error.lock().unwrap().clone();
                Err(if reason.is_empty() {
                    "Остановлен выход звука".into()
                } else {
                    reason.into()
                })
            }
        }
    }
}
#[derive(Default, Clone)]
pub struct Outputs(Arc<Mutex<HashMap<String, Weak<Endpoint>>>>);
impl Outputs {
    pub fn connect(&self, key: &str) -> Result<Output> {
        let mut pool = self.0.lock().unwrap();
        pool.retain(|_, v| v.strong_count() > 0);
        if let Some(e) = pool.get(key).and_then(Weak::upgrade) {
            if e.worker.as_ref().is_some_and(|w| !w.is_finished()) {
                return Ok(Output(e));
            }
        }
        let endpoint = Arc::new(Endpoint::start(key.to_owned())?);
        pool.insert(key.to_owned(), Arc::downgrade(&endpoint));
        Ok(Output(endpoint))
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    fn constant(bus: usize, level: f32, ceiling: u8) -> Chunk {
        Chunk {
            bus,
            ceiling,
            frames: [[level, -level * 0.25]; BLOCK],
        }
    }
    #[test]
    fn delayed_render_keeps_recent_audio_on_both_lanes_without_reconnect() {
        let (wake, rx) = mpsc::sync_channel(1);
        let ready = Arc::new(Mutex::new(Mix::default()));
        let endpoint = Output(Arc::new(Endpoint {
            wake: Some(wake),
            pending: ready.clone(),
            worker: None,
            error: Arc::new(Mutex::new("Устройство отключено".into())),
        }));
        endpoint.submit(1, 80, constant(1, 0.2, 80).frames).unwrap();
        for i in 0..100 {
            endpoint
                .submit(0, 80, constant(0, i as f32 * 0.001, 80).frames)
                .unwrap();
        }
        assert_eq!(rx.try_iter().count(), 1);
        {
            let mut queue = ready.lock().unwrap();
            assert_eq!(queue.pending[0].len(), BUFFER);
            assert_eq!(queue.pending[1].len(), 1);
            assert!((queue.render().unwrap()[0][0] - 0.294).abs() < 0.00001);
        }
        drop(rx);
        assert_eq!(
            endpoint
                .submit(0, 80, [[0.; 2]; BLOCK])
                .unwrap_err()
                .to_string(),
            "Устройство отключено"
        );
    }
    #[test]
    fn delayed_lane_cannot_raise_the_other_lanes_ceiling() {
        for order in [[0, 1], [1, 0]] {
            let mut mix = Mix::default();
            for bus in order {
                mix.push(constant(bus, 0.4, if bus == 0 { 25 } else { 100 }));
            }
            assert!(mix.render().unwrap().iter().all(|s| s[0] <= 0.25));
        }
        let mut mix = Mix::default();
        mix.push(constant(0, 0.8, 25));
        mix.push(constant(0, 0.8, 100));
        assert!(mix.render().unwrap()[0][0] <= 0.25);
        let mut mix = Mix::default();
        mix.push(constant(0, 0.8, 100));
        mix.push(constant(0, 0.8, 25));
        assert!(mix.render().unwrap()[0][0] <= 0.25);
    }
    #[test]
    fn one_ceiling_after_summing_without_quiet_bus_penalty() {
        let mut mix = Mix::default();
        mix.push(constant(0, 0.42, 50));
        assert_eq!(mix.render().unwrap(), constant(0, 0.42, 50).frames);
        mix.push(constant(1, 0.4, 50));
        mix.push(constant(0, 0.4, 50));
        let out = mix.render().unwrap();
        for [l, r] in out {
            assert!((l - 0.5).abs() < 0.00001);
            assert!((r + l * 0.25).abs() < 0.00001);
        }
        assert!(mix.render().is_none());
        let mut other = Mix::default();
        other.push(constant(1, 0.4, 50));
        assert_eq!(other.render().unwrap()[0][0], 0.4);
    }
    #[test]
    fn first_sample_spikes_and_smooth_release() {
        let mut limiter = Limiter::default();
        let mut frames = [[0.2, 0.1]; BLOCK];
        frames[0] = [0.8, -1.6];
        limiter.process(&mut frames, 40);
        assert!(frames[0][1].abs() <= 0.4);
        assert_eq!(frames[0][0], -frames[0][1] * 0.5);
        let mut prev = frames[BLOCK - 1][0];
        for _ in 0..165 {
            let mut quiet = [[0.2, 0.1]; BLOCK];
            limiter.process(&mut quiet, 40);
            for frame in quiet {
                assert!(frame[0] >= prev && frame[0] - prev < 0.0002);
                prev = frame[0];
            }
        }
        assert_eq!(prev, 0.2);
        let mut attack = [[0.2, 0.1]; BLOCK];
        attack[400] = [2., 1.];
        limiter.process(&mut attack, 50);
        assert!(attack[399][0] < attack[355][0] && attack[355][0] < attack[200][0]);
        assert_eq!(attack[400], [0.5, 0.25]);
    }
    #[test]
    fn randomized_post_eq_peaks_stay_bounded() {
        let mut mix = Mix::default();
        let mut seed = 987312412u32;
        let mut max_peak = 0f32;
        for i in 0..1000 {
            let ceiling = if i < 500 { 34 } else { 17 };
            for bus in 0..2 {
                let mut packet = constant(bus, 0., ceiling);
                for frame in &mut packet.frames {
                    seed = seed.wrapping_mul(1664525).wrapping_add(1013904223);
                    frame[0] = seed as i32 as f32 * 0.000000001;
                    frame[1] = -frame[0] * 0.4;
                }
                mix.push(packet);
            }
            for [l, r] in mix.render().unwrap() {
                assert!(
                    l.abs() <= ceiling as f32 / 100. + 0.000001 && (l * 0.4 + r).abs() < 0.00001
                );
                max_peak = max_peak.max(l.abs());
            }
        }
        assert!((max_peak - 0.34).abs() < 0.0001);
    }
    #[test]
    fn bounded_buffer_and_no_clipped_intermediate_eq() {
        let mut mix = Mix::default();
        for number in 0..BUFFER + 3 {
            mix.push(constant(1, number as f32 * 0.01, 100));
        }
        assert_eq!(mix.pending[1].len(), BUFFER);
        assert!((mix.render().unwrap()[0][0] - 0.03).abs() < 0.00001);
        let mut frames = [[0.75, -0.5]; BLOCK];
        for db in [6, -6] {
            let p = Profile {
                preamp: db,
                ..Default::default()
            };
            Processor::new(&p, false).process_float(&mut frames);
            if db == 6 {
                assert!(frames[0][0] > 1.);
            }
        }
        assert!((frames[0][0] - 0.75).abs() < 0.00001);
        frames[0] = [f32::NAN, f32::INFINITY];
        Limiter::default().process(&mut frames, 100);
        assert_eq!(frames[0], [0.; 2]);
    }
    // Explicit integration probe, with no audible output or USB driver.
    #[test]
    #[ignore = "requires a WASAPI render endpoint"]
    fn shared_wasapi_loop() {
        let key = unsafe {
            CoInitializeEx(None, COINIT_MULTITHREADED).ok().unwrap();
            let e: IMMDeviceEnumerator =
                CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL).unwrap();
            let d = e.GetDefaultAudioEndpoint(eRender, eMultimedia).unwrap();
            let name = format!("out:{}", owned(d.GetId().unwrap()));
            drop(d);
            drop(e);
            CoUninitialize();
            name
        };
        let pool = Outputs::default();
        for _ in 0..2 {
            let first = pool.connect(&key).unwrap();
            let second = pool.connect(&key).unwrap();
            assert!(Arc::ptr_eq(&first.0, &second.0));
            let handle = Arc::downgrade(&first.0);
            let start = Instant::now();
            for index in 0..100 {
                first.submit(0, 60, [[0.; 2]; BLOCK]).unwrap();
                second.submit(1, 60, [[0.; 2]; BLOCK]).unwrap();
                std::thread::sleep(
                    (start + QUANTUM * (index + 1)).saturating_duration_since(Instant::now()),
                );
            }
            assert!(second.submit(2, 30, [[0.; 2]; BLOCK]).is_err());
            drop(first);
            second.submit(1, 25, [[0.; 2]; BLOCK]).unwrap();
            drop(second);
            assert!(handle.upgrade().is_none());
            assert!(start.elapsed() < Duration::from_secs(3));
        }
    }
}
