use super::{
    dsp::{Processor, BLOCK},
    *,
};
use std::{
    collections::VecDeque,
    fs::File,
    io::{BufRead, Seek, Write},
    sync::mpsc,
    time::Instant,
};
use windows::core::HSTRING;
type Result<T> = std::result::Result<T, Box<dyn std::error::Error>>;

struct Client(IAudioClient);
impl Drop for Client {
    fn drop(&mut self) {
        unsafe {
            let _ = self.0.Stop();
        }
    }
}
unsafe fn device(e: &IMMDeviceEnumerator, key: &str, flow: EDataFlow) -> Result<IMMDevice> {
    let d = if key.is_empty() {
        e.GetDefaultAudioEndpoint(flow, eMultimedia)?
    } else {
        let (_, id) = key.split_once(':').ok_or("Не выбран источник")?;
        e.GetDevice(&HSTRING::from(id))?
    };
    if d.cast::<IMMEndpoint>()?.GetDataFlow()? != flow {
        return Err("Неверное направление потока".into());
    }
    Ok(d)
}
unsafe fn open(device: &IMMDevice, loopback: bool) -> Result<Client> {
    let c: IAudioClient = device.Activate(CLSCTX_ALL, None)?;
    let fmt = WAVEFORMATEX {
        wFormatTag: 3,
        nChannels: 2,
        nSamplesPerSec: 48000,
        nAvgBytesPerSec: 384000,
        nBlockAlign: 8,
        wBitsPerSample: 32,
        cbSize: 0,
    };
    let flags = AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM
        | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY
        | if loopback {
            AUDCLNT_STREAMFLAGS_LOOPBACK
        } else {
            0
        };
    c.Initialize(AUDCLNT_SHAREMODE_SHARED, flags, 800000, 0, &fmt, None)?;
    Ok(Client(c))
}
struct Playback {
    client: Client,
    sink: IAudioRenderClient,
    size: u32,
}
impl Playback {
    unsafe fn new(device: &IMMDevice) -> Result<Self> {
        let client = open(device, false)?;
        let sink = client.0.GetService()?;
        let size = client.0.GetBufferSize()?;
        client.0.Start()?;
        Ok(Self { client, sink, size })
    }
    unsafe fn pump(&self, queue: &mut VecDeque<[f32; 2]>) -> Result<()> {
        let available = self.size.saturating_sub(self.client.0.GetCurrentPadding()?);
        let count = (available as usize).min(queue.len());
        if count > 0 {
            let target = self.sink.GetBuffer(count as u32)?.cast::<[f32; 2]>();
            for (i, s) in queue.drain(..count).enumerate() {
                target.add(i).write_unaligned(s);
            }
            self.sink.ReleaseBuffer(count as u32, 0)?;
        }
        Ok(())
    }
}
struct Recording {
    file: File,
    bytes: u32,
}
impl Recording {
    fn new() -> Result<Self> {
        let dir = std::env::current_dir()?.join("Recordings");
        std::fs::create_dir_all(&dir)?;
        let t = std::time::SystemTime::now()
            .duration_since(std::time::UNIX_EPOCH)?
            .as_millis();
        let path = dir.join(format!("sTools-{t}.wav"));
        let mut file = File::create_new(&path)?;
        file.write_all(&[0; 44])?;
        println!("Запись с микрофона · {}", path.display());
        Ok(Self { file, bytes: 0 })
    }
    fn push(&mut self, buf: &[[f32; 2]; BLOCK]) -> Result<()> {
        let mut bytes = [0u8; 2 * BLOCK];
        for (pair, s) in bytes.chunks_exact_mut(2).zip(buf) {
            pair.copy_from_slice(&((s[0] * 32767.) as i16).to_le_bytes());
        }
        self.file.write_all(&bytes)?;
        self.bytes += bytes.len() as u32;
        Ok(())
    }
    fn finish(&mut self) -> Result<()> {
        self.file.rewind()?;
        self.file.write_all(b"RIFF")?;
        self.file.write_all(&(self.bytes + 36).to_le_bytes())?;
        self.file.write_all(b"WAVEfmt \x10\0\0\0\x01\0\x01\0")?;
        self.file.write_all(&48000u32.to_le_bytes())?;
        self.file.write_all(&96000u32.to_le_bytes())?;
        self.file.write_all(b"\x02\0\x10\0data")?;
        self.file.write_all(&self.bytes.to_le_bytes())?;
        self.file.flush()?;
        Ok(())
    }
}
unsafe fn capture(source: &IAudioCaptureClient, queue: &mut VecDeque<[f32; 2]>) -> Result<()> {
    for _ in 0..8 {
        if source.GetNextPacketSize()? == 0 {
            break;
        }
        let (mut p, mut n, mut flags) = (std::ptr::null_mut(), 0, 0);
        source.GetBuffer(&mut p, &mut n, &mut flags, None, None)?;
        if n > 48000 {
            source.ReleaseBuffer(n)?;
            return Err("Слишком большой пакет WASAPI".into());
        }
        if flags & AUDCLNT_BUFFERFLAGS_SILENT.0 as u32 != 0 || p.is_null() {
            queue.resize(queue.len() + n as usize, [0.; 2]);
        } else {
            for i in 0..n as usize {
                queue.push_back(p.cast::<[f32; 2]>().add(i).read_unaligned());
            }
        }
        source.ReleaseBuffer(n)?;
    }
    Ok(())
}
unsafe fn run(s: Stream) -> Result<()> {
    let e: IMMDeviceEnumerator = CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL)?;
    let mic = s.source.starts_with("in:");
    if s.mode == "route" && s.source.eq_ignore_ascii_case(&s.target) {
        return Err("Выберите два разных выхода".into());
    }
    let test = s.mode == "test";
    let record = s.mode == "record";
    let voice = s.mode == "voice";
    if !(test || (record || voice) && mic || s.mode == "route" && !mic) {
        return Err("Недоступный режим".into());
    }
    let mut processor = Processor::new(&s.profile, mic);
    let mut input = VecDeque::with_capacity(9600);
    let mut output = VecDeque::with_capacity(48000 * 5);
    let mut source = None;
    if mic || !test {
        let d = device(&e, &s.source, if mic { eCapture } else { eRender })?;
        let c = open(&d, !mic)?;
        let capture_client: IAudioCaptureClient = c.0.GetService()?;
        source = Some((c, capture_client));
    }
    let sink = if record || voice {
        None
    } else {
        let dest = device(&e, &s.target, eRender)?;
        if !test
            && (s.source == format!("out:{}", owned(dest.GetId()?))
                || (s.source.is_empty()
                    && owned(e.GetDefaultAudioEndpoint(eRender, eMultimedia)?.GetId()?)
                        == owned(dest.GetId()?)))
        {
            return Err("Для EQ выберите два разных выхода".into());
        }
        Some(Playback::new(&dest)?)
    };
    let mut file = if record {
        Some(Recording::new()?)
    } else {
        None
    };
    if let Some((c, _)) = &source {
        c.0.Start()?;
    }
    let (tx, rx) = mpsc::channel::<Profile>();
    std::thread::spawn(move || {
        for line in std::io::stdin().lock().lines().map_while(|r| r.ok()) {
            let Ok(p) = serde_json::from_str(&line) else {
                break;
            };
            if tx.send(p).is_err() {
                break;
            }
        }
    });
    let started = Instant::now();
    if test {
        println!(
            "{}",
            if mic {
                "Говорите 4 секунды. Затем услышите запись с обработкой."
            } else {
                "Тест EQ · тихий широкополосный шум, 4 секунды"
            }
        );
    } else if !record && !voice {
        println!("Передача звука с EQ включена. Исходный выход продолжает воспроизведение.");
    }
    let mut frames = 0usize;
    let mut seed = 33u32;
    let result = (|| -> Result<()> {
        loop {
            match rx.try_recv() {
                Ok(p) => processor.update(&p),
                Err(mpsc::TryRecvError::Disconnected) => break,
                _ => {}
            }
            if test && started.elapsed() > Duration::from_secs(12) {
                return Err("Таймаут проверки аудиоустройства".into());
            }
            if test && frames >= 192000 {
                if let Some(s) = &sink {
                    s.pump(&mut output)?;
                    if output.is_empty() && s.client.0.GetCurrentPadding()? == 0 {
                        break;
                    }
                }
            } else {
                if let Some((_, cap)) = &source {
                    capture(cap, &mut input)?;
                } else if output.len() < BLOCK * 2 {
                    for _ in 0..BLOCK {
                        seed = seed.wrapping_mul(1664525).wrapping_add(1013904223);
                        input.push_back([seed as i32 as f32 * 1e-11; 2]);
                    }
                }
                while input.len() >= BLOCK && (!test || frames < 192000) {
                    let mut block = std::array::from_fn(|_| input.pop_front().unwrap());
                    processor.process(&mut block);
                    if voice {
                        let mut pcm = [0u8; 2 * BLOCK];
                        for (sample, bytes) in block.iter().zip(pcm.chunks_exact_mut(2)) {
                            bytes.copy_from_slice(&((sample[0] * 32767.) as i16).to_le_bytes());
                        }
                        let mut stdout = std::io::stdout().lock();
                        stdout.write_all(&pcm)?;
                        stdout.flush()?;
                    } else if let Some(f) = &mut file {
                        f.push(&block)?;
                    } else {
                        output.extend(block);
                    }
                    frames += BLOCK;
                }
                if test && mic && frames >= 192000 {
                    if let Some((c, _)) = source.take() {
                        c.0.Stop()?;
                    }
                    println!("Воспроизведение обработанной записи · в памяти");
                } else if !(test && mic) {
                    if let Some(s) = &sink {
                        if output.len() > 9600 {
                            output.drain(..output.len() - 2400);
                        }
                        s.pump(&mut output)?;
                    }
                }
            }
            if record && started.elapsed() >= Duration::from_secs(3600) {
                break;
            }
            std::thread::sleep(Duration::from_millis(4));
        }
        Ok(())
    })();
    if let Some(f) = file.as_mut() {
        f.finish()?;
    }
    result
}
pub fn main(arg: &str, voice: bool) {
    let result = (|| -> Result<()> {
        let config = if voice {
            Stream {
                source: arg.to_owned(),
                target: String::new(),
                mode: "voice".into(),
                profile: Profile {
                    denoise: std::env::args()
                        .nth(3)
                        .ok_or("Не указан уровень")?
                        .parse::<i32>()?
                        .clamp(0, 100),
                    ..Default::default()
                },
            }
        } else {
            serde_json::from_str(arg)?
        };
        unsafe {
            CoInitializeEx(None, COINIT_MULTITHREADED).ok()?;
            let result = run(config);
            CoUninitialize();
            result
        }
    })();
    if let Err(e) = result {
        if voice {
            eprintln!("Ошибка аудио · {e}");
        } else {
            println!("Ошибка аудио · {e}");
        }
        std::process::exit(1);
    }
}
