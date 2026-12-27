//! Only this tiny embedded executable is run elevated. It accepts a verb,
//! never a path, URL, DLL, CLSID, registry value, or user-supplied payload.
#![windows_subsystem = "windows"]
use std::{ffi::c_void, fs, mem::size_of, os::windows::fs::MetadataExt, path::Path, ptr::null_mut};
use windows::core::*;
use windows::Win32::{
    Foundation::*,
    Security::{Authorization::*, *},
    Storage::FileSystem::*,
    System::{Com::CoTaskMemFree, Registry::*},
    UI::Shell::{FOLDERID_ProgramFilesX64, SHGetKnownFolderPath, KF_FLAG_DEFAULT},
};

const DLL: &[u8] = include_bytes!(env!("STOOLS_CAMERA_DLL"));
const CLASS: &str = r"SOFTWARE\Classes\CLSID\{8073F0CF-C152-4FF2-B4B5-176F0CB289A4}";
const MARKER: &str = "sTools Camera Source 1";
const SUB: &str = "InprocServer32";
const PRODUCT: &str = "sTools Camera";
const SOURCE: &str = "sTools.CameraSource.dll";
// Neither the user who requested UAC nor another unprivileged user can
// replace executable code loaded into Frame Server. No inherited write ACEs.
const ACCESS: PCWSTR = w!("O:BAG:BAD:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;FRFX;;;BU)(A;;FRFX;;;LS)");
const FOLDER: PCWSTR =
    w!("O:BAG:BAD:P(A;OICI;FA;;;BA)(A;OICI;FA;;;SY)(A;OICI;FRFX;;;BU)(A;OICI;FRFX;;;LS)");

struct Security(PSECURITY_DESCRIPTOR);
impl Security {
    fn new(text: PCWSTR) -> Result<Self> {
        let mut sd = PSECURITY_DESCRIPTOR::default();
        unsafe {
            ConvertStringSecurityDescriptorToSecurityDescriptorW(
                text,
                SDDL_REVISION_1,
                &mut sd,
                None,
            )?;
        }
        Ok(Self(sd))
    }
    fn attributes(&self) -> SECURITY_ATTRIBUTES {
        SECURITY_ATTRIBUTES {
            nLength: size_of::<SECURITY_ATTRIBUTES>() as u32,
            lpSecurityDescriptor: self.0 .0,
            bInheritHandle: FALSE,
        }
    }
}
impl Drop for Security {
    fn drop(&mut self) {
        unsafe {
            let _ = LocalFree(Some(HLOCAL(self.0 .0)));
        }
    }
}

fn require(condition: bool) -> Result<()> {
    if condition {
        Ok(())
    } else {
        Err(E_ACCESSDENIED.into())
    }
}
fn protected(path: &str) -> Result<()> {
    let mut sd = PSECURITY_DESCRIPTOR::default();
    let mut owner = PSID::default();
    let mut acl = null_mut();
    unsafe {
        GetNamedSecurityInfoW(
            &HSTRING::from(path),
            SE_FILE_OBJECT,
            OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION,
            Some(&mut owner),
            None,
            Some(&mut acl),
            None,
            &mut sd,
        )
        .ok()?;
        let _release = Security(sd);
        let (mut flags, mut revision) = (0, 0);
        GetSecurityDescriptorControl(sd, &mut flags, &mut revision)?;
        require(
            flags & SE_DACL_PROTECTED.0 != 0
                && !acl.is_null()
                && !owner.0.is_null()
                && IsWellKnownSid(owner, WinBuiltinAdministratorsSid).as_bool(),
        )?;
        require((*acl).AceCount == 4)?;
        let mut rights = 0;
        for i in 0..4 {
            let mut raw = null_mut::<c_void>();
            GetAce(acl, i, &mut raw)?;
            require(!raw.is_null())?;
            let ace = &*raw.cast::<ACCESS_ALLOWED_ACE>();
            require(
                ace.Header.AceType == 0
                    && ace.Header.AceSize as usize >= size_of::<ACCESS_ALLOWED_ACE>(),
            )?;
            let sid = PSID(std::ptr::addr_of!(ace.SidStart) as *mut c_void);
            let principal = if IsWellKnownSid(sid, WinBuiltinAdministratorsSid).as_bool() {
                1
            } else if IsWellKnownSid(sid, WinLocalSystemSid).as_bool() {
                2
            } else if IsWellKnownSid(sid, WinBuiltinUsersSid).as_bool() {
                4
            } else if IsWellKnownSid(sid, WinLocalServiceSid).as_bool() {
                8
            } else {
                return Err(E_ACCESSDENIED.into());
            };
            let expected = if principal <= 2 {
                FILE_ALL_ACCESS.0
            } else {
                FILE_GENERIC_READ.0 | FILE_GENERIC_EXECUTE.0
            };
            require(ace.Mask == expected)?;
            rights |= principal;
        }
        require(rights == 15)
    }
}
struct Key(HKEY);
impl Key {
    fn open(root: HKEY, key: &str) -> Result<Self> {
        let mut result = HKEY::default();
        unsafe {
            RegOpenKeyExW(
                root,
                &HSTRING::from(key),
                Some(REG_OPTION_OPEN_LINK.0),
                KEY_READ | KEY_WRITE | KEY_WOW64_64KEY,
                &mut result,
            )
            .ok()?;
        }
        Ok(Self(result))
    }
    fn create(root: HKEY, key: &str) -> Result<Self> {
        let mut result = HKEY::default();
        let mut state = REG_CREATE_KEY_DISPOSITION::default();
        unsafe {
            RegCreateKeyExW(
                root,
                &HSTRING::from(key),
                None,
                PCWSTR::null(),
                REG_OPTION_NON_VOLATILE,
                KEY_READ | KEY_WRITE | KEY_WOW64_64KEY,
                None,
                &mut result,
                Some(&mut state),
            )
            .ok()?;
        }
        let key = Self(result);
        require(state == REG_CREATED_NEW_KEY)?;
        Ok(key)
    }
    fn set(&self, name: &str, text: &str) -> Result<()> {
        let bytes: Vec<_> = text
            .encode_utf16()
            .chain([0])
            .flat_map(u16::to_le_bytes)
            .collect();
        unsafe { RegSetValueExW(self.0, &HSTRING::from(name), None, REG_SZ, Some(&bytes)).ok() }
    }
    fn matches(&self, name: &str, text: &str) -> Result<()> {
        let expected: Vec<_> = text.encode_utf16().chain([0]).collect();
        let mut bytes = vec![0u16; expected.len()];
        let mut size = (bytes.len() * 2) as u32;
        unsafe {
            RegGetValueW(
                self.0,
                PCWSTR::null(),
                &HSTRING::from(name),
                RRF_RT_REG_SZ,
                None,
                Some(bytes.as_mut_ptr().cast()),
                Some(&mut size),
            )
            .ok()?;
        }
        require(bytes == expected && size as usize == expected.len() * 2)
    }
    fn shape(&self, children: u32, values: u32) -> Result<()> {
        let (mut c, mut v) = (0, 0);
        unsafe {
            RegQueryInfoKeyW(
                self.0,
                None,
                None,
                None,
                Some(&mut c),
                None,
                None,
                Some(&mut v),
                None,
                None,
                None,
                None,
            )
            .ok()?;
        }
        require(c == children && v == values)
    }
}
impl Drop for Key {
    fn drop(&mut self) {
        unsafe {
            let _ = RegCloseKey(self.0);
        }
    }
}
fn erase(root: HKEY, item: &str) -> Result<()> {
    unsafe { RegDeleteKeyExW(root, &HSTRING::from(item), KEY_WOW64_64KEY.0, None).ok() }
}

fn path_check(value: &str, folder: bool) -> Result<()> {
    let info = fs::symlink_metadata(value)?;
    require(info.is_dir() == folder && info.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT.0 == 0)
}
fn paths() -> Result<(String, String)> {
    let path = unsafe { SHGetKnownFolderPath(&FOLDERID_ProgramFilesX64, KF_FLAG_DEFAULT, None)? };
    let root = unsafe { path.to_string() };
    unsafe {
        CoTaskMemFree(Some(path.0.cast()));
    }
    let root = root?;
    require(
        root.len() > 3
            && root.as_bytes()[0].is_ascii_alphabetic()
            && &root.as_bytes()[1..3] == b":\\",
    )?;
    path_check(&root, true)?;
    let dir = format!(r"{root}\{PRODUCT}");
    let file = format!(r"{dir}\{SOURCE}");
    Ok((dir, file))
}
fn write_dll(file: &str) -> Result<()> {
    let security = Security::new(ACCESS)?;
    unsafe {
        let handle = CreateFileW(
            &HSTRING::from(file),
            GENERIC_WRITE.0,
            FILE_SHARE_MODE(0),
            Some(&security.attributes()),
            CREATE_NEW,
            FILE_FLAG_OPEN_REPARSE_POINT,
            None,
        )?;
        let mut bytes = 0;
        let result = WriteFile(handle, Some(DLL), Some(&mut bytes), None)
            .and_then(|_| require(bytes as usize == DLL.len()))
            .and_then(|_| FlushFileBuffers(handle));
        CloseHandle(handle)?;
        result?;
    }
    path_check(file, false)?;
    protected(file)?;
    require(fs::read(file)? == DLL)
}
fn register(file: &str) -> Result<()> {
    let key = Key::create(HKEY_LOCAL_MACHINE, CLASS)?;
    let mut nested = false;
    let result = (|| {
        key.set("", MARKER)?;
        let server = Key::create(key.0, SUB)?;
        nested = true;
        server.set("ThreadingModel", "Both")?;
        server.set("", file)
    })();
    if result.is_err() {
        if nested {
            erase(key.0, SUB)?;
        }
        drop(key);
        erase(HKEY_LOCAL_MACHINE, CLASS)?;
    }
    result
}
fn install(dir: &str, file: &str) -> Result<()> {
    let security = Security::new(FOLDER)?;
    // Never adopt or write into a pre-existing directory.
    unsafe {
        CreateDirectoryW(&HSTRING::from(dir), Some(&security.attributes()))?;
    }
    let result = (|| {
        path_check(dir, true)?;
        protected(dir)?;
        write_dll(file)?;
        register(file)
    })();
    if result.is_err() {
        if Path::new(file).try_exists()? {
            fs::remove_file(file)?;
        }
        fs::remove_dir(dir)?;
    }
    result
}
fn registered(dir: &str, file: &str) -> Result<Key> {
    let key = Key::open(HKEY_LOCAL_MACHINE, CLASS)?;
    key.matches("", MARKER)?;
    key.shape(1, 1)?;
    let server = Key::open(key.0, SUB)?;
    server.matches("", file)?;
    server.matches("ThreadingModel", "Both")?;
    server.shape(0, 2)?;
    path_check(dir, true)?;
    protected(dir)?;
    // Never touch user data, unrelated registry entries or extra files.
    for entry in fs::read_dir(dir)? {
        require(entry?.file_name() == SOURCE)?;
    }
    if Path::new(file).try_exists()? {
        path_check(file, false)?;
        protected(file)?;
    }
    Ok(key)
}
fn update(dir: &str, file: &str) -> Result<()> {
    // Secure, fixed Program Files directory. The old, verified registration
    // stays in place. A failed write or sharing violation leaves it untouched.
    let _registration = registered(dir, file)?;
    let staged = format!(r"{file}.{}.new", std::process::id());
    require(!Path::new(&staged).try_exists()?)?;
    let result = (|| {
        write_dll(&staged)?;
        unsafe {
            MoveFileExW(
                &HSTRING::from(&staged),
                &HSTRING::from(file),
                MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH,
            )
        }
    })();
    if result.is_err() && Path::new(&staged).try_exists()? {
        path_check(&staged, false)?;
        fs::remove_file(&staged)?;
    }
    result
}
fn remove(dir: &str, file: &str) -> Result<()> {
    let key = registered(dir, file)?;
    if Path::new(file).try_exists()? {
        fs::remove_file(file)?;
    }
    erase(key.0, SUB)?;
    drop(key);
    erase(HKEY_LOCAL_MACHINE, CLASS)?;
    fs::remove_dir(dir)?;
    Ok(())
}
#[derive(Debug, PartialEq, Eq)]
enum Operation {
    Install,
    Update,
    Remove,
}
fn verb(args: &[String]) -> Result<Operation> {
    if args.len() != 1 {
        return Err(E_INVALIDARG.into());
    }
    match args[0].as_str() {
        "--install" => Ok(Operation::Install),
        "--update" => Ok(Operation::Update),
        "--remove" => Ok(Operation::Remove),
        _ => Err(E_INVALIDARG.into()),
    }
}
fn run() -> Result<()> {
    let command = verb(&std::env::args().skip(1).collect::<Vec<_>>())?;
    let (dir, file) = paths()?;
    match command {
        Operation::Install => install(&dir, &file),
        Operation::Update => update(&dir, &file),
        Operation::Remove => remove(&dir, &file),
    }
}
fn main() {
    if let Err(e) = run() {
        std::process::exit(e.code().0);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn immutable_payload_and_verbs() {
        assert_eq!(&DLL[..2], b"MZ");
        assert!(DLL.len() > 4096 && DLL.len() < 2 * 1024 * 1024);
        assert_eq!(verb(&["--install".into()]).unwrap(), Operation::Install);
        assert_eq!(verb(&["--remove".into()]).unwrap(), Operation::Remove);
        assert_eq!(verb(&["--update".into()]).unwrap(), Operation::Update);
        for v in [
            vec![],
            vec!["other".into()],
            vec!["--install".into(), "file".into()],
            vec!["--update".into(), "file".into()],
            vec!["--remove".into(), "--update".into()],
        ] {
            assert!(verb(&v).is_err());
        }
        assert!(Security::new(ACCESS).is_ok());
        assert!(Security::new(FOLDER).is_ok());
    }
}
