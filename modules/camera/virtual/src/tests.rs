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
    activation.SetUINT32(&FORMAT, format)?;
    activation.SetGUID(&PIPE, &GUID::zeroed())?;
    activation.SetUINT32(&PROCESS, 123)?;
    activation.SetUINT32(&SESSION, 11)?;
    activation.SetString(
        &MF_DEVSOURCE_ATTRIBUTE_SOURCE_TYPE_VIDCAP_SYMBOLIC_LINK,
        w!("synthetic-device"),
    )?;
    let base: IMFMediaSourceEx = activation.ActivateObject()?;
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
    for key in [PIPE, PROCESS, SESSION, FORMAT] {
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
    let at = PROPVARIANT::default();
    assert!(base.Start(&pd, &CLASS, &at).is_err());
    pd.DeselectStream(0)?;
    assert!(base.Start(&pd, null(), &at).is_err());
    pd.SelectStream(0)?;
    let mut selected = BOOL::default();
    let mut descriptor = None;
    pd.GetStreamDescriptorByIndex(0, &mut selected, &mut descriptor)?;
    let modes = descriptor.unwrap().GetMediaTypeHandler()?;
    let config = wire::Session::from(&activation);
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

#[test]
fn source_session_no_registration() {
    unsafe {
        CoInitializeEx(None, COINIT_MULTITHREADED).ok().unwrap();
        MFStartup(MF_VERSION, MFSTARTUP_FULL).unwrap();
        let result = [2, 6, 5].into_iter().try_for_each(|id| exercise(id));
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
