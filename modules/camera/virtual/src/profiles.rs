//! Windows camera profiles are provided by the sensor component. Plain
//! Media Foundation readers may also instantiate the source on a machine
//! without that component, where the normal media type list still applies.
use super::*;
use windows::Win32::{
    Media::KernelStreaming::{KSCAMERAPROFILE_HighFrameRate, KSCAMERAPROFILE_Legacy},
    System::LibraryLoader::{GetProcAddress, LoadLibraryExW, LOAD_LIBRARY_SEARCH_SYSTEM32},
};

pub struct Profiles(HMODULE);
impl Drop for Profiles {
    fn drop(&mut self) {
        unsafe {
            let _ = FreeLibrary(self.0);
        }
    }
}
type Collection = unsafe extern "system" fn(*mut *mut c_void) -> HRESULT;
type Profile = unsafe extern "system" fn(*const GUID, u32, PCWSTR, *mut *mut c_void) -> HRESULT;
pub fn attach(source: &IMFAttributes, fast: bool) -> Result<Option<Profiles>> {
    unsafe {
        let dll = match LoadLibraryExW(w!("mfsensorgroup.dll"), None, LOAD_LIBRARY_SEARCH_SYSTEM32)
        {
            Ok(m) => Profiles(m),
            Err(e) if e.code() == HRESULT::from_win32(ERROR_MOD_NOT_FOUND.0) => return Ok(None),
            Err(e) => return Err(e),
        };
        // Exact ABI from mfsensorgroup.h. Retain the library at least as
        // long as the source attributes and their collection are in use.
        let collection: Collection = std::mem::transmute(
            GetProcAddress(dll.0, s!("MFCreateSensorProfileCollection")).ok_or(E_NOINTERFACE)?,
        );
        let create: Profile = std::mem::transmute(
            GetProcAddress(dll.0, s!("MFCreateSensorProfile")).ok_or(E_NOINTERFACE)?,
        );
        let mut raw = null_mut();
        collection(&mut raw).ok()?;
        if raw.is_null() {
            return Err(E_UNEXPECTED.into());
        }
        let profiles = IMFSensorProfileCollection::from_raw(raw);
        let filters = [
            (KSCAMERAPROFILE_Legacy, w!("((RES==;FRT<=30,1;SUT==))")),
            (
                KSCAMERAPROFILE_HighFrameRate,
                w!("((RES==;FRT>=60,1;SUT==))"),
            ),
        ];
        for (kind, rule) in filters.into_iter().take(if fast { 2 } else { 1 }) {
            let mut raw = null_mut();
            create(&kind, 0, PCWSTR::null(), &mut raw).ok()?;
            if raw.is_null() {
                return Err(E_UNEXPECTED.into());
            }
            let profile = IMFSensorProfile::from_raw(raw);
            profile.AddProfileFilter(0, rule)?;
            profiles.AddProfile(&profile)?;
        }
        source.SetUnknown(&MF_DEVICEMFT_SENSORPROFILE_COLLECTION, &profiles)?;
        Ok(Some(dll))
    }
}
