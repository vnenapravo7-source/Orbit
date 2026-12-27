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
const ALTERNATE: &str = "sTools.CameraSource.B.dll";

// Only the two embedded paths are valid COM targets. A running Windows
// Frame Server can retain a mapped DLL after the last client disconnects.
// Publishing the other slot never replaces a mapped executable in place.
fn slots(dir: &str) -> [String; 2] {
    [format!(r"{dir}\{SOURCE}"), format!(r"{dir}\{ALTERNATE}")]
}

static STAGE: std::sync::atomic::AtomicI32 = std::sync::atomic::AtomicI32::new(0);
fn stage(code: i32) {
    STAGE.store(code, std::sync::atomic::Ordering::Relaxed);
}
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
fn acl_parts(sd: PSECURITY_DESCRIPTOR) -> Result<(PSID, *mut ACL)> {
    let (mut owner, mut acl) = (PSID::default(), null_mut());
    let (mut present, mut defaulted) = (FALSE, FALSE);
    unsafe {
        GetSecurityDescriptorOwner(sd, &mut owner, &mut defaulted)?;
        GetSecurityDescriptorDacl(sd, &mut present, &mut acl, &mut defaulted)?;
    }
    require(present.as_bool() && !owner.0.is_null() && !acl.is_null())?;
    Ok((owner, acl))
}
fn verify_descriptor(sd: PSECURITY_DESCRIPTOR, folder: bool) -> Result<()> {
    let (owner, acl) = acl_parts(sd)?;
    unsafe {
        let (mut flags, mut revision) = (0, 0);
        GetSecurityDescriptorControl(sd, &mut flags, &mut revision)?;
        require(
            flags & SE_DACL_PROTECTED.0 != 0
                && IsWellKnownSid(owner, WinBuiltinAdministratorsSid).as_bool(),
        )?;
        require((*acl).AceCount == 4)?;
        let mut rights = 0;
        // Exact effective entries, never inherited or inherit-only.
        let expected_flags = if folder {
            (OBJECT_INHERIT_ACE.0 | CONTAINER_INHERIT_ACE.0) as u8
        } else {
            0
        };
        for i in 0..4 {
            let mut raw = null_mut::<c_void>();
            GetAce(acl, i, &mut raw)?;
            require(!raw.is_null())?;
            let ace = &*raw.cast::<ACCESS_ALLOWED_ACE>();
            require(
                ace.Header.AceType == 0
                    && ace.Header.AceFlags == expected_flags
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
const ACL_INFO: OBJECT_SECURITY_INFORMATION =
    OBJECT_SECURITY_INFORMATION(OWNER_SECURITY_INFORMATION.0 | DACL_SECURITY_INFORMATION.0);
const SET_SECURITY: u32 = READ_CONTROL.0 | WRITE_DAC.0 | WRITE_OWNER.0;
fn protected(path: &str, folder: bool) -> Result<()> {
    let mut sd = PSECURITY_DESCRIPTOR::default();
    unsafe {
        GetNamedSecurityInfoW(
            &HSTRING::from(path),
            SE_FILE_OBJECT,
            ACL_INFO,
            None,
            None,
            None,
            None,
            &mut sd,
        )
        .ok()?;
    }
    let security = Security(sd);
    verify_descriptor(security.0, folder)
}
fn handle_security(handle: HANDLE) -> Result<Security> {
    let mut sd = PSECURITY_DESCRIPTOR::default();
    unsafe {
        GetSecurityInfo(
            handle,
            SE_FILE_OBJECT,
            ACL_INFO,
            None,
            None,
            None,
            None,
            Some(&mut sd),
        )
        .ok()?;
    }
    Ok(Security(sd))
}
// Only for a new object (CreateDirectoryW success or CREATE_NEW). Never
// change rights on objects discovered during an update or uninstall.
fn seal_new(handle: HANDLE, desired: &Security, folder: bool) -> Result<()> {
    let mut info = BY_HANDLE_FILE_INFORMATION::default();
    unsafe {
        GetFileInformationByHandle(handle, &mut info)?;
    }
    require(
        info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT.0 == 0
            && (info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY.0 != 0) == folder
            && (folder || info.nNumberOfLinks == 1),
    )?;
    let actual = handle_security(handle)?;
    if verify_descriptor(actual.0, folder).is_ok() {
        return Ok(());
    }
    // Some volumes assign a default owner or add inherited entries on create.
    // Request exactly the original protected descriptor on the same handle.
    verify_descriptor(desired.0, folder)?;
    let (owner, acl) = acl_parts(desired.0)?;
    unsafe {
        SetSecurityInfo(
            handle,
            SE_FILE_OBJECT,
            ACL_INFO | PROTECTED_DACL_SECURITY_INFORMATION,
            Some(owner),
            None,
            Some(acl),
            None,
        )
        .ok()?;
    }
    let confirmed = handle_security(handle)?;
    verify_descriptor(confirmed.0, folder)
}
fn seal_new_directory(dir: &str, desired: &Security) -> Result<()> {
    unsafe {
        let handle = CreateFileW(
            &HSTRING::from(dir),
            SET_SECURITY,
            FILE_SHARE_READ | FILE_SHARE_WRITE,
            None,
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT,
            None,
        )?;
        let result = seal_new(handle, desired, true);
        CloseHandle(handle)?;
        result
    }
}
struct Key(HKEY);
impl Key {
    fn open(root: HKEY, key: &str, write: bool) -> Result<Self> {
        let mut result = HKEY::default();
        unsafe {
            RegOpenKeyExW(
                root,
                &HSTRING::from(key),
                Some(REG_OPTION_OPEN_LINK.0),
                KEY_READ | KEY_WOW64_64KEY | if write { KEY_SET_VALUE } else { KEY_READ },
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
            GENERIC_WRITE.0 | SET_SECURITY | DELETE.0,
            FILE_SHARE_MODE(0),
            Some(&security.attributes()),
            CREATE_NEW,
            FILE_FLAG_OPEN_REPARSE_POINT,
            None,
        )?;
        let mut bytes = 0;
        let result = seal_new(handle, &security, false)
            .and_then(|_| WriteFile(handle, Some(DLL), Some(&mut bytes), None))
            .and_then(|_| require(bytes as usize == DLL.len()))
            .and_then(|_| FlushFileBuffers(handle));
        // Delete a failed write through its own handle. A partial unsecured
        // inactive slot must not block a later retry or point at a new path.
        let rollback = if result.is_err() {
            let disposition = FILE_DISPOSITION_INFO { DeleteFile: true };
            SetFileInformationByHandle(
                handle,
                FileDispositionInfo,
                std::ptr::addr_of!(disposition).cast(),
                size_of::<FILE_DISPOSITION_INFO>() as u32,
            )
        } else {
            Ok(())
        };
        CloseHandle(handle)?;
        rollback?;
        result?;
    }
    path_check(file, false)?;
    protected(file, false)?;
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
    stage(2);
    let security = Security::new(FOLDER)?;
    // Never adopt or write into a pre-existing directory.
    unsafe {
        CreateDirectoryW(&HSTRING::from(dir), Some(&security.attributes()))?;
    }
    let mut wrote = false;
    let result = (|| {
        path_check(dir, true)?;
        seal_new_directory(dir, &security)?;
        protected(dir, true)?;
        stage(5);
        write_dll(file)?;
        wrote = true;
        stage(6);
        register(file)
    })();
    if result.is_err() {
        if wrote {
            fs::remove_file(file)?;
        }
        fs::remove_dir(dir)?;
    }
    result
}
struct Registration {
    key: Key,
    server: Key,
    selected: usize,
}

fn registered(dir: &str, files: &[String; 2], write: bool) -> Result<Registration> {
    stage(1);
    let key = Key::open(HKEY_LOCAL_MACHINE, CLASS, false)?;
    key.matches("", MARKER)?;
    key.shape(1, 1)?;
    let server = Key::open(key.0, SUB, write)?;
    server.matches("ThreadingModel", "Both")?;
    server.shape(0, 2)?;
    // The alternate name is longer, so try it first. Accept exact REG_SZ
    // values only, including the terminator. Never use a registry path for IO.
    let selected = if server.matches("", &files[1]).is_ok() {
        1
    } else {
        server.matches("", &files[0])?;
        0
    };
    stage(2);
    path_check(dir, true)?;
    protected(dir, true)?;
    stage(3);
    for entry in fs::read_dir(dir)? {
        let name = entry?.file_name();
        require(name == SOURCE || name == ALTERNATE)?;
    }
    for file in files {
        if Path::new(file).try_exists()? {
            path_check(file, false)?;
            protected(file, false)?;
        }
    }
    Ok(Registration {
        key,
        server,
        selected,
    })
}

fn matches_payload(file: &str) -> Result<bool> {
    if !Path::new(file).try_exists()? {
        return Ok(false);
    }
    path_check(file, false)?;
    Ok(fs::metadata(file)?.len() == DLL.len() as u64 && fs::read(file)? == DLL)
}
fn update(dir: &str) -> Result<()> {
    let files = slots(dir);
    let reg = registered(dir, &files, true)?;
    let file = &files[1 - reg.selected];
    // Never delete or rewrite the live DLL. An interrupted previous attempt
    // may already have written the other, ACL-verified copy before publication.
    stage(4);
    if matches_payload(&files[reg.selected])? {
        stage(6);
        return reg.server.matches("", &files[reg.selected]);
    }
    if !matches_payload(file)? {
        if Path::new(file).try_exists()? {
            fs::remove_file(file)?;
        }
        stage(5);
        write_dll(file)?;
    }
    stage(6);
    reg.server.matches("", &files[reg.selected])?;
    reg.server.set("", file)
}
fn remove(dir: &str) -> Result<()> {
    let files = slots(dir);
    let reg = registered(dir, &files, false)?;
    stage(4);
    for slot in [1 - reg.selected, reg.selected] {
        let file = &files[slot];
        if Path::new(file).try_exists()? {
            fs::remove_file(file)?;
        }
    }
    stage(6);
    drop(reg.server);
    erase(reg.key.0, SUB)?;
    drop(reg.key);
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
    stage(2);
    let (dir, file) = paths()?;
    match command {
        Operation::Install => install(&dir, &file),
        Operation::Update => update(&dir),
        Operation::Remove => remove(&dir),
    }
}
fn diagnostic(step: i32, code: HRESULT) -> i32 {
    if step != 0 && code == E_ACCESSDENIED {
        0x5300 + step
    } else {
        code.0
    }
}
fn main() {
    if let Err(e) = run() {
        let step = STAGE.load(std::sync::atomic::Ordering::Relaxed);
        std::process::exit(diagnostic(step, e.code()));
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn access_denied_reports_stage_only() {
        assert_eq!(diagnostic(0, E_ACCESSDENIED), E_ACCESSDENIED.0);
        for step in 1..=6 {
            assert_eq!(diagnostic(step, E_ACCESSDENIED), 0x5300 + step);
            assert_eq!(diagnostic(step, E_INVALIDARG), E_INVALIDARG.0);
        }
    }

    #[test]
    fn exact_owner_and_effective_acl() {
        for (text, folder) in [(ACCESS, false), (FOLDER, true)] {
            let security = Security::new(text).unwrap();
            assert!(verify_descriptor(security.0, folder).is_ok());
            assert!(verify_descriptor(security.0, !folder).is_err());
        }
        for text in [
            w!("O:BUG:BAD:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;FRFX;;;BU)(A;;FRFX;;;LS)"),
            w!("O:BAG:BAD:(A;;FA;;;BA)(A;;FA;;;SY)(A;;FRFX;;;BU)(A;;FRFX;;;LS)"),
            w!("O:BAG:BAD:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;FA;;;BU)(A;;FRFX;;;LS)"),
            w!("O:BAG:BAD:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;FRFX;;;BU)(A;;FRFX;;;BU)"),
            w!("O:BAG:BAD:P(A;;FA;;;BA)(A;;FA;;;SY)(A;;FRFX;;;BU)(A;OIIO;FRFX;;;LS)"),
        ] {
            let security = Security::new(text).unwrap();
            assert!(verify_descriptor(security.0, false).is_err());
        }
    }
    #[test]
    fn immutable_payload_and_verbs() {
        let files = slots(r"C:\Program Files\sTools Camera");
        assert_ne!(files[0], files[1]);
        assert!(files[1].len() > files[0].len());
        assert_eq!(
            files[0],
            r"C:\Program Files\sTools Camera\sTools.CameraSource.dll"
        );
        assert_eq!(
            files[1],
            r"C:\Program Files\sTools Camera\sTools.CameraSource.B.dll"
        );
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
