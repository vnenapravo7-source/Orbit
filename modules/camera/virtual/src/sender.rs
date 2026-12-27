//! RequestSample queues at most four requests. A separate MTA thread handles
//! the bounded pipe round trip so the Windows camera graph cannot block on
//! the application's preview, ML inference or UI thread.
use super::*;
use std::sync::{
    atomic::AtomicBool,
    mpsc::{sync_channel, Receiver, SyncSender, TrySendError},
    Arc,
};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};
use windows::Win32::System::Com::{CoInitializeEx, CoUninitialize, COINIT_MULTITHREADED};

struct Sample(IMFSample);
struct Output(IMFMediaEventQueue);
// SAFETY: MF's system media samples and event queues are free-threaded.
// We move each sample exactly once to an MTA thread and never read its
// optional opaque request token. No UI, STA or third-party interface crosses.
unsafe impl Send for Sample {}
unsafe impl Send for Output {}

pub struct Feed {
    jobs: Option<SyncSender<Sample>>,
    cancelled: Arc<AtomicBool>,
    worker: Option<JoinHandle<()>>,
}
impl Feed {
    pub fn spawn(events: &IMFMediaEventQueue, config: wire::Session) -> Result<Self> {
        let (send, recv) = sync_channel(4);
        let (started, init) = sync_channel(1);
        let cancelled = Arc::new(AtomicBool::new(false));
        let stopping = cancelled.clone();
        let output = Output(events.clone());
        let life = Lifetime::new();
        let worker = thread::Builder::new()
            .name("sTools MF delivery".into())
            .spawn(move || {
                let _guard = life;
                let hr = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) };
                let _ = started.send(hr);
                if hr.is_err() {
                    return;
                }
                output.run(config, recv, stopping);
                unsafe {
                    CoUninitialize();
                }
            })
            .map_err(|_| Error::from_hresult(E_OUTOFMEMORY))?;
        let feed = Self {
            jobs: Some(send),
            cancelled,
            worker: Some(worker),
        };
        init.recv_timeout(Duration::from_secs(2))
            .map_err(|_| Error::from_hresult(E_FAIL))?
            .ok()?;
        Ok(feed)
    }
    pub fn submit(&self, sample: IMFSample) -> Result<()> {
        self.jobs
            .as_ref()
            .ok_or(MF_E_SHUTDOWN)?
            .try_send(Sample(sample))
            .map_err(|e| match e {
                TrySendError::Full(_) => MF_E_NOTACCEPTING.into(),
                TrySendError::Disconnected(_) => MF_E_SHUTDOWN.into(),
            })
    }
}
impl Drop for Feed {
    fn drop(&mut self) {
        self.cancelled.store(true, Ordering::Release);
        self.jobs.take();
        if let Some(worker) = self.worker.take() {
            worker.thread().unpark();
            if worker.thread().id() != thread::current().id() {
                let _ = worker.join();
            }
        }
    }
}

fn copy(buffer: &IMFMediaBuffer, frame: &[u8]) -> Result<()> {
    unsafe {
        if let Ok(two) = buffer.cast::<IMF2DBuffer>() {
            if two.GetContiguousLength()? as usize != frame.len() {
                return Err(MF_E_BUFFERTOOSMALL.into());
            }
            two.ContiguousCopyFrom(frame)?;
        } else {
            let mut max = 0;
            let mut dst = null_mut();
            buffer.Lock(&mut dst, Some(&mut max), None)?;
            let valid = !dst.is_null() && (max as usize) >= frame.len();
            if valid {
                std::ptr::copy_nonoverlapping(frame.as_ptr(), dst, frame.len());
            }
            buffer.Unlock()?;
            if !valid {
                return Err(MF_E_BUFFERTOOSMALL.into());
            }
        }
        buffer.SetCurrentLength(frame.len() as u32)
    }
}
impl Output {
    fn deliver(&self, sample: &IMFSample, frame: &[u8], rate: u32) -> Result<()> {
        unsafe {
            copy(&sample.GetBufferByIndex(0)?, frame)?;
            sample.SetSampleTime(MFGetSystemTime())?;
            sample.SetSampleDuration(10_000_000 / i64::from(rate))?;
            self.0
                .QueueEventParamUnk(MEMediaSample.0 as u32, &GUID::zeroed(), S_OK, sample)
        }
    }
    fn run(self, config: wire::Session, recv: Receiver<Sample>, cancelled: Arc<AtomicBool>) {
        let mut frame = vec![0; config.bytes()];
        let mut pipe = wire::Reader::new(config);
        let step = Duration::from_nanos(1_000_000_000 / u64::from(config.fps()));
        let mut due = Instant::now();
        while let Ok(sample) = recv.recv() {
            while !cancelled.load(Ordering::Acquire) && Instant::now() < due {
                thread::park_timeout(due.saturating_duration_since(Instant::now()));
            }
            if cancelled.load(Ordering::Acquire) {
                break;
            }
            pipe.fill(&mut frame);
            if cancelled.load(Ordering::Acquire) {
                break;
            }
            if let Err(e) = self.deliver(&sample.0, &frame, config.fps()) {
                unsafe {
                    let _ = self.0.QueueEventParamVar(
                        MEError.0 as u32,
                        &GUID::zeroed(),
                        e.code(),
                        std::ptr::null(),
                    );
                }
                break;
            }
            due += step;
            if due < Instant::now() {
                due = Instant::now() + step;
            }
        }
        frame.fill(0);
    }
}
