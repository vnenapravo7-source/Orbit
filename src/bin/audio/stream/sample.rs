//! A local microphone comparison. Record once and audition different settings
//! against identical input. No file, clipboard or device remains open at rest.
use super::*;

const LIMIT: usize = 48_000 * 15;
type Frame = [f32; 2];

#[derive(serde::Deserialize)]
#[serde(untagged)]
enum Command {
    Control(String),
    Profile(Box<Profile>),
}

#[derive(Default)]
struct Sample {
    frames: Vec<Frame>,
    at: usize,
}
impl Sample {
    fn append(&mut self, data: &mut VecDeque<Frame>) -> f32 {
        let mut peak = 0f32;
        for mut frame in data.drain(..data.len().min(LIMIT - self.frames.len())) {
            for x in &mut frame {
                *x = if x.is_finite() { x.clamp(-1., 1.) } else { 0. };
                peak = peak.max(x.abs());
            }
            self.frames.push(frame);
        }
        peak
    }
    fn next(&mut self, output: &mut VecDeque<Frame>, filter: Option<&mut Processor>) -> bool {
        if self.at >= self.frames.len() {
            return false;
        }
        let count = (self.frames.len() - self.at).min(BLOCK);
        let mut block = [[0.; 2]; BLOCK];
        block[..count].copy_from_slice(&self.frames[self.at..self.at + count]);
        if let Some(filter) = filter {
            filter.process(&mut block);
        }
        output.extend(block.into_iter().take(count));
        self.at += count;
        true
    }
}

struct Replay {
    sink: Playback,
    processed: bool,
    filter: Processor,
    queue: VecDeque<Frame>,
}
impl Replay {
    unsafe fn open(
        e: &IMMDeviceEnumerator,
        sample: &mut Sample,
        profile: &Profile,
        processed: bool,
    ) -> Result<Self> {
        let sink = Playback::new(&device(e, "", eRender)?)?;
        sample.at = 0;
        Ok(Self {
            sink,
            processed,
            filter: Processor::new(profile, true),
            queue: VecDeque::with_capacity(BLOCK * 5),
        })
    }
    unsafe fn pump(&mut self, sample: &mut Sample) -> Result<bool> {
        while self.queue.len() < BLOCK * 4
            && sample.next(&mut self.queue, self.processed.then_some(&mut self.filter))
        {}
        self.sink.pump(&mut self.queue)?;
        Ok(sample.at < sample.frames.len()
            || !self.queue.is_empty()
            || self.sink.client.0.GetCurrentPadding()? > 0)
    }
}
fn state(phase: u8, at: usize, peak: f32) {
    // Tenths of a second and percentage. No samples cross this pipe.
    println!(
        "mic {phase} {} {}",
        (at / 4800).min(150),
        (peak.clamp(0., 1.) * 100.).round() as u32
    );
}

pub(super) unsafe fn run(e: &IMMDeviceEnumerator, config: Stream) -> Result<()> {
    let (tx, rx) = mpsc::channel::<Command>();
    std::thread::spawn(move || {
        for line in std::io::stdin().lock().lines().map_while(|line| line.ok()) {
            let Ok(command) = serde_json::from_str(&line) else {
                break;
            };
            if tx.send(command).is_err() {
                break;
            }
        }
    });
    let mut profile = config.profile;
    let mut sample = Sample::default();
    let mut recording = Some(record(e, &config.source)?);
    let started = Instant::now();
    let mut next = started;
    let mut buffer = VecDeque::with_capacity(BLOCK * 8);
    let mut replay: Option<Replay> = None;
    let mut peak = 0f32;
    state(1, 0, 0.);
    loop {
        // Block on user input when the clip is idle. No audio devices or
        // periodic timers are needed between comparisons.
        let delay = if recording.is_some() || replay.is_some() {
            Duration::from_millis(6)
        } else {
            Duration::from_secs(180)
        };
        let mut finish = false;
        match rx.recv_timeout(delay) {
            Err(mpsc::RecvTimeoutError::Disconnected) => break,
            Err(mpsc::RecvTimeoutError::Timeout) if recording.is_none() && replay.is_none() => {
                break
            }
            Err(mpsc::RecvTimeoutError::Timeout) => {}
            Ok(Command::Profile(p)) => {
                profile = *p;
                if let Some(player) = &mut replay {
                    player.filter.update(&profile);
                }
            }
            Ok(Command::Control(s)) => match s.as_str() {
                "finish" if recording.is_some() => finish = true,
                "pause" if replay.is_some() => {
                    replay = None;
                    state(2, sample.frames.len(), 0.);
                }
                "wet" | "dry" if recording.is_none() => {
                    replay = None;
                    let result = Replay::open(e, &mut sample, &profile, s == "wet");
                    match result {
                        Ok(player) => {
                            replay = Some(player);
                            next = Instant::now();
                        }
                        Err(error) => {
                            state(2, sample.frames.len(), 0.);
                            println!("Ошибка воспроизведения · {error}");
                        }
                    }
                }
                "discard" => break,
                _ => {}
            },
        }
        if let Some((_, reader)) = &recording {
            capture(reader, &mut buffer)?;
            peak = peak.max(sample.append(&mut buffer));
            if sample.frames.len() >= LIMIT || finish || started.elapsed() > Duration::from_secs(17)
            {
                // Stop and release the microphone before opening the speakers.
                recording = None;
                if sample.frames.len() < BLOCK {
                    return Err(
                        "Микрофон не передал данные. Проверьте устройство и разрешения Windows."
                            .into(),
                    );
                }
                state(2, sample.frames.len(), 0.);
                println!("Микрофон отключён. Сравните оригинал и обработку на одной записи.");
            } else if Instant::now() >= next {
                state(1, sample.frames.len(), peak);
                peak = 0.;
                next = Instant::now() + Duration::from_millis(90);
            }
        }
        if let Some(player) = &mut replay {
            match player.pump(&mut sample) {
                Ok(true) if Instant::now() >= next => {
                    state(if player.processed { 3 } else { 4 }, sample.at, 0.);
                    next = Instant::now() + Duration::from_millis(90);
                }
                Ok(true) => {}
                result => {
                    replay = None;
                    state(2, sample.frames.len(), 0.);
                    if let Err(error) = result {
                        println!("Ошибка воспроизведения · {error}");
                    }
                }
            }
        }
    }
    Ok(())
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn sample_cap_and_sanitize() {
        let mut sample = Sample::default();
        let mut q = VecDeque::from(vec![[3., f32::NAN]; LIMIT + 1]);
        assert_eq!(sample.append(&mut q), 1.);
        assert_eq!(sample.frames.len(), LIMIT);
        assert_eq!(sample.frames.last(), Some(&[1., 0.]));
        assert_eq!(q.len(), 1);
    }
    #[test]
    fn replay_does_not_modify_original() {
        let mut sample = Sample {
            frames: vec![[0.25, 0.5]; BLOCK * 2 + 9],
            at: 0,
        };
        let original = sample.frames.clone();
        let mut filtered = VecDeque::new();
        let mut processor = Processor::new(
            &Profile {
                denoise: 0,
                preamp: -6,
                ..Default::default()
            },
            true,
        );
        while sample.next(&mut filtered, Some(&mut processor)) {}
        assert_eq!(filtered.len(), original.len());
        assert!(filtered[BLOCK + 1][0] < 0.2 && filtered[BLOCK + 1][0] > 0.);
        sample.at = 0;
        let mut dry = VecDeque::new();
        while sample.next(&mut dry, None) {}
        assert_eq!(Vec::from(dry), original);
    }
}
