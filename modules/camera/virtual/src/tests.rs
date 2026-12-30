use super::*;
use std::ptr::null;
use windows::Win32::System::Com::{CoInitializeEx, CoUninitialize, COINIT_MULTITHREADED};

#[test]
fn private_channel_and_black_fallback() {
    let config = wire::Session {
        id: PIPE,
        process: 510,
        user_session: 4,
        format: 0,
    };
    assert_eq!(
        config.path().to_string(),
        r"\\.\pipe\sTools.Camera.98f79cd3346f478d8a29e00742bb3ce8"
    );
    assert!(config.accepts(510, 4));
    assert!(!config.accepts(510, 0));
    assert!(!config.accepts(511, 4));
    let missing = wire::Session {
        id: GUID::zeroed(),
        ..config
    };
    assert!(!missing.valid());
    for id in 0..=6 {
        let mode = wire::Session {
            format: id,
            ..missing
        };
        assert_eq!(
            mode.bytes(),
            [1382400, 3110400, 1382400, 3110400, 5529600, 12441600, 5529600][id as usize]
        );
        assert_eq!(mode.fps(), if id & 2 != 0 { 60 } else { 30 });
        assert_eq!(mode.modes().next().unwrap().format, id);
        assert!(mode.modes().any(|entry| entry.format == 0));
        assert!(mode
            .modes()
            .all(|entry| entry.fps() == 30 || (mode.fps() == 60 && entry.size_id() < 3)));
        let mut data = vec![255; mode.bytes()];
        wire::Reader::new(mode).fill(&mut data);
        let y = mode.bytes() * 2 / 3;
        assert!(data[..y].iter().all(|v| *v == 16));
        assert!(data[y..].iter().all(|v| *v == 128));
    }
}

unsafe fn event(queue: &IMFMediaEventGenerator, kind: MF_EVENT_TYPE) -> Result<IMFMediaEvent> {
    let deadline = std::time::Instant::now() + std::time::Duration::from_secs(3);
    loop {
        match queue.GetEvent(MF_EVENT_FLAG_NO_WAIT) {
            Ok(ev) => {
                ev.GetStatus()?.ok()?;
                assert_eq!(ev.GetType()?, kind.0 as u32);
                return Ok(ev);
            }
            Err(e)
                if e.code() == MF_E_NO_EVENTS_AVAILABLE && std::time::Instant::now() < deadline =>
            {
                std::thread::sleep(std::time::Duration::from_millis(5));
            }
            Err(e) => return Err(e),
        }
    }
}

unsafe fn probe_optional_controls(base: &IMFMediaSourceEx) -> Result<()> {
    use windows::Win32::Media::KernelStreaming::{IKsControl, KSIDENTIFIER};
    let ks: IKsControl = base.cast()?;
    let services: IMFGetService = base.cast()?;
    let mut out = base.as_raw();
    let hr = (services.vtable().GetService)(services.as_raw(), &CLASS, &IKsControl::IID, &mut out);
    assert_eq!(hr, MF_E_UNSUPPORTED_SERVICE);
    assert!(out.is_null());
    let p = KSIDENTIFIER::default();
    let mut returned = u32::MAX;
    let size = std::mem::size_of::<KSIDENTIFIER>() as u32;
    let hr = (ks.vtable().KsProperty)(ks.as_raw(), &p, size, null_mut(), 0, &mut returned);
    assert_eq!(hr, HRESULT::from_win32(ERROR_SET_NOT_FOUND.0));
    assert_eq!(returned, 0);
    let mut payload = 0x11223344u32;
    let hr = (ks.vtable().KsProperty)(
        ks.as_raw(),
        &p,
        size,
        (&mut payload as *mut u32).cast(),
        4,
        &mut returned,
    );
    assert_eq!(hr, HRESULT::from_win32(ERROR_SET_NOT_FOUND.0));
    assert_eq!(payload, 0x11223344);
    assert_eq!(returned, 0);
    Ok(())
}

unsafe fn exercise(format: u32) -> Result<()> {
    let mut raw = null_mut();
    let iid = IClassFactory::IID;
    assert_eq!(
        DllGetClassObject(&GUID::zeroed(), &iid, &mut raw),
        CLASS_E_CLASSNOTAVAILABLE
    );
    DllGetClassObject(&CLASS, &iid, &mut raw).ok()?;
    let factory = IClassFactory::from_raw(raw);
    assert_eq!(DllCanUnloadNow(), S_FALSE);
    factory.LockServer(true)?;
    let activation: IMFActivate = factory.CreateInstance(None)?;
    factory.LockServer(false)?;
    // The platform can query this flag before supplying activation data.
    assert_eq!(
        activation.GetUINT32(&MF_VIRTUALCAMERA_PROVIDE_ASSOCIATED_CAMERA_SOURCES)?,
        1
    );
    assert_eq!(activation.GetGUID(&MFT_TRANSFORM_CLSID_Attribute)?, CLASS);
    // No physical device is registered with the synthetic source. Both
    // an absent collection and an empty collection must be usable.
    let key = MF_VIRTUALCAMERA_ASSOCIATED_CAMERA_SOURCES;
    assert_eq!(
        activation.GetItemType(&key).unwrap_err().code(),
        MF_E_ATTRIBUTENOTFOUND
    );
    // A standalone source may have no associated cameras. IMFAttributes
    // accepts a null IUnknown even when replacing an existing object.
    activation.SetUnknown(&key, &factory)?;
    assert_eq!(activation.GetUnknown::<IClassFactory>(&key)?, factory);
    activation.SetUnknown(&key, None)?;
    assert_eq!(
        activation.GetUnknown::<IUnknown>(&key).unwrap_err().code(),
        MF_E_INVALIDTYPE
    );
    if format == 4 {
        let empty = MFCreateCollection()?;
        activation.SetUnknown(&key, &empty)?;
    } else if format != 2 {
        activation.DeleteItem(&key)?;
    }
    activation.cast::<IMFAttributes>()?;
    activation.SetUINT32(&FORMAT, format)?;
    activation.SetGUID(&PIPE, &GUID::zeroed())?;
    activation.SetUINT32(&PROCESS, 123)?;
    activation.SetUINT32(&SESSION, 11)?;
    activation.SetString(
        &MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK,
        w!("synthetic-device"),
    )?;
    activation.SetUINT32(&MF_DEVSOURCE_ATTRIBUTE_ENABLE_MS_CAMERA_EFFECTS, 1)?;
    activation.SetGUID(&MFT_TRANSFORM_CLSID_Attribute, &CLASS)?;
    activation.SetString(&MF_DEVSOURCE_ATTRIBUTE_SOURCE_PASSWORD, w!("synthetic"))?;
    let base: IMFMediaSourceEx = activation.ActivateObject()?;
    probe_optional_controls(&base)?;
    base.cast::<IMFMediaEventGenerator>()?;
    let primary: IMFMediaSource = activation.ActivateObject()?;
    assert_eq!(primary.cast::<IUnknown>()?, base.cast::<IUnknown>()?);
    let controller: IMFSampleAllocatorControl = base.cast()?;
    let mut input = 99;
    let mut usage = MFSampleAllocatorUsage_DoesNotAllocate;
    controller.GetAllocatorUsage(0, &mut input, &mut usage)?;
    assert_eq!(usage, MFSampleAllocatorUsage_UsesProvidedAllocator);
    assert_eq!(input, 0);
    usage = MFSampleAllocatorUsage_DoesNotAllocate;
    controller.GetAllocatorUsage(0, null_mut(), &mut usage)?;
    assert_eq!(usage, MFSampleAllocatorUsage_UsesProvidedAllocator);
    assert_eq!(
        controller
            .GetAllocatorUsage(0, null_mut(), null_mut())
            .unwrap_err()
            .code(),
        E_POINTER
    );
    assert_eq!(
        controller
            .GetAllocatorUsage(1, null_mut(), &mut usage)
            .unwrap_err()
            .code(),
        MF_E_INVALIDSTREAMNUMBER
    );
    let public = base.GetSourceAttributes()?;
    if format == 4 {
        assert_eq!(
            public
                .GetUnknown::<IMFCollection>(&key)?
                .GetElementCount()?,
            0
        );
    } else {
        assert_eq!(
            public.GetItemType(&key).unwrap_err().code(),
            MF_E_ATTRIBUTENOTFOUND
        );
        if format == 2 {
            assert_eq!(activation.GetItemType(&key)?, MF_ATTRIBUTE_IUNKNOWN);
        }
    }
    assert_eq!(
        public.GetUINT32(&MF_DEVSOURCE_ATTRIBUTE_ENABLE_MS_CAMERA_EFFECTS)?,
        1
    );
    assert_eq!(public.GetGUID(&MFT_TRANSFORM_CLSID_Attribute)?, CLASS);
    assert_eq!(activation.GetUINT32(&PROCESS)?, 123);
    for key in [
        PIPE,
        PROCESS,
        SESSION,
        FORMAT,
        MF_DEVSOURCE_ATTRIBUTE_SOURCE_PASSWORD,
    ] {
        assert_eq!(
            public.GetItemType(&key).unwrap_err().code(),
            MF_E_ATTRIBUTENOTFOUND
        );
    }
    assert_eq!(
        public.GetStringLength(&MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK)?,
        16
    );
    assert_eq!(
        base.GetStreamAttributes(0)?
            .GetUINT32(&MF_DEVICESTREAM_STREAM_ID)?,
        0
    );
    assert!(base.GetStreamAttributes(2).is_err());
    let pd = base.CreatePresentationDescriptor()?;
    assert_eq!(pd.GetStreamDescriptorCount()?, 1);
    let mut selected = BOOL::default();
    let mut descriptor = None;
    pd.GetStreamDescriptorByIndex(0, &mut selected, &mut descriptor)?;
    let modes = descriptor.unwrap().GetMediaTypeHandler()?;
    let config = wire::Session::from(&activation);
    // Check the initial descriptor before Start or SetCurrentMediaType.
    assert!(selected.as_bool());
    let preferred = modes.GetCurrentMediaType()?;
    // The sample's first advertised media type is also its initial current
    // type. No second, unlisted COM instance during Frame Server discovery.
    let first = modes.GetMediaTypeByIndex(0)?;
    assert_eq!(preferred.cast::<IUnknown>()?, first.cast::<IUnknown>()?);
    if format == 4 {
        assert_eq!(preferred.GetGUID(&MF_MT_SUBTYPE)?, MFVideoFormat_NV12);
        assert_eq!(
            preferred.GetUINT64(&MF_MT_FRAME_SIZE)?,
            (2560u64 << 32) | 1440
        );
        assert_eq!(preferred.GetUINT64(&MF_MT_FRAME_RATE)?, (30u64 << 32) | 1);
        assert_eq!(preferred.GetUINT32(&MF_MT_SAMPLE_SIZE)?, 5_529_600);
        assert_eq!(preferred.GetUINT32(&MF_MT_DEFAULT_STRIDE)?, 2560);
        assert_eq!(preferred.GetUINT32(&MF_MT_AVG_BITRATE)?, 1_327_104_000);
        assert_eq!(modes.GetMediaTypeCount()?, 3);
    }
    match public.GetUnknown::<IMFSensorProfileCollection>(&MF_DEVICEMFT_SENSORPROFILE_COLLECTION) {
        Ok(profiles) => {
            let count = profiles.GetProfileCount();
            assert!(count > 0);
            let mut supported = false;
            for index in 0..count {
                let profile = profiles.GetProfile(index)?;
                supported |= profile.IsMediaTypeSupported(0, &preferred)?.as_bool();
            }
            assert!(supported);
        }
        Err(e) if e.code() == MF_E_ATTRIBUTENOTFOUND => {
            // Plain MF readers can run without the sensor component.
        }
        Err(e) => return Err(e),
    }
    let at = PROPVARIANT::default();
    assert!(base.Start(&pd, &CLASS, &at).is_err());
    pd.DeselectStream(0)?;
    assert!(base.Start(&pd, null(), &at).is_err());
    pd.SelectStream(0)?;
    assert_eq!(modes.GetMediaTypeCount()? as usize, config.modes().count());
    for (cycle, selected) in config.modes().enumerate() {
        let mt = modes.GetMediaTypeByIndex(cycle as u32)?;
        assert_eq!(mt.GetUINT32(&MF_MT_SAMPLE_SIZE)? as usize, selected.bytes());
        modes.SetCurrentMediaType(&mt)?;
        if cycle == 1 {
            let mut raw = null_mut();
            MFCreateVideoSampleAllocatorEx(&IMFVideoSampleAllocator::IID, &mut raw)?;
            let alloc = IMFVideoSampleAllocator::from_raw(raw);
            controller.SetDefaultAllocator(0, &alloc)?;
        }
        base.Start(&pd, null(), &at)?;
        let add = event(
            &base,
            if cycle == 0 {
                MENewStream
            } else {
                MEUpdatedStream
            },
        )?;
        let stream: IMFMediaStream2 = IUnknown::try_from(&add.GetValue()?)?.cast()?;
        assert_eq!(
            stream.GetMediaSource()?.cast::<IUnknown>()?,
            base.cast::<IUnknown>()?
        );
        assert_eq!(stream.GetStreamState()?, MF_STREAM_STATE_RUNNING);
        event(&base, MESourceStarted)?;
        event(&stream, MEStreamStarted)?;
        let mut previous = 0;
        for _ in 0..3 {
            stream.RequestSample(&activation)?;
            let ev = event(&stream, MEMediaSample)?;
            let sample: IMFSample = IUnknown::try_from(&ev.GetValue()?)?.cast()?;
            assert_eq!(sample.GetTotalLength()? as usize, selected.bytes());
            let time = sample.GetSampleTime()?;
            assert!(time > previous);
            previous = time;
            assert_eq!(
                sample.GetSampleDuration()?,
                10_000_000 / i64::from(selected.fps())
            );
            assert_eq!(
                sample.GetUnknown::<IUnknown>(&MFSampleExtension_Token)?,
                activation.cast::<IUnknown>()?
            );
            let buffer = sample.GetBufferByIndex(0)?;
            let mut start = null_mut();
            buffer.Lock(&mut start, None, None)?;
            assert_eq!((*start, *start.add(selected.bytes() * 2 / 3)), (16, 128));
            buffer.Unlock()?;
        }
        base.Stop()?;
        event(&base, MESourceStopped)?;
        event(&stream, MEStreamStopped)?;
        assert!(stream.RequestSample(None).is_err());
        assert_eq!(stream.GetStreamState()?, MF_STREAM_STATE_STOPPED);
    }
    activation.ShutdownObject()?;
    assert!(base.CreatePresentationDescriptor().is_err());
    // Detach transfers ownership of shutdown to the caller. A subsequent
    // ShutdownObject on the activation must not invalidate that source.
    let detached: IMFMediaSourceEx = activation.ActivateObject()?;
    activation.DetachObject()?;
    activation.ShutdownObject()?;
    assert!(detached.CreatePresentationDescriptor().is_ok());
    detached.Shutdown()?;
    Ok(())
}

unsafe fn integer_transport() -> Result<()> {
    let attrs = attributes(9)?;
    attrs.SetUINT32(&PROCESS, 123)?;
    attrs.SetUINT32(&SESSION, 3)?;
    attrs.SetUINT32(&FORMAT, 4)?;
    let expected = GUID::from_u128(0x00112233_4455_6677_8899_aabbccddeeff);
    for (i, key) in WORDS.iter().enumerate() {
        assert!(!wire::Session::from(&attrs).valid());
        attrs.SetUINT32(key, (expected.to_u128() >> (96 - 32 * i)) as u32)?;
    }
    let session = wire::Session::from(&attrs);
    assert!(session.accepts(123, 3));
    assert_eq!(session.id, expected);
    assert_eq!(session.dimensions(), (2560, 1440));
    assert!(!session.accepts(123, 4));
    attrs.SetUnknown(&MF_VIRTUALCAMERA_ASSOCIATED_CAMERA_SOURCES, None)?;
    attrs.SetUnknown(
        &MF_DEVICEMFT_SENSORPROFILE_COLLECTION,
        &MFCreateCollection()?,
    )?;
    let source = source::create(&attrs)?;
    assert_eq!(
        attrs.GetItemType(&MF_DEVICEMFT_SENSORPROFILE_COLLECTION)?,
        MF_ATTRIBUTE_IUNKNOWN
    );
    let public = source.GetSourceAttributes()?;
    assert_eq!(public.GetCount()?, 2);
    for store in [public.clone(), source.GetStreamAttributes(0)?] {
        assert_eq!(store.GetUINT32(&MF_SA_D3D_AWARE)?, 0);
        assert_eq!(store.GetUINT32(&MF_SA_D3D11_AWARE)?, 0);
    }
    probe_optional_controls(&source)?;
    let pd = source.CreatePresentationDescriptor()?;
    let mut selected = BOOL::default();
    let mut descriptor = None;
    pd.GetStreamDescriptorByIndex(0, &mut selected, &mut descriptor)?;
    let descriptor = descriptor.unwrap();
    assert!(selected.as_bool());
    assert_eq!(
        source.GetStreamAttributes(0)?.cast::<IUnknown>()?,
        descriptor.cast::<IUnknown>()?
    );
    let modes = descriptor.GetMediaTypeHandler()?;
    assert_eq!(modes.GetMediaTypeCount()?, 1);
    assert_eq!(
        modes.GetMediaTypeByIndex(0)?.GetGUID(&MF_MT_SUBTYPE)?,
        MFVideoFormat_NV12
    );
    assert_eq!(
        modes.GetMediaTypeByIndex(1).unwrap_err().code(),
        MF_E_NO_MORE_TYPES
    );
    assert_eq!(
        modes.GetCurrentMediaType()?.GetUINT64(&MF_MT_FRAME_SIZE)?,
        (2560u64 << 32) | 1440
    );
    for key in WORDS {
        assert_eq!(
            public.GetItemType(&key).unwrap_err().code(),
            MF_E_ATTRIBUTENOTFOUND
        );
    }
    // A caller cannot supply a different size through another presentation.
    let lower = MFCreateMediaType()?;
    lower.SetGUID(&MF_MT_MAJOR_TYPE, &MFMediaType_Video)?;
    lower.SetGUID(&MF_MT_SUBTYPE, &MFVideoFormat_NV12)?;
    lower.SetUINT64(&MF_MT_FRAME_SIZE, (1280u64 << 32) | 720)?;
    lower.SetUINT64(&MF_MT_FRAME_RATE, (30u64 << 32) | 1)?;
    let pin = MFCreateStreamDescriptor(0, &[Some(lower.clone())])?;
    pin.GetMediaTypeHandler()?.SetCurrentMediaType(&lower)?;
    let foreign = MFCreatePresentationDescriptor(Some(&[Some(pin)]))?;
    foreign.SelectStream(0)?;
    assert_eq!(
        source
            .Start(&foreign, null(), &PROPVARIANT::default())
            .unwrap_err()
            .code(),
        MF_E_INVALIDMEDIATYPE
    );
    source.Shutdown()?;
    for format in 0..=6 {
        attrs.SetUINT32(&FORMAT, format)?;
        let config = wire::Session::from(&attrs);
        let source = source::create(&attrs)?;
        let pd = source.CreatePresentationDescriptor()?;
        let mut desc = None;
        pd.GetStreamDescriptorByIndex(0, &mut selected, &mut desc)?;
        let modes = desc.unwrap().GetMediaTypeHandler()?;
        assert_eq!(modes.GetMediaTypeCount()?, 1);
        let mt = modes.GetMediaTypeByIndex(0)?;
        let (w, h) = config.dimensions();
        assert_eq!(
            mt.GetUINT64(&MF_MT_FRAME_SIZE)?,
            (u64::from(w) << 32) | u64::from(h)
        );
        assert_eq!(
            mt.GetUINT64(&MF_MT_FRAME_RATE)?,
            (u64::from(config.fps()) << 32) | 1
        );
        source.Shutdown()?;
    }
    attrs.SetGUID(&PIPE, &expected)?;
    assert!(!wire::Session::from(&attrs).valid());
    attrs.DeleteItem(&PIPE)?;
    attrs.SetGUID(&WORDS[2], &expected)?;
    assert!(!wire::Session::from(&attrs).valid());
    Ok(())
}

#[test]
fn source_session_no_registration() {
    unsafe {
        CoInitializeEx(None, COINIT_MULTITHREADED).ok().unwrap();
        MFStartup(MF_VERSION, MFSTARTUP_FULL).unwrap();
        let result = integer_transport().and_then(|_| (0..=6).try_for_each(|id| exercise(id)));
        MFShutdown().unwrap();
        CoUninitialize();
        result.unwrap();
        assert_eq!(DllCanUnloadNow(), S_OK);
    }
}

// A real local pipe and a synthetic frame. This exercises the ACL-neutral
// wire protocol only, without invoking COM registration or a camera service.
#[test]
fn frame_transfer_discards_short_reply() {
    use windows::Win32::{
        Storage::FileSystem::{
            ReadFile, WriteFile, FILE_FLAG_FIRST_PIPE_INSTANCE, PIPE_ACCESS_DUPLEX,
        },
        System::{
            Com::CoCreateGuid,
            Pipes::{CreateNamedPipeW, PIPE_REJECT_REMOTE_CLIENTS, PIPE_TYPE_BYTE},
            RemoteDesktop::ProcessIdToSessionId,
        },
    };
    unsafe {
        let mut session = 0;
        ProcessIdToSessionId(std::process::id(), &mut session).unwrap();
        // Noninteractive Windows CI agents run in session 0. Production
        // rejects them unconditionally, even if they know a pipe name.
        let config = wire::Session {
            id: CoCreateGuid().unwrap(),
            process: std::process::id(),
            user_session: session,
            format: 0,
        };
        if session == 0 {
            assert!(!config.valid());
            return;
        }
        let pipe = CreateNamedPipeW(
            &config.path(),
            PIPE_ACCESS_DUPLEX | FILE_FLAG_FIRST_PIPE_INSTANCE,
            PIPE_TYPE_BYTE | PIPE_REJECT_REMOTE_CLIENTS,
            1,
            65536,
            4096,
            0,
            None,
        );
        assert!(!pipe.is_invalid());
        let client = std::thread::spawn(move || {
            let mut reader = wire::Reader::new(config);
            let mut dst = vec![0; config.bytes()];
            reader.fill(&mut dst);
            assert!(dst.iter().all(|v| *v == 88));
            reader.fill(&mut dst);
            let y = dst.len() * 2 / 3;
            assert!(dst[..y].iter().all(|v| *v == 16));
            assert!(dst[y..].iter().all(|v| *v == 128));
        });
        let data = vec![88; config.bytes()];
        let response = (|| -> Result<()> {
            let mut n = 0;
            let mut request = [0];
            // Avoid an indefinite synchronous wait on a misconfigured client.
            let until = std::time::Instant::now() + std::time::Duration::from_secs(2);
            for len in [data.len(), 1024] {
                loop {
                    let mut available = 0;
                    let check = windows::Win32::System::Pipes::PeekNamedPipe(
                        pipe,
                        None,
                        0,
                        None,
                        Some(&mut available),
                        None,
                    );
                    if check.is_ok() && available != 0 {
                        break;
                    }
                    if std::time::Instant::now() >= until {
                        return Err(E_FAIL.into());
                    }
                    std::thread::sleep(std::time::Duration::from_millis(1));
                }
                ReadFile(pipe, Some(&mut request), Some(&mut n), None)?;
                assert_eq!((request, n), ([1], 1));
                WriteFile(pipe, Some(&data[..len]), Some(&mut n), None)?;
                assert_eq!(n as usize, len);
            }
            Ok(())
        })();
        CloseHandle(pipe).unwrap();
        response.unwrap();
        client.join().unwrap();
    }
}
