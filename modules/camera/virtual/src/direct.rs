//! A single live DirectShow capture pin. The COM class is usable only with
//! a session descriptor published by the per-user compatibility switch.
//! The producer independently authenticates and authorizes the caller.
use super::*;
use std::mem::{size_of, ManuallyDrop};
use std::sync::atomic::AtomicI64;
use std::sync::{atomic::AtomicBool, Arc};
use std::thread::{self, JoinHandle};
use std::time::{Duration, Instant};
use windows::Win32::{
    Graphics::Gdi::BITMAPINFOHEADER,
    Media::{
        DirectShow::*,
        IReferenceClock,
        KernelStreaming::{IKsPropertySet, IKsPropertySet_Impl},
    },
    System::{
        Com::{
            CoCreateInstance, CoInitializeEx, CoTaskMemAlloc, CoTaskMemFree, CoUninitialize,
            IPersist_Impl, CLSCTX_INPROC_SERVER, COINIT_MULTITHREADED,
        },
        Registry::*,
    },
};
use wire::Session;
pub const CLASS: GUID = GUID::from_u128(0x5c51ceb0_aa65_485b_9799_36e72bd33602);
fn session() -> Result<Session> {
    let mut bytes = [0u8; 28];
    let mut size = bytes.len() as u32;
    unsafe {
        RegGetValueW(
            HKEY_CURRENT_USER,
            w!(r"Software\Classes\CLSID\{5C51CEB0-AA65-485B-9799-36E72BD33602}"),
            w!("Session"),
            RRF_RT_REG_BINARY,
            None,
            Some(bytes.as_mut_ptr().cast()),
            Some(&mut size),
        )
        .ok()?;
    }
    let field = |offset: usize| {
        u32::from_le_bytes([
            bytes[offset],
            bytes[offset + 1],
            bytes[offset + 2],
            bytes[offset + 3],
        ])
    };
    let config = Session {
        id: unsafe { bytes.as_ptr().cast::<GUID>().read_unaligned() },
        process: field(16),
        user_session: field(20),
        format: field(24),
    };
    if size != 28 || !config.valid() || config.format > 6 {
        return Err(E_ACCESSDENIED.into());
    }
    Ok(config)
}
pub fn create() -> Result<IBaseFilter> {
    let config = session()?;
    Ok(Capture {
        config,
        state: Mutex::new(State {
            mode: config,
            fixed: false,
            status: State_Stopped,
            graph: 0,
            name: [0; 128],
            clock: None,
            link: None,
            worker: None,
            changing: false,
        }),
        _life: Lifetime::new(),
    }
    .into())
}
struct State {
    mode: Session,
    fixed: bool,
    status: FILTER_STATE,
    graph: usize,
    name: [u16; 128],
    clock: Option<IReferenceClock>,
    link: Option<Link>,
    worker: Option<Worker>,
    changing: bool,
}
#[derive(Clone)]
struct Link {
    pin: IPin,
    input: IMemInputPin,
    allocator: IMemAllocator,
}
// The single output pin shares the filter identity and COM lifetime.
#[implement(IBaseFilter, IAMFilterMiscFlags, IPin, IAMStreamConfig, IKsPropertySet)]
struct Capture {
    config: Session,
    state: Mutex<State>,
    _life: Lifetime,
}
impl IPersist_Impl for Capture_Impl {
    fn GetClassID(&self) -> Result<GUID> {
        Ok(CLASS)
    }
}
impl IAMFilterMiscFlags_Impl for Capture_Impl {
    fn GetMiscFlags(&self) -> u32 {
        AM_FILTER_MISC_FLAGS_IS_SOURCE.0 as u32
    }
}
impl IMediaFilter_Impl for Capture_Impl {
    fn Stop(&self) -> Result<()> {
        let (worker, link) = {
            let mut s = guard(&self.state)?;
            if s.changing {
                return Err(VFW_E_WRONG_STATE.into());
            }
            if s.status == State_Stopped {
                return Ok(());
            }
            s.changing = true;
            (s.worker.take(), s.link.clone())
        };
        drop(worker);
        let result = if let Some(link) = link {
            unsafe { link.allocator.Decommit() }
        } else {
            Ok(())
        };
        let mut s = guard(&self.state)?;
        s.status = State_Stopped;
        s.changing = false;
        result
    }
    fn Pause(&self) -> Result<()> {
        let (worker, link, commit, mode, clock) = {
            let mut s = guard(&self.state)?;
            if s.changing {
                return Err(VFW_E_WRONG_STATE.into());
            }
            if s.status == State_Paused {
                return Ok(());
            }
            s.changing = true;
            (
                s.worker.take(),
                s.link.clone(),
                s.status == State_Stopped,
                s.mode,
                s.clock.clone(),
            )
        };
        drop(worker);
        let result = link
            .map(|l| {
                if commit {
                    unsafe {
                        l.allocator.Commit()?;
                    }
                }
                let worker = Worker::start(l.clone(), mode, clock);
                if worker.is_err() {
                    unsafe {
                        let _ = l.allocator.Decommit();
                    }
                }
                worker
            })
            .transpose();
        let mut s = guard(&self.state)?;
        s.changing = false;
        s.status = State_Stopped;
        s.worker = result?;
        s.status = State_Paused;
        Ok(())
    }
    fn Run(&self, start: i64) -> Result<()> {
        if guard(&self.state)?.status == State_Stopped {
            self.Pause()?;
        }
        let mut s = guard(&self.state)?;
        if s.changing {
            return Err(VFW_E_WRONG_STATE.into());
        }
        if s.status == State_Running {
            return Ok(());
        }
        if let Some(worker) = &s.worker {
            worker.start.store(start, Ordering::Release);
            if let Some(handle) = &worker.handle {
                handle.thread().unpark();
            }
        }
        s.status = State_Running;
        Ok(())
    }
    fn GetState(&self, _: u32) -> Result<FILTER_STATE> {
        Ok(guard(&self.state)?.status)
    }
    fn SetSyncSource(&self, clock: Ref<IReferenceClock>) -> Result<()> {
        guard(&self.state)?.clock = clock.cloned();
        Ok(())
    }
    fn GetSyncSource(&self) -> Result<IReferenceClock> {
        guard(&self.state)?
            .clock
            .clone()
            .ok_or_else(|| E_FAIL.into())
    }
}
fn name(value: &PCWSTR) -> [u16; 128] {
    let mut n = [0; 128];
    if !value.is_null() {
        unsafe {
            for (i, c) in value.as_wide().iter().take(127).enumerate() {
                n[i] = *c;
            }
        }
    }
    n
}
impl IBaseFilter_Impl for Capture_Impl {
    fn EnumPins(&self) -> Result<IEnumPins> {
        Ok(Pins(self.to_interface(), AtomicUsize::new(0), Lifetime::new()).into())
    }
    fn FindPin(&self, id: &PCWSTR) -> Result<IPin> {
        if id.is_null() || unsafe { id.as_wide() != w!("Capture").as_wide() } {
            return Err(VFW_E_NOT_FOUND.into());
        }
        Ok(self.to_interface())
    }
    fn JoinFilterGraph(&self, graph: Ref<IFilterGraph>, id: &PCWSTR) -> Result<()> {
        let mut s = guard(&self.state)?;
        // The graph owns its filters. An owning reference here would cycle.
        s.graph = graph.as_ref().map_or(0, |g| g.as_raw() as usize);
        s.name = name(id);
        Ok(())
    }
    fn QueryFilterInfo(&self, out: *mut FILTER_INFO) -> Result<()> {
        if out.is_null() {
            return Err(E_POINTER.into());
        }
        let s = guard(&self.state)?;
        unsafe {
            let ptr = s.graph as *mut c_void;
            let graph = IFilterGraph::from_raw_borrowed(&ptr).cloned();
            out.write(FILTER_INFO {
                achName: s.name,
                pGraph: ManuallyDrop::new(graph),
            });
        }
        Ok(())
    }
    fn QueryVendorInfo(&self) -> Result<PWSTR> {
        Err(E_NOTIMPL.into())
    }
}

fn video(mode: Session) -> VIDEOINFOHEADER {
    let (w, h) = mode.dimensions();
    VIDEOINFOHEADER {
        dwBitRate: mode.bytes() as u32 * 8 * mode.fps(),
        AvgTimePerFrame: 10_000_000 / mode.fps() as i64,
        bmiHeader: BITMAPINFOHEADER {
            biSize: size_of::<BITMAPINFOHEADER>() as u32,
            biWidth: w as i32,
            biHeight: h as i32,
            biPlanes: 1,
            biBitCount: 12,
            biCompression: u32::from_le_bytes(*b"NV12"),
            biSizeImage: mode.bytes() as u32,
            ..Default::default()
        },
        ..Default::default()
    }
}
fn allocate<T>(value: T) -> Result<*mut T> {
    unsafe {
        let p = CoTaskMemAlloc(size_of::<T>()).cast::<T>();
        if p.is_null() {
            return Err(E_OUTOFMEMORY.into());
        }
        p.write(value);
        Ok(p)
    }
}
fn media(mode: Session, video: *mut VIDEOINFOHEADER) -> AM_MEDIA_TYPE {
    AM_MEDIA_TYPE {
        majortype: MEDIATYPE_Video,
        subtype: MEDIASUBTYPE_NV12,
        bFixedSizeSamples: true.into(),
        lSampleSize: mode.bytes() as u32,
        formattype: FORMAT_VideoInfo,
        cbFormat: size_of::<VIDEOINFOHEADER>() as u32,
        pbFormat: video.cast(),
        ..Default::default()
    }
}
fn owned(mode: Session) -> Result<*mut AM_MEDIA_TYPE> {
    let header = allocate(video(mode))?;
    let result = allocate(media(mode, header));
    if result.is_err() {
        unsafe { CoTaskMemFree(Some(header.cast())) }
    }
    result
}
fn matches(mode: Session, requested: *const AM_MEDIA_TYPE, partial: bool) -> bool {
    let Some(mt) = (unsafe { requested.as_ref() }) else {
        return partial;
    };
    if [
        (mt.majortype, MEDIATYPE_Video),
        (mt.subtype, MEDIASUBTYPE_NV12),
        (mt.formattype, FORMAT_VideoInfo),
    ]
    .iter()
    .any(|(a, b)| a != b && (!partial || *a != GUID::zeroed()))
    {
        return false;
    }
    if mt.cbFormat == 0 {
        return partial;
    }
    if mt.pbFormat.is_null() || mt.cbFormat < size_of::<VIDEOINFOHEADER>() as u32 {
        return false;
    }
    let v = unsafe { mt.pbFormat.cast::<VIDEOINFOHEADER>().read_unaligned() };
    let want = video(mode);
    let b = v.bmiHeader;
    b.biSize == want.bmiHeader.biSize
        && (b.biSizeImage == 0 || b.biSizeImage == want.bmiHeader.biSizeImage)
        && (mt.lSampleSize == 0 || mt.lSampleSize == want.bmiHeader.biSizeImage)
        && b.biWidth == want.bmiHeader.biWidth
        && b.biHeight == want.bmiHeader.biHeight
        && b.biCompression == want.bmiHeader.biCompression
        && b.biBitCount == 12
        && b.biPlanes == 1
        && (v.AvgTimePerFrame == 0 || v.AvgTimePerFrame.abs_diff(want.AvgTimePerFrame) <= 1)
}
fn negotiate(pin: &IPin, input: &IMemInputPin, mode: Session) -> Result<Link> {
    unsafe {
        let allocator = match input.GetAllocator() {
            Ok(a) => a,
            Err(_) => CoCreateInstance(&CLSID_MemoryAllocator, None, CLSCTX_INPROC_SERVER)?,
        };
        let mut req = input.GetAllocatorRequirements().unwrap_or_default();
        req.cBuffers = req.cBuffers.max(3);
        req.cbAlign = req.cbAlign.max(1);
        req.cbBuffer = req.cbBuffer.max(mode.bytes() as i32);
        let got = allocator.SetProperties(&req)?;
        if got.cbBuffer < req.cbBuffer || got.cBuffers < 1 {
            return Err(VFW_E_NO_ALLOCATOR.into());
        }
        input.NotifyAllocator(&allocator, false)?;
        Ok(Link {
            pin: pin.clone(),
            input: input.clone(),
            allocator,
        })
    }
}
// SetFormat fixes the output pin to one type until reset. Keep GetStreamCaps
// independent, so a caller can explicitly select a different supported mode.
fn offered(config: Session, state: &State) -> impl Iterator<Item = Session> {
    let mode = state.mode;
    let fixed = state.fixed;
    std::iter::once(mode).chain(
        config
            .modes()
            .filter(move |m| !fixed && m.format != mode.format),
    )
}
impl IPin_Impl for Capture_Impl {
    fn Connect(&self, other: Ref<IPin>, mt: *const AM_MEDIA_TYPE) -> Result<()> {
        let pin = other.ok()?;
        let input: IMemInputPin = pin.cast()?;
        let modes = {
            let mut s = guard(&self.state)?;
            if s.link.is_some() {
                return Err(VFW_E_ALREADY_CONNECTED.into());
            }
            if s.changing || s.status != State_Stopped {
                return Err(VFW_E_NOT_STOPPED.into());
            }
            s.changing = true;
            offered(self.config, &s)
        };
        let output: IPin = self.to_interface();
        let mut result = Err(VFW_E_NO_ACCEPTABLE_TYPES.into());
        for mode in modes {
            if !matches(mode, mt, true) {
                continue;
            }
            let mut header = video(mode);
            unsafe {
                if let Err(e) = pin.ReceiveConnection(&output, &media(mode, &mut header)) {
                    result = Err(e);
                    continue;
                }
                match negotiate(pin, &input, mode) {
                    Ok(link) => {
                        result = Ok((link, mode));
                        break;
                    }
                    Err(e) => {
                        let _ = pin.Disconnect();
                        result = Err(e);
                    }
                }
            }
        }
        let mut s = guard(&self.state)?;
        s.changing = false;
        let (link, mode) = result?;
        s.link = Some(link);
        s.mode = mode;
        Ok(())
    }
    fn ReceiveConnection(&self, _: Ref<IPin>, _: *const AM_MEDIA_TYPE) -> Result<()> {
        Err(VFW_E_INVALID_DIRECTION.into())
    }
    fn Disconnect(&self) -> Result<()> {
        let mut s = guard(&self.state)?;
        if s.changing || s.status != State_Stopped {
            return Err(VFW_E_NOT_STOPPED.into());
        }
        let link = s.link.take().ok_or_else(|| Error::from_hresult(S_FALSE))?;
        drop(s);
        drop(link);
        Ok(())
    }
    fn ConnectedTo(&self) -> Result<IPin> {
        Ok(guard(&self.state)?
            .link
            .as_ref()
            .ok_or(VFW_E_NOT_CONNECTED)?
            .pin
            .clone())
    }
    fn ConnectionMediaType(&self, out: *mut AM_MEDIA_TYPE) -> Result<()> {
        if out.is_null() {
            return Err(E_POINTER.into());
        }
        let s = guard(&self.state)?;
        s.link.as_ref().ok_or(VFW_E_NOT_CONNECTED)?;
        unsafe {
            out.write(media(s.mode, allocate(video(s.mode))?));
        }
        Ok(())
    }
    fn QueryPinInfo(&self, out: *mut PIN_INFO) -> Result<()> {
        if out.is_null() {
            return Err(E_POINTER.into());
        }
        unsafe {
            out.write(PIN_INFO {
                pFilter: ManuallyDrop::new(Some(self.to_interface())),
                dir: PINDIR_OUTPUT,
                achName: name(&w!("Capture")),
            });
        }
        Ok(())
    }
    fn QueryDirection(&self) -> Result<PIN_DIRECTION> {
        Ok(PINDIR_OUTPUT)
    }
    fn QueryId(&self) -> Result<PWSTR> {
        Ok(PWSTR(allocate((*b"Capture\0").map(u16::from))?.cast()))
    }
    fn QueryAccept(&self, mt: *const AM_MEDIA_TYPE) -> HRESULT {
        let Ok(state) = guard(&self.state) else {
            return E_UNEXPECTED;
        };
        if offered(self.config, &state).any(|mode| matches(mode, mt, false)) {
            S_OK
        } else {
            S_FALSE
        }
    }
    fn EnumMediaTypes(&self) -> Result<IEnumMediaTypes> {
        let state = guard(&self.state)?;
        let modes = offered(self.config, &state).collect();
        Ok(Types(modes, AtomicUsize::new(0), Lifetime::new()).into())
    }
    fn QueryInternalConnections(&self, _: OutRef<IPin>, _: *mut u32) -> Result<()> {
        Err(E_NOTIMPL.into())
    }
    fn EndOfStream(&self) -> Result<()> {
        Err(E_UNEXPECTED.into())
    }
    fn BeginFlush(&self) -> Result<()> {
        Err(E_UNEXPECTED.into())
    }
    fn EndFlush(&self) -> Result<()> {
        Err(E_UNEXPECTED.into())
    }
    fn NewSegment(&self, _: i64, _: i64, _: f64) -> Result<()> {
        Err(E_UNEXPECTED.into())
    }
}
impl IAMStreamConfig_Impl for Capture_Impl {
    fn SetFormat(&self, mt: *const AM_MEDIA_TYPE) -> Result<()> {
        let mut s = guard(&self.state)?;
        if s.changing || s.status != State_Stopped {
            return Err(VFW_E_NOT_STOPPED.into());
        }
        let mode = if mt.is_null() {
            self.config
        } else {
            self.config
                .modes()
                .find(|m| matches(*m, mt, false))
                .ok_or(VFW_E_INVALIDMEDIATYPE)?
        };
        if s.link.is_some() && s.mode.format != mode.format {
            return Err(VFW_E_ALREADY_CONNECTED.into());
        }
        s.mode = mode;
        s.fixed = !mt.is_null();
        Ok(())
    }
    fn GetFormat(&self) -> Result<*mut AM_MEDIA_TYPE> {
        owned(guard(&self.state)?.mode)
    }
    fn GetNumberOfCapabilities(&self, count: *mut i32, size: *mut i32) -> Result<()> {
        if count.is_null() || size.is_null() {
            return Err(E_POINTER.into());
        }
        unsafe {
            *count = self.config.modes().count() as i32;
            *size = size_of::<VIDEO_STREAM_CONFIG_CAPS>() as i32;
        }
        Ok(())
    }
    fn GetStreamCaps(&self, index: i32, out: *mut *mut AM_MEDIA_TYPE, caps: *mut u8) -> Result<()> {
        if out.is_null() || caps.is_null() {
            return Err(E_POINTER.into());
        }
        unsafe {
            *out = null_mut();
        }
        let mode = self
            .config
            .modes()
            .nth(usize::try_from(index).map_err(|_| Error::from_hresult(E_INVALIDARG))?)
            .ok_or_else(|| Error::from_hresult(S_FALSE))?;
        let v = video(mode);
        let size = SIZE {
            cx: v.bmiHeader.biWidth,
            cy: v.bmiHeader.biHeight,
        };
        let rate = v.dwBitRate.min(i32::MAX as u32) as i32;
        unsafe {
            *out = owned(mode)?;
            caps.cast::<VIDEO_STREAM_CONFIG_CAPS>()
                .write_unaligned(VIDEO_STREAM_CONFIG_CAPS {
                    guid: FORMAT_VideoInfo,
                    InputSize: size,
                    MinCroppingSize: size,
                    MaxCroppingSize: size,
                    MinOutputSize: size,
                    MaxOutputSize: size,
                    MinFrameInterval: v.AvgTimePerFrame,
                    MaxFrameInterval: v.AvgTimePerFrame,
                    MinBitsPerSecond: rate,
                    MaxBitsPerSecond: rate,
                    ..Default::default()
                });
        }
        Ok(())
    }
}
impl IKsPropertySet_Impl for Capture_Impl {
    fn Set(
        &self,
        _: *const GUID,
        _: u32,
        _: *const c_void,
        _: u32,
        _: *const c_void,
        _: u32,
    ) -> Result<()> {
        Err(E_NOTIMPL.into())
    }
    fn Get(
        &self,
        set: *const GUID,
        id: u32,
        _: *const c_void,
        _: u32,
        out: *mut c_void,
        len: u32,
        returned: *mut u32,
    ) -> Result<()> {
        self.QuerySupported(set, id)?;
        unsafe {
            if out.is_null() && returned.is_null() {
                return Err(E_POINTER.into());
            }
            if !returned.is_null() {
                *returned = 16;
            }
            if !out.is_null() {
                if len < 16 {
                    return Err(E_INVALIDARG.into());
                }
                out.cast::<GUID>().write_unaligned(PIN_CATEGORY_CAPTURE);
            }
        }
        Ok(())
    }
    fn QuerySupported(&self, set: *const GUID, id: u32) -> Result<u32> {
        if unsafe { set.as_ref() } == Some(&AMPROPSETID_Pin) && id == 0 {
            Ok(1)
        } else {
            Err(E_NOTIMPL.into())
        }
    }
}
#[implement(IEnumPins)]
struct Pins(IPin, AtomicUsize, Lifetime);
impl IEnumPins_Impl for Pins_Impl {
    fn Next(&self, count: u32, out: *mut Option<IPin>, got: *mut u32) -> HRESULT {
        if out.is_null() || (count != 1 && got.is_null()) {
            return E_POINTER;
        }
        let n = u32::from(count > 0 && self.1.swap(1, Ordering::Relaxed) == 0);
        unsafe {
            if n != 0 {
                out.write(Some(self.0.clone()));
            }
            if !got.is_null() {
                *got = n;
            }
        }
        if n == count {
            S_OK
        } else {
            S_FALSE
        }
    }
    fn Skip(&self, n: u32) -> Result<()> {
        if n > 0 && (self.1.swap(1, Ordering::Relaxed) != 0 || n > 1) {
            return Err(Error::from_hresult(S_FALSE));
        }
        Ok(())
    }
    fn Reset(&self) -> Result<()> {
        self.1.store(0, Ordering::Relaxed);
        Ok(())
    }
    fn Clone(&self) -> Result<IEnumPins> {
        Ok(Pins(
            self.0.clone(),
            AtomicUsize::new(self.1.load(Ordering::Relaxed)),
            Lifetime::new(),
        )
        .into())
    }
}
#[implement(IEnumMediaTypes)]
struct Types(Vec<Session>, AtomicUsize, Lifetime);
impl IEnumMediaTypes_Impl for Types_Impl {
    fn Next(&self, count: u32, out: *mut *mut AM_MEDIA_TYPE, got: *mut u32) -> HRESULT {
        if out.is_null() || (count != 1 && got.is_null()) {
            return E_POINTER;
        }
        let mut n = 0;
        while n < count {
            let i = self.1.fetch_add(1, Ordering::Relaxed);
            let Some(mode) = self.0.get(i) else {
                break;
            };
            match owned(*mode) {
                Ok(mt) => unsafe {
                    out.add(n as usize).write(mt);
                },
                Err(e) => {
                    if !got.is_null() {
                        unsafe {
                            *got = n;
                        }
                    }
                    return e.code();
                }
            }
            n += 1;
        }
        if !got.is_null() {
            unsafe {
                *got = n;
            }
        }
        if n == count {
            S_OK
        } else {
            S_FALSE
        }
    }
    fn Skip(&self, n: u32) -> Result<()> {
        let old = self.1.fetch_add(n as usize, Ordering::Relaxed);
        if n as usize > self.0.len().saturating_sub(old) {
            return Err(Error::from_hresult(S_FALSE));
        }
        Ok(())
    }
    fn Reset(&self) -> Result<()> {
        self.1.store(0, Ordering::Relaxed);
        Ok(())
    }
    fn Clone(&self) -> Result<IEnumMediaTypes> {
        Ok(Types(
            self.0.clone(),
            AtomicUsize::new(self.1.load(Ordering::Relaxed)),
            Lifetime::new(),
        )
        .into())
    }
}
struct Worker {
    start: Arc<AtomicI64>,
    stop: Arc<AtomicBool>,
    handle: Option<JoinHandle<()>>,
    pin: IPin,
}
struct Delivery(IMemInputPin, IMemAllocator, Option<IReferenceClock>);
// DirectShow streaming interfaces and reference clocks are free-threaded.
// These references are retained until the delivery thread joins.
unsafe impl Send for Delivery {}
impl Worker {
    fn start(link: Link, config: Session, clock: Option<IReferenceClock>) -> Result<Self> {
        let stop = Arc::new(AtomicBool::new(false));
        let cancelled = stop.clone();
        let start = Arc::new(AtomicI64::new(i64::MIN));
        let signal = start.clone();
        let delivery = Delivery(link.input, link.allocator, clock);
        let life = Lifetime::new();
        let handle = thread::Builder::new()
            .name("sTools DirectShow".into())
            .spawn(move || {
                let _guard = life;
                unsafe {
                    if CoInitializeEx(None, COINIT_MULTITHREADED).is_err() {
                        return;
                    }
                    delivery.run(config, signal, cancelled);
                    CoUninitialize();
                }
            })
            .map_err(|_| Error::from_hresult(E_OUTOFMEMORY))?;
        Ok(Self {
            stop,
            start,
            handle: Some(handle),
            pin: link.pin,
        })
    }
}
impl Drop for Worker {
    fn drop(&mut self) {
        self.stop.store(true, Ordering::Release);
        if let Some(worker) = self.handle.take() {
            worker.thread().unpark();
            if worker.thread().id() != thread::current().id() {
                unsafe {
                    let _ = self.pin.BeginFlush();
                }
                let _ = worker.join();
                unsafe {
                    let _ = self.pin.EndFlush();
                }
            }
        }
    }
}
impl Delivery {
    unsafe fn run(self, mode: Session, signal: Arc<AtomicI64>, stop: Arc<AtomicBool>) {
        let mut reader = wire::Reader::direct(mode);
        let step = video(mode).AvgTimePerFrame;
        let period = Duration::from_nanos(step as u64 * 100);
        let mut next = Instant::now();
        let mut first = true;
        let mut time = 0;
        while !stop.load(Ordering::Acquire) {
            let start = signal.load(Ordering::Acquire);
            // A renderer can wait for a preroll sample before the graph calls
            // Run. Prime it with black, without ever opening the pipe on Pause.
            if start == i64::MIN && !first {
                thread::park();
                continue;
            }
            let mut sample = None;
            if self
                .1
                .GetBuffer(&mut sample, None, None, AM_GBF_NOWAIT)
                .is_ok()
            {
                let Some(sample) = sample else {
                    break;
                };
                if sample.GetSize() < mode.bytes() as i32 {
                    break;
                }
                let Ok(p) = sample.GetPointer() else {
                    break;
                };
                if p.is_null() {
                    break;
                }
                let frame = std::slice::from_raw_parts_mut(p, mode.bytes());
                if start == i64::MIN {
                    let y = mode.bytes() * 2 / 3;
                    frame[..y].fill(16);
                    frame[y..].fill(128);
                } else {
                    reader.fill(frame);
                }
                if stop.load(Ordering::Acquire) {
                    break;
                }
                if let Some(c) = self.2.as_ref().filter(|_| start != i64::MIN) {
                    if let Ok(now) = c.GetTime() {
                        time = time.max(now.saturating_sub(start));
                    }
                }
                let end = time.saturating_add(step);
                if sample.SetTime(Some(&time), Some(&end)).is_err()
                    || sample.SetActualDataLength(mode.bytes() as i32).is_err()
                    || sample.SetSyncPoint(true).is_err()
                    || sample.SetDiscontinuity(first).is_err()
                    || self.0.Receive(&sample).is_err()
                {
                    break;
                }
                time = end;
                first = false;
            }
            next = (next + period).max(Instant::now());
            thread::park_timeout(next.saturating_duration_since(Instant::now()));
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn nv12_layout_and_negotiation() {
        for format in 0..=6 {
            let mode = Session {
                id: PIPE,
                process: 1,
                user_session: 1,
                format,
            };
            let mut v = video(mode);
            let mut mt = media(mode, &raw mut v);
            assert!(matches(mode, &mt, false));
            assert_eq!(v.bmiHeader.biSizeImage as usize, mode.bytes());
            assert_eq!(mt.lSampleSize, v.bmiHeader.biSizeImage);
            assert_eq!(v.AvgTimePerFrame, 10_000_000 / i64::from(mode.fps()));
            mt.cbFormat -= 1;
            assert!(!matches(mode, &mt, false));
            mt.cbFormat += 1;
            v.bmiHeader.biWidth += 1;
            assert!(!matches(mode, &mt, true));
            v.bmiHeader.biWidth -= 1;
            v.AvgTimePerFrame = i64::MIN;
            assert!(!matches(mode, &mt, true));
            mt.pbFormat = null_mut();
            assert!(!matches(mode, &mt, false));
            assert!(matches(mode, std::ptr::null(), true));
            assert!(!matches(mode, std::ptr::null(), false));
        }
    }
}
