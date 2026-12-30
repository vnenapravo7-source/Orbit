//! Private pull channel. Activation attributes carry only fixed scalar
//! fields, never a path. A camera cannot redirect Frame Server to a file
//! or remote server or ask it to open an arbitrary pipe.
use super::*;
use std::time::{Duration, Instant};
use windows::Win32::{
    Storage::FileSystem::{
        CreateFileW, ReadFile, WriteFile, FILE_FLAG_OVERLAPPED, FILE_SHARE_MODE, OPEN_EXISTING,
        SECURITY_IDENTIFICATION, SECURITY_SQOS_PRESENT,
    },
    System::{
        Pipes::{GetNamedPipeServerProcessId, GetNamedPipeServerSessionId},
        Threading::{
            CreateEventW, OpenEventW, ResetEvent, SetEvent, WaitForSingleObject, EVENT_MODIFY_STATE,
        },
        IO::{CancelIoEx, GetOverlappedResult, OVERLAPPED},
    },
};

#[derive(Copy, Clone)]
pub(crate) struct Session {
    pub id: GUID,
    pub process: u32,
    pub user_session: u32,
    pub format: u32,
}
impl Session {
    fn nonce(store: &IMFAttributes) -> GUID {
        unsafe {
            if !WORDS.iter().any(|key| store.GetItemType(key).is_ok()) {
                return store.GetGUID(&PIPE).unwrap_or_default();
            }
            if store.GetItemType(&PIPE).is_ok() {
                return GUID::zeroed();
            }
            let mut value = 0u128;
            for key in WORDS {
                let Ok(word) = store.GetUINT32(&key) else {
                    return GUID::zeroed();
                };
                value = (value << 32) | u128::from(word);
            }
            GUID::from_u128(value)
        }
    }
    pub fn from(store: &IMFAttributes) -> Self {
        unsafe {
            Self {
                id: Self::nonce(store),
                process: store.GetUINT32(&PROCESS).unwrap_or_default(),
                user_session: store.GetUINT32(&SESSION).unwrap_or_default(),
                format: store
                    .GetUINT32(&FORMAT)
                    .ok()
                    .filter(|n| *n <= 6)
                    .unwrap_or_default(),
            }
        }
    }
    pub fn size_id(self) -> u8 {
        // Preserve the original four mode numbers. Bit 1 still chooses
        // 30/60, bit 2 selects the 1440p/2160p pair instead of 720p/1080p.
        ((self.format & 1) | ((self.format & 4) >> 1)) as u8
    }
    pub fn dimensions(self) -> (u32, u32) {
        [(1280, 720), (1920, 1080), (2560, 1440), (3840, 2160)][usize::from(self.size_id())]
    }
    pub fn modes(self) -> impl Iterator<Item = Self> {
        // A 4K feed is limited to 30 Hz. Always offer smaller 30 Hz
        // modes to applications that cannot open the preferred format.
        [5, 6, 4, 3, 1, 2, 0]
            .into_iter()
            .map(move |format| Self { format, ..self })
            .filter(move |s| s.size_id() <= self.size_id() && s.fps() <= self.fps())
    }
    pub fn fps(self) -> u32 {
        if self.format & 2 == 0 {
            30
        } else {
            60
        }
    }
    pub fn bytes(self) -> usize {
        let (w, h) = self.dimensions();
        (w * h * 3 / 2) as usize
    }
    pub fn valid(self) -> bool {
        self.id != GUID::zeroed() && self.process != 0 && self.user_session != 0
    }
    // Optional one-bit progress marks during IMFVirtualCamera::Start only.
    // No registry/files, no data, no blocking. The publisher has already
    // closed these events when a local in-process diagnostic is performed.
    pub fn mark(self, phase: u8) {
        if !self.valid() {
            return;
        }
        let name = HSTRING::from(format!(
            r"Global\sTools.Camera.{:032x}.m{phase}",
            self.id.to_u128()
        ));
        unsafe {
            if let Ok(event) = OpenEventW(EVENT_MODIFY_STATE, false, &name) {
                let handle = Handle(event);
                let _ = SetEvent(handle.0);
            }
        }
    }
    pub fn accepts(self, pid: u32, sid: u32) -> bool {
        self.valid() && self.process == pid && self.user_session == sid
    }
    pub fn path(self) -> HSTRING {
        HSTRING::from(format!(
            r"\\.\pipe\sTools.Camera.{:032x}",
            self.id.to_u128()
        ))
    }
}

struct Handle(HANDLE);
impl Drop for Handle {
    fn drop(&mut self) {
        unsafe {
            let _ = CloseHandle(self.0);
        }
    }
}

struct Pipe {
    file: Handle,
    signal: Handle,
}
impl Pipe {
    fn connect(config: Session, direct: bool) -> Result<Self> {
        if !config.valid() {
            return Err(E_INVALIDARG.into());
        }
        unsafe {
            let path = if direct {
                HSTRING::from(format!(
                    r"\\.\pipe\sTools.Direct.{:032x}",
                    config.id.to_u128()
                ))
            } else {
                config.path()
            };
            let file = Handle(CreateFileW(
                &path,
                0x0010_0083,
                FILE_SHARE_MODE(0),
                None,
                OPEN_EXISTING,
                FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION,
                None,
            )?);
            let (mut pid, mut sid) = (0, 0);
            GetNamedPipeServerProcessId(file.0, &mut pid)?;
            GetNamedPipeServerSessionId(file.0, &mut sid)?;
            if !config.accepts(pid, sid) {
                return Err(E_ACCESSDENIED.into());
            }
            let signal = Handle(CreateEventW(None, true, false, PCWSTR::null())?);
            Ok(Self { file, signal })
        }
    }

    fn transfer(&self, bytes: &mut [u8], write: bool, until: Instant) -> Result<usize> {
        unsafe {
            let mut ov = OVERLAPPED {
                hEvent: self.signal.0,
                ..Default::default()
            };
            ResetEvent(self.signal.0)?;
            let mut n = 0;
            let file = self.file.0;
            let submitted = if write {
                WriteFile(file, Some(bytes), Some(&mut n), Some(&mut ov))
            } else {
                ReadFile(file, Some(bytes), Some(&mut n), Some(&mut ov))
            };
            if let Err(e) = submitted {
                if e.code() != HRESULT::from_win32(ERROR_IO_PENDING.0) {
                    return Err(e);
                }
                let ms = until.saturating_duration_since(Instant::now()).as_millis() as u32;
                if WaitForSingleObject(self.signal.0, ms) != WAIT_OBJECT_0 {
                    // The kernel must have finished with the borrowed buffer
                    // and OVERLAPPED before either can go out of scope.
                    let _ = CancelIoEx(file, Some(&ov));
                    let _ = GetOverlappedResult(file, &ov, &mut n, true);
                    return Err(HRESULT::from_win32(ERROR_TIMEOUT.0).into());
                }
                GetOverlappedResult(file, &ov, &mut n, false)?;
            }
            if n == 0 || n as usize > bytes.len() {
                return Err(E_UNEXPECTED.into());
            }
            Ok(n as usize)
        }
    }
    fn receive(&self, frame: &mut [u8], size_id: u8) -> Result<()> {
        let until = Instant::now() + Duration::from_millis(75);
        self.transfer(&mut [size_id + 1], true, until)?;
        let mut pos = 0;
        while pos < frame.len() {
            if Instant::now() >= until {
                return Err(HRESULT::from_win32(ERROR_TIMEOUT.0).into());
            }
            pos += self.transfer(&mut frame[pos..], false, until)?;
        }
        Ok(())
    }
}

pub struct Reader {
    config: Session,
    direct: bool,
    next: Instant,
    pipe: Option<Pipe>,
}
impl Reader {
    pub fn new(config: Session) -> Self {
        Self {
            config,
            direct: false,
            next: Instant::now(),
            pipe: None,
        }
    }
    pub fn direct(config: Session) -> Self {
        Self {
            direct: true,
            ..Self::new(config)
        }
    }
    pub fn fill(&mut self, frame: &mut [u8]) {
        if self.pipe.is_none() && self.config.valid() && Instant::now() >= self.next {
            self.pipe = Pipe::connect(self.config, self.direct).ok();
            self.next = Instant::now() + Duration::from_millis(300);
        }
        if let Some(pipe) = self.pipe.as_ref() {
            if pipe.receive(frame, self.config.size_id()).is_ok() {
                return;
            }
            self.pipe = None;
        }
        // Neutral, limited-range NV12 black, even after a short read.
        let y = frame.len() * 2 / 3;
        frame[..y].fill(16);
        frame[y..].fill(128);
    }
}
