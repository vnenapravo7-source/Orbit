//! In-process Media Foundation source for Windows 11 Camera Frame Server.
//! The source never opens a capture device, file or URL. It can only read
//! fixed-size NV12 frames from the explicitly started sTools camera session.
#![allow(non_snake_case)]
use std::ffi::c_void;
use std::ptr::null_mut;
use std::sync::atomic::{AtomicUsize, Ordering};
use std::sync::{Mutex, MutexGuard};
use windows::core::*;
use windows::Win32::Foundation::*;
use windows::Win32::Media::MediaFoundation::*;
use windows::Win32::System::Com::{
    IClassFactory, IClassFactory_Impl, StructuredStorage::PROPVARIANT,
};

mod attributes;
mod direct;
mod profiles;
mod sender;
mod source;
mod wire;

const CLASS: GUID = GUID::from_u128(0x8073f0cf_c152_4ff2_b4b5_176f0cb289a4);
const PIPE: GUID = GUID::from_u128(0x98f79cd3_346f_478d_8a29_e00742bb3ce8);
// The alternative Windows registration carries the entire nonce as four
// UINT32s. Do not mix encodings, truncate, or guess a missing word.
const WORDS: [GUID; 4] = [
    GUID::from_u128(0x6beef6ba_ddbf_420a_91e1_49c4bc1e3582),
    GUID::from_u128(0xc9f36044_c1e6_4e27_8702_57cd157a40f3),
    GUID::from_u128(0xb9b74d83_04a1_425c_8734_673e4e6cb6a2),
    GUID::from_u128(0x11d6007e_dcc7_4892_a9ab_074ce75a78a6),
];
const PROCESS: GUID = GUID::from_u128(0xe273a436_76f0_4475_b0dd_621434491c4b);
const SESSION: GUID = GUID::from_u128(0x3daa89c3_abc0_4809_9c19_f78c3b44dcd4);
const FORMAT: GUID = GUID::from_u128(0x42828700_b8a9_43f8_80b1_019df56a68e8);
static USERS: AtomicUsize = AtomicUsize::new(0);
static LOCKS: AtomicUsize = AtomicUsize::new(0);

/// Kept as the final field in every COM class and in the delivery worker.
struct Lifetime;
impl Lifetime {
    fn new() -> Self {
        USERS.fetch_add(1, Ordering::AcqRel);
        Self
    }
}
impl Drop for Lifetime {
    fn drop(&mut self) {
        USERS.fetch_sub(1, Ordering::AcqRel);
    }
}

fn guard<T>(value: &Mutex<T>) -> Result<MutexGuard<'_, T>> {
    value.lock().map_err(|_| Error::from_hresult(E_UNEXPECTED))
}
fn attributes(n: u32) -> Result<IMFAttributes> {
    let mut store = None;
    unsafe {
        MFCreateAttributes(&mut store, n)?;
    }
    store.ok_or_else(|| E_OUTOFMEMORY.into())
}

#[no_mangle]
pub extern "system" fn DllCanUnloadNow() -> HRESULT {
    if USERS.load(Ordering::Acquire) == 0 && LOCKS.load(Ordering::Acquire) == 0 {
        S_OK
    } else {
        S_FALSE
    }
}

/// # Safety
/// Standard COM factory ABI. Input GUIDs and the output pointer must be valid.
#[no_mangle]
pub unsafe extern "system" fn DllGetClassObject(
    class: *const GUID,
    iid: *const GUID,
    out: *mut *mut c_void,
) -> HRESULT {
    if out.is_null() {
        return E_POINTER;
    }
    *out = null_mut();
    if iid.is_null() || class.is_null() {
        return E_POINTER;
    }
    if *class != CLASS && *class != direct::CLASS {
        return CLASS_E_CLASSNOTAVAILABLE;
    }
    let factory: IClassFactory = Factory(*class, Lifetime::new()).into();
    factory.query(iid, out)
}

#[implement(IClassFactory)]
struct Factory(GUID, Lifetime);
impl IClassFactory_Impl for Factory_Impl {
    fn CreateInstance(
        &self,
        outer: Ref<IUnknown>,
        iid: *const GUID,
        out: *mut *mut c_void,
    ) -> Result<()> {
        if out.is_null() || iid.is_null() {
            return Err(E_POINTER.into());
        }
        unsafe {
            *out = null_mut();
        }
        if !outer.is_null() {
            return Err(CLASS_E_NOAGGREGATION.into());
        }
        if self.0 == direct::CLASS {
            return unsafe { direct::create()?.query(iid, out).ok() };
        }
        // Frame Server can inspect IMFActivate before copying session
        // attributes. Initialize it before exposing any COM interface.
        // No physical camera is associated or opened by this source.
        let store = attributes(7)?;
        unsafe {
            // Same activation contract as Microsoft's SimpleMediaSource.
            // The publisher never calls AddDeviceSourceInfo. A supplied
            // collection is metadata only. Never activate hardware here.
            store.SetUINT32(&MF_VIRTUALCAMERA_PROVIDE_ASSOCIATED_CAMERA_SOURCES, 1)?;
            store.SetGUID(&MFT_TRANSFORM_CLSID_Attribute, &CLASS)?;
        }
        let camera: IMFActivate = Activation {
            store,
            active: Mutex::new(None),
            _life: Lifetime::new(),
        }
        .into();
        unsafe { camera.query(iid, out).ok() }
    }
    fn LockServer(&self, lock: BOOL) -> Result<()> {
        if lock.as_bool() {
            LOCKS.fetch_add(1, Ordering::AcqRel);
        } else if LOCKS
            .fetch_update(Ordering::AcqRel, Ordering::Acquire, |n| n.checked_sub(1))
            .is_err()
        {
            return Err(E_UNEXPECTED.into());
        }
        Ok(())
    }
}

#[implement(IMFActivate)]
struct Activation {
    store: IMFAttributes,
    active: Mutex<Option<IMFMediaSourceEx>>,
    _life: Lifetime,
}
impl IMFActivate_Impl for Activation_Impl {
    fn ActivateObject(&self, iid: *const GUID, out: *mut *mut c_void) -> Result<()> {
        if out.is_null() || iid.is_null() {
            return Err(E_POINTER.into());
        }
        unsafe {
            *out = null_mut();
        }
        let mut active = guard(&self.active)?;
        if active.is_none() {
            *active = Some(source::create(&self.store)?);
        }
        let base = active.as_ref().ok_or(E_UNEXPECTED)?;
        unsafe { base.query(iid, out).ok() }
    }
    fn ShutdownObject(&self) -> Result<()> {
        let active = guard(&self.active)?.take();
        if let Some(base) = active {
            unsafe {
                base.Shutdown()?;
            }
        }
        Ok(())
    }
    fn DetachObject(&self) -> Result<()> {
        guard(&self.active)?.take();
        Ok(())
    }
}

#[cfg(test)]
mod tests;
