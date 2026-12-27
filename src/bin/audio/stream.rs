#[path = "stream/bridge.rs"]
pub(super) mod bridge;
#[path = "stream/mixer.rs"]
pub(super) mod mixer;
#[path = "stream/sample.rs"]
mod sample;
use super::{
    dsp::{Processor, BLOCK},
    *,
};
use std::{
    collections::VecDeque,
    io::{BufRead, Write},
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
unsafe fn open(device: &IMMDevice) -> Result<Client> {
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
    let flags = AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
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
        let client = open(device)?;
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
unsafe fn record(e: &IMMDeviceEnumerator, source: &str) -> Result<(Client, IAudioCaptureClient)> {
    if !source.starts_with("in:") {
        return Err("Выберите микрофон".into());
    }
    let d = device(e, source, eCapture)?;
    let c = open(&d)?;
    let mic = c.0.GetService()?;
    c.0.Start()?;
    Ok((c, mic))
}
unsafe fn run(s: Stream, voice: bool) -> Result<()> {
    let e: IMMDeviceEnumerator = CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL)?;
    if !voice {
        return sample::run(&e, s);
    }
    let (_client, mic) = record(&e, &s.source)?;
    let mut processor = Processor::new(&s.profile, true);
    let mut input = VecDeque::with_capacity(BLOCK * 8);
    let (tx, rx) = mpsc::channel::<()>();
    std::thread::spawn(move || {
        let mut line = String::new();
        let _ = std::io::stdin().read_line(&mut line);
        let _ = tx.send(());
    });
    while matches!(
        rx.recv_timeout(Duration::from_millis(5)),
        Err(mpsc::RecvTimeoutError::Timeout)
    ) {
        capture(&mic, &mut input)?;
        while input.len() >= BLOCK {
            let mut block = std::array::from_fn(|_| input.pop_front().unwrap());
            processor.process(&mut block);
            let mut pcm = [0u8; 2 * BLOCK];
            for (sample, bytes) in block.iter().zip(pcm.chunks_exact_mut(2)) {
                bytes.copy_from_slice(&((sample[0] * 32767.) as i16).to_le_bytes());
            }
            let mut stdout = std::io::stdout().lock();
            stdout.write_all(&pcm)?;
            stdout.flush()?;
        }
    }
    Ok(())
}
pub fn main(arg: &str, voice: bool) {
    let result = (|| -> Result<()> {
        let config = if voice {
            Stream {
                source: arg.to_owned(),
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
            let result = run(config, voice);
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
