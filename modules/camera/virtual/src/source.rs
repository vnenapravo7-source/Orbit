//! A single live progressive NV12 capture pin. Clients can negotiate a smaller
//! format on each Start. No access to physical hardware.
use super::*;
use std::ptr::null;
use std::sync::{atomic::AtomicBool, Arc};
use windows::Win32::Media::KernelStreaming::{
    IKsControl, IKsControl_Impl, KSIDENTIFIER, PINNAME_VIDEO_CAPTURE,
};
use windows::Win32::System::Variant::{VT_EMPTY, VT_I8};

fn ratio(a: u32, b: u32) -> u64 {
    (u64::from(a) << 32) | u64::from(b)
}
fn media(config: wire::Session) -> Result<IMFMediaType> {
    let (w, h) = config.dimensions();
    unsafe {
        let mt = MFCreateMediaType()?;
        mt.SetGUID(&MF_MT_MAJOR_TYPE, &MFMediaType_Video)?;
        mt.SetGUID(&MF_MT_SUBTYPE, &MFVideoFormat_NV12)?;
        mt.SetUINT64(&MF_MT_FRAME_SIZE, ratio(w, h))?;
        mt.SetUINT64(&MF_MT_FRAME_RATE, ratio(config.fps(), 1))?;
        mt.SetUINT64(&MF_MT_PIXEL_ASPECT_RATIO, ratio(1, 1))?;
        mt.SetUINT32(&MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive.0 as u32)?;
        mt.SetUINT32(&MF_MT_YUV_MATRIX, MFVideoTransferMatrix_BT601.0 as u32)?;
        mt.SetUINT32(&MF_MT_VIDEO_NOMINAL_RANGE, 2)?; // studio 16..235
        mt.SetUINT32(&MF_MT_ALL_SAMPLES_INDEPENDENT, 1)?;
        mt.SetUINT32(&MF_MT_FIXED_SIZE_SAMPLES, 1)?;
        mt.SetUINT32(&MF_MT_SAMPLE_SIZE, config.bytes() as u32)?;
        mt.SetUINT32(&MF_MT_DEFAULT_STRIDE, w)?;
        mt.SetUINT32(&MF_MT_AVG_BITRATE, config.bytes() as u32 * 8 * config.fps())?;
        Ok(mt)
    }
}
fn stream_info(attrs: &IMFAttributes) -> Result<()> {
    unsafe {
        attrs.SetGUID(&MF_DEVICESTREAM_STREAM_CATEGORY, &PINNAME_VIDEO_CAPTURE)?;
        attrs.SetUINT32(&MF_DEVICESTREAM_STREAM_ID, 0)?;
        attrs.SetUINT32(&MF_DEVICESTREAM_FRAMESERVER_SHARED, 1)?;
        attrs.SetUINT32(
            &MF_DEVICESTREAM_ATTRIBUTE_FRAMESOURCE_TYPES,
            MFFrameSourceTypes_Color.0 as u32,
        )
    }
}

// Frame Server configures IMFActivate before ActivateObject. A separate
// source store must retain platform attributes, including newer SDK keys.
// Strip private transport data and network credentials before publication.
fn source_info(settings: &IMFAttributes) -> Result<IMFAttributes> {
    let attrs = attributes(9)?;
    unsafe {
        settings.CopyAllItems(&attrs)?;
        for key in [
            PIPE,
            PROCESS,
            SESSION,
            FORMAT,
            WORDS[0],
            WORDS[1],
            WORDS[2],
            WORDS[3],
            MF_DEVSOURCE_ATTRIBUTE_SOURCE_USERNAME,
            MF_DEVSOURCE_ATTRIBUTE_SOURCE_PASSWORD,
            MF_DEVSOURCE_ATTRIBUTE_SOURCE_STREAM_URL,
            MF_DEVSOURCE_ATTRIBUTE_SOURCE_XADDRESS,
        ] {
            attrs.DeleteItem(&key)?;
        }
        attrs.SetGUID(
            &MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE,
            &MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_GUID,
        )?;
        // CopyAllItems can replace attributes initially set by the factory.
        // Restore the identity of this local COM class on the published store.
        attrs.SetGUID(&MFT_TRANSFORM_CLSID_Attribute, &CLASS)?;
    }
    Ok(attrs)
}

pub fn create(settings: &IMFAttributes) -> Result<IMFMediaSourceEx> {
    let config = wire::Session::from(settings);
    config.mark(1);
    let source = source_info(settings)?;
    let stream = attributes(5)?;
    stream_info(&stream)?;
    let mt = media(config)?;
    let formats = config
        .modes()
        .map(|cfg| media(cfg).map(Some))
        .collect::<Result<Vec<_>>>()?;
    let profiles = profiles::attach(&source, config.fps() == 60)?;
    unsafe {
        let descriptor = MFCreateStreamDescriptor(0, &formats)?;
        stream_info(&descriptor)?;
        descriptor.GetMediaTypeHandler()?.SetCurrentMediaType(&mt)?;
        let pd = MFCreatePresentationDescriptor(Some(&[Some(descriptor.clone())]))?;
        pd.SelectStream(0)?;
        config.mark(2);
        let shared = Arc::new(Shared {
            config,
            descriptor,
            events: MFCreateEventQueue()?,
            ended: AtomicBool::new(false),
            playback: Mutex::new(Playback::default()),
        });
        Ok(Source {
            attrs: source,
            stream,
            presentation: pd,
            events: MFCreateEventQueue()?,
            active: Mutex::new(None),
            shared,
            _profiles: profiles,
            _life: Lifetime::new(),
        }
        .into())
    }
}

#[derive(Default)]
struct Playback {
    worker: Option<sender::Feed>,
    allocator: Option<IMFVideoSampleAllocator>,
    format: u32,
}
struct Shared {
    config: wire::Session,
    descriptor: IMFStreamDescriptor,
    events: IMFMediaEventQueue,
    ended: AtomicBool,
    playback: Mutex<Playback>,
}
// SAFETY: Both owners are Media Foundation objects in the same Frame
// Server MTA. They share only MF's free-threaded descriptor, media type
// and queue. Playback serializes every use of the provided sample
// allocator. The delivery thread receives neither the allocator nor this
// struct. No UI, STA interfaces or raw pointers are stored in Shared.
unsafe impl Send for Shared {}
unsafe impl Sync for Shared {}
impl Shared {
    fn check(&self) -> Result<()> {
        if self.ended.load(Ordering::Acquire) {
            Err(MF_E_SHUTDOWN.into())
        } else {
            Ok(())
        }
    }
    fn start(&self, requested: &IMFMediaType) -> Result<()> {
        let mut state = guard(&self.playback)?;
        self.check()?;
        unsafe {
            let frame_size = requested.GetUINT64(&MF_MT_FRAME_SIZE)?;
            let rate = requested.GetUINT64(&MF_MT_FRAME_RATE)?;
            if requested.GetGUID(&MF_MT_MAJOR_TYPE)? != MFMediaType_Video
                || requested.GetGUID(&MF_MT_SUBTYPE)? != MFVideoFormat_NV12
            {
                return Err(MF_E_INVALIDMEDIATYPE.into());
            }
            let config = self
                .config
                .modes()
                .find(|cfg| {
                    let (w, h) = cfg.dimensions();
                    frame_size == ratio(w, h) && rate == ratio(cfg.fps(), 1)
                })
                .ok_or(MF_E_INVALIDMEDIATYPE)?;
            if state.worker.is_some() {
                if state.format != config.format {
                    return Err(MF_E_INVALID_STATE_TRANSITION.into());
                }
                return Ok(());
            }
            // Use our own canonical type after validating the requested
            // format. Never accept a caller's stride/size for the allocator.
            let mt = media(config)?;
            self.descriptor
                .GetMediaTypeHandler()?
                .SetCurrentMediaType(&mt)?;
            let feed = sender::Feed::spawn(&self.events, config)?;
            if let Some(allocator) = &state.allocator {
                allocator.InitializeSampleAllocator(8, &mt)?;
            }
            state.format = config.format;
            state.worker = Some(feed);
        }
        Ok(())
    }
    fn stop(&self) -> Result<()> {
        let mut state = guard(&self.playback)?;
        let result = if let Some(worker) = state.worker.take() {
            drop(worker);
            if let Some(allocator) = &state.allocator {
                unsafe { allocator.UninitializeSampleAllocator() }
            } else {
                Ok(())
            }
        } else {
            Ok(())
        };
        if self.ended.load(Ordering::Acquire) {
            state.allocator = None;
        }
        result
    }
    fn request(&self, token: Option<&IUnknown>) -> Result<()> {
        let state = guard(&self.playback)?;
        self.check()?;
        let feed = state.worker.as_ref().ok_or(MF_E_INVALIDREQUEST)?;
        unsafe {
            let sample = if let Some(allocator) = &state.allocator {
                allocator.AllocateSample()?
            } else {
                // Plain source readers can start a custom media source without
                // providing the Frame Server allocator.
                let sample = MFCreateSample()?;
                let active = wire::Session {
                    format: state.format,
                    ..self.config
                };
                sample.AddBuffer(&MFCreateMemoryBuffer(active.bytes() as u32)?)?;
                sample
            };
            if let Some(t) = token {
                sample.SetUnknown(&MFSampleExtension_Token, t)?;
            }
            feed.submit(sample)
        }
    }
    fn shutdown(&self) -> Result<()> {
        if self.ended.swap(true, Ordering::AcqRel) {
            return Ok(());
        }
        let stop = self.stop();
        unsafe {
            self.events.Shutdown()?;
        }
        stop
    }
}
#[implement(IMFMediaSourceEx, IMFGetService, IKsControl, IMFSampleAllocatorControl)]
struct Source {
    attrs: IMFAttributes,
    stream: IMFAttributes,
    presentation: IMFPresentationDescriptor,
    events: IMFMediaEventQueue,
    active: Mutex<Option<IMFMediaStream2>>,
    shared: Arc<Shared>,
    _profiles: Option<profiles::Profiles>,
    _life: Lifetime,
}
#[implement(IMFMediaStream2)]
struct Stream {
    owner: Weak<IMFMediaSource>,
    events: IMFMediaEventQueue,
    shared: Arc<Shared>,
    _life: Lifetime,
}
impl Drop for Source {
    fn drop(&mut self) {
        if !self.shared.ended.load(Ordering::Acquire) {
            let _ = self.shared.shutdown();
            unsafe {
                let _ = self.events.Shutdown();
            }
        }
    }
}

macro_rules! event_generator {
    ($owner:ty) => {
        impl IMFMediaEventGenerator_Impl for $owner {
            fn GetEvent(
                &self,
                flags: MEDIA_EVENT_GENERATOR_GET_EVENT_FLAGS,
            ) -> Result<IMFMediaEvent> {
                self.shared.check()?;
                unsafe { self.events.GetEvent(flags.0 as u32) }
            }
            fn BeginGetEvent(&self, cb: Ref<IMFAsyncCallback>, state: Ref<IUnknown>) -> Result<()> {
                self.shared.check()?;
                unsafe { self.events.BeginGetEvent(cb.ok()?, state.as_ref()) }
            }
            fn EndGetEvent(&self, res: Ref<IMFAsyncResult>) -> Result<IMFMediaEvent> {
                self.shared.check()?;
                unsafe { self.events.EndGetEvent(res.ok()?) }
            }
            fn QueueEvent(
                &self,
                kind: u32,
                key: *const GUID,
                hr: HRESULT,
                arg: *const PROPVARIANT,
            ) -> Result<()> {
                self.shared.check()?;
                unsafe { self.events.QueueEventParamVar(kind, key, hr, arg) }
            }
        }
    };
}
event_generator!(Source_Impl);
event_generator!(Stream_Impl);
fn emit(
    queue: &IMFMediaEventQueue,
    kind: MF_EVENT_TYPE,
    position: *const PROPVARIANT,
) -> Result<()> {
    unsafe { queue.QueueEventParamVar(kind.0 as u32, &GUID::zeroed(), S_OK, position) }
}
impl IMFMediaSource_Impl for Source_Impl {
    fn GetCharacteristics(&self) -> Result<u32> {
        self.shared.check()?;
        Ok(MFMEDIASOURCE_IS_LIVE.0 as u32)
    }
    fn CreatePresentationDescriptor(&self) -> Result<IMFPresentationDescriptor> {
        self.shared.check()?;
        let descriptor = unsafe { self.presentation.Clone()? };
        self.shared.config.mark(5);
        Ok(descriptor)
    }
    fn Start(
        &self,
        pd: Ref<IMFPresentationDescriptor>,
        format: *const GUID,
        start: *const PROPVARIANT,
    ) -> Result<()> {
        let mut stream = guard(&self.active)?;
        self.shared.check()?;
        let pd = pd.ok()?;
        if start.is_null() {
            return Err(E_INVALIDARG.into());
        }
        unsafe {
            if !format.is_null() && *format != GUID::zeroed() {
                return Err(MF_E_UNSUPPORTED_TIME_FORMAT.into());
            }
            let pos = &(*start).Anonymous.Anonymous;
            if pos.vt != VT_EMPTY && !(pos.vt == VT_I8 && pos.Anonymous.hVal == 0) {
                return Err(MF_E_INVALID_POSITION.into());
            }
            if pd.GetStreamDescriptorCount()? != 1 {
                return Err(MF_E_INVALIDSTREAMNUMBER.into());
            }
            let mut selected = BOOL::default();
            let mut desc = None;
            pd.GetStreamDescriptorByIndex(0, &mut selected, &mut desc)?;
            let desc = desc.ok_or(MF_E_INVALIDSTREAMNUMBER)?;
            if !selected.as_bool() || desc.GetStreamIdentifier()? != 0 {
                return Err(MF_E_INVALIDSTREAMNUMBER.into());
            }
            let mt = desc.GetMediaTypeHandler()?.GetCurrentMediaType()?;
            let event = if stream.is_some() {
                MEUpdatedStream
            } else {
                MENewStream
            };
            let next: Option<IMFMediaStream2> = if stream.is_none() {
                let owner: IMFMediaSourceEx = self.to_interface();
                let owner = owner.cast::<IMFMediaSource>()?.downgrade()?;
                Some(
                    Stream {
                        owner,
                        events: self.shared.events.clone(),
                        shared: self.shared.clone(),
                        _life: Lifetime::new(),
                    }
                    .into(),
                )
            } else {
                None
            };
            self.shared.start(&mt)?;
            // A refused first format must not turn a retry into MEUpdatedStream.
            if next.is_some() {
                *stream = next;
            }
            let position = PROPVARIANT::from(MFGetSystemTime());
            self.events.QueueEventParamUnk(
                event.0 as u32,
                &GUID::zeroed(),
                S_OK,
                stream.as_ref().ok_or(E_UNEXPECTED)?,
            )?;
            emit(&self.shared.events, MEStreamStarted, &position)?;
            emit(&self.events, MESourceStarted, &position)
        }
    }
    fn Stop(&self) -> Result<()> {
        let _stream = guard(&self.active)?;
        self.shared.check()?;
        self.shared.stop()?;
        emit(&self.shared.events, MEStreamStopped, null())?;
        emit(
            &self.events,
            MESourceStopped,
            &PROPVARIANT::from(unsafe { MFGetSystemTime() }),
        )
    }
    fn Pause(&self) -> Result<()> {
        self.shared.check()?;
        Err(MF_E_INVALID_STATE_TRANSITION.into())
    }
    fn Shutdown(&self) -> Result<()> {
        let mut active = guard(&self.active)?;
        if self.shared.ended.load(Ordering::Acquire) {
            return Ok(());
        }
        let stop = self.shared.shutdown();
        active.take();
        unsafe {
            self.events.Shutdown()?;
        }
        stop
    }
}
fn stream_id(id: u32) -> Result<()> {
    if id == 0 {
        Ok(())
    } else {
        Err(MF_E_INVALIDSTREAMNUMBER.into())
    }
}
impl IMFMediaSourceEx_Impl for Source_Impl {
    fn GetSourceAttributes(&self) -> Result<IMFAttributes> {
        self.shared.check()?;
        self.shared.config.mark(3);
        Ok(self.attrs.clone())
    }
    fn GetStreamAttributes(&self, id: u32) -> Result<IMFAttributes> {
        self.shared.check()?;
        stream_id(id)?;
        self.shared.config.mark(4);
        Ok(self.stream.clone())
    }
    fn SetD3DManager(&self, _manager: Ref<IUnknown>) -> Result<()> {
        self.shared.check()
    }
}
impl IMFGetService_Impl for Source_Impl {
    fn GetService(
        &self,
        _service: *const GUID,
        _iid: *const GUID,
        out: *mut *mut c_void,
    ) -> Result<()> {
        if !out.is_null() {
            unsafe {
                *out = null_mut();
            }
        }
        self.shared.check()?;
        Err(MF_E_UNSUPPORTED_SERVICE.into())
    }
}
impl IMFSampleAllocatorControl_Impl for Source_Impl {
    fn SetDefaultAllocator(&self, id: u32, object: Ref<IUnknown>) -> Result<()> {
        stream_id(id)?;
        let mut state = guard(&self.shared.playback)?;
        self.shared.check()?;
        if state.worker.is_some() {
            return Err(MF_E_INVALIDREQUEST.into());
        }
        state.allocator = object.as_ref().map(Interface::cast).transpose()?;
        Ok(())
    }
    fn GetAllocatorUsage(
        &self,
        id: u32,
        input: *mut u32,
        usage: *mut MFSampleAllocatorUsage,
    ) -> Result<()> {
        self.shared.check()?;
        stream_id(id)?;
        if usage.is_null() {
            return Err(E_POINTER.into());
        }
        unsafe {
            // pdwInputStreamID is ignored unless usage is DoesNotAllocate.
            // A source owns no input pin. Do not reject an omitted stream ID.
            if !input.is_null() {
                *input = id;
            }
            *usage = MFSampleAllocatorUsage_UsesProvidedAllocator;
        }
        Ok(())
    }
}
fn unsupported(bytes: *mut u32) -> Result<()> {
    if !bytes.is_null() {
        unsafe {
            *bytes = 0;
        }
    }
    Err(HRESULT::from_win32(ERROR_SET_NOT_FOUND.0).into())
}
impl IKsControl_Impl for Source_Impl {
    fn KsProperty(
        &self,
        _: *const KSIDENTIFIER,
        _: u32,
        _: *mut c_void,
        _: u32,
        out: *mut u32,
    ) -> Result<()> {
        unsupported(out)
    }
    fn KsMethod(
        &self,
        _: *const KSIDENTIFIER,
        _: u32,
        _: *mut c_void,
        _: u32,
        out: *mut u32,
    ) -> Result<()> {
        unsupported(out)
    }
    fn KsEvent(
        &self,
        _: *const KSIDENTIFIER,
        _: u32,
        _: *mut c_void,
        _: u32,
        out: *mut u32,
    ) -> Result<()> {
        unsupported(out)
    }
}
impl IMFMediaStream_Impl for Stream_Impl {
    fn GetMediaSource(&self) -> Result<IMFMediaSource> {
        self.shared.check()?;
        self.owner.upgrade().ok_or_else(|| MF_E_SHUTDOWN.into())
    }
    fn GetStreamDescriptor(&self) -> Result<IMFStreamDescriptor> {
        self.shared.check()?;
        Ok(self.shared.descriptor.clone())
    }
    fn RequestSample(&self, token: Ref<IUnknown>) -> Result<()> {
        self.shared.request(token.as_ref())
    }
}
impl IMFMediaStream2_Impl for Stream_Impl {
    fn SetStreamState(&self, value: MF_STREAM_STATE) -> Result<()> {
        self.shared.check()?;
        match value {
            MF_STREAM_STATE_RUNNING => unsafe {
                self.shared.start(
                    &self
                        .shared
                        .descriptor
                        .GetMediaTypeHandler()?
                        .GetCurrentMediaType()?,
                )
            },
            MF_STREAM_STATE_STOPPED => self.shared.stop(),
            _ => Err(MF_E_INVALID_STATE_TRANSITION.into()),
        }
    }
    fn GetStreamState(&self) -> Result<MF_STREAM_STATE> {
        self.shared.check()?;
        Ok(if guard(&self.shared.playback)?.worker.is_some() {
            MF_STREAM_STATE_RUNNING
        } else {
            MF_STREAM_STATE_STOPPED
        })
    }
}
