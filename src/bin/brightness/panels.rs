use hub::core::Request;
use std::time::{Duration, Instant};
use windows::{
    core::{w, Error, Result, BSTR, PCWSTR},
    Win32::{
        Foundation::*,
        System::{
            Com::*,
            Ole::{
                SafeArrayGetDim, SafeArrayGetElement, SafeArrayGetElemsize, SafeArrayGetLBound,
                SafeArrayGetUBound,
            },
            Rpc::{RPC_C_AUTHN_WINNT, RPC_C_AUTHZ_NONE},
            Variant::*,
            Wmi::*,
        },
    },
};

unsafe fn property(obj: &IWbemClassObject, name: PCWSTR) -> Result<VARIANT> {
    let mut v = VARIANT::default();
    obj.Get(name, 0, &mut v, None, None)?;
    Ok(v)
}

unsafe fn active(svc: &IWbemServices, class: &str) -> Result<Vec<(String, IWbemClassObject)>> {
    let query = svc.ExecQuery(
        &"WQL".into(),
        &BSTR::from(format!("SELECT * FROM {class} WHERE Active = TRUE")),
        WBEM_FLAG_FORWARD_ONLY | WBEM_FLAG_RETURN_IMMEDIATELY | WBEM_FLAG_ENSURE_LOCATABLE,
        None,
    )?;
    let mut rows = vec![];
    loop {
        let mut entry = [None];
        let mut count = 0;
        let status = query.Next(1500, &mut entry, &mut count);
        status.ok()?;
        if status.0 == WBEM_S_TIMEDOUT.0 {
            return Err(Error::new(
                ERROR_TIMEOUT.to_hresult(),
                "Истекло время ожидания WMI",
            ));
        }
        let Some(obj) = entry[0].take() else { break };
        let Ok(instance) = property(&obj, w!("InstanceName")).and_then(|v| text(&v)) else {
            eprintln!("WMI не вернула имя экземпляра экрана.");
            continue;
        };
        let instance = instance.to_string();
        if !instance.is_empty() {
            rows.push((instance, obj));
        }
    }
    Ok(rows)
}

// WmiMonitorBrightness.Level is a SAFEARRAY of uint8. Do not write a range
// endpoint that a particular embedded panel cannot display.
fn levels(value: &VARIANT) -> Option<Vec<u8>> {
    // SAFETY: check the VARIANT tag, shape, element width and bounds before
    // touching a byte. value owns the SAFEARRAY for the entire call.
    unsafe {
        let variant = &value.Anonymous.Anonymous;
        if variant.vt.0 != (VT_ARRAY.0 | VT_UI1.0) {
            return None;
        }
        let array = variant.Anonymous.parray;
        if array.is_null() || SafeArrayGetDim(array) != 1 || SafeArrayGetElemsize(array) != 1 {
            return None;
        }
        let start = SafeArrayGetLBound(array, 1).ok()?;
        let end = SafeArrayGetUBound(array, 1).ok()?;
        if end < start || end.checked_sub(start)? > 255 {
            return None;
        }
        let mut data = vec![];
        for i in start..=end {
            let mut item = 0u8;
            SafeArrayGetElement(array, &i, std::ptr::addr_of_mut!(item).cast()).ok()?;
            if item <= 100 {
                data.push(item)
            }
        }
        (!data.is_empty()).then_some(data)
    }
}
fn nearest(target: i32, supported: &[u8]) -> i32 {
    let target = target.clamp(0, 100);
    supported
        .iter()
        .copied()
        .filter(|n| *n <= 100)
        .map(i32::from)
        .min_by_key(|n| ((target - n).abs(), *n))
        .unwrap_or(target)
}
fn lookup<'a, T>(items: &'a [(String, T)], id: &str) -> Option<&'a T> {
    let exact = items.iter().find(|(name, _)| name.eq_ignore_ascii_case(id));
    if let Some((_, entry)) = exact {
        return Some(entry);
    }
    let wanted = super::panel_id(id);
    if wanted.is_empty() {
        return None;
    }
    let mut matching = items
        .iter()
        .filter(|(name, _)| super::panel_id(name) == wanted);
    let (_, entry) = matching.next()?;
    matching.next().is_none().then_some(entry)
}

unsafe fn write(svc: &IWbemServices, id: &str, value: i32, end: Instant) -> Result<()> {
    let methods = active(svc, "WmiMonitorBrightnessMethods")?;
    let obj =
        lookup(&methods, id).ok_or_else(|| Error::new(E_FAIL, "Встроенный экран отключён"))?;
    let path = text(&property(obj, w!("__RELPATH"))?)?;
    let mut class = None;
    svc.GetObject(
        &"WmiMonitorBrightnessMethods".into(),
        WBEM_FLAG_RETURN_WBEM_COMPLETE,
        None,
        Some(&mut class),
        None,
    )?;
    let mut signature = None;
    class.ok_or_else(|| Error::from(E_FAIL))?.GetMethod(
        w!("WmiSetBrightness"),
        0,
        &mut signature,
        std::ptr::null_mut(),
    )?;
    let input = signature
        .ok_or_else(|| Error::from(E_FAIL))?
        .SpawnInstance(0)?;
    let level = VARIANT::from(value.clamp(0, 100) as u8);
    input.Put(w!("Brightness"), 0, &level, 0)?;
    input.Put(w!("Timeout"), 0, &VARIANT::from(0i32), 0)?;
    let mut out = None;
    if Instant::now() >= end {
        return Err(Error::new(
            ERROR_TIMEOUT.to_hresult(),
            "Время ожидания WMI истекло",
        ));
    }
    svc.ExecMethod(
        &path,
        &"WmiSetBrightness".into(),
        WBEM_FLAG_RETURN_WBEM_COMPLETE,
        None,
        &input,
        Some(&mut out),
        None,
    )?;
    if let Some(result) = out {
        if number(&property(&result, w!("ReturnValue"))?) != Some(0) {
            return Err(Error::new(E_FAIL, "Не удалось изменить яркость экрана"));
        }
    }
    Ok(())
}

// WMI exposes CurrentBrightness as CIM_UINT8 and ReturnValue as
// CIM_UINT32 (often stored in a signed VT_I4). Read only integral tags.
// This path intentionally does not coerce empty data to 0 via Propsys.
fn number(value: &VARIANT) -> Option<i32> {
    unsafe {
        let record = &value.Anonymous.Anonymous;
        match record.vt {
            VT_UI1 => Some(i32::from(record.Anonymous.bVal)),
            VT_UI2 => Some(i32::from(record.Anonymous.uiVal)),
            VT_UI4 => i32::try_from(record.Anonymous.ulVal).ok(),
            VT_I2 => Some(i32::from(record.Anonymous.iVal)),
            VT_I4 => Some(record.Anonymous.lVal),
            _ => None,
        }
    }
}
fn text(value: &VARIANT) -> Result<BSTR> {
    unsafe {
        let record = &value.Anonymous.Anonymous;
        if record.vt != VT_BSTR {
            return Err(Error::from(DISP_E_TYPEMISMATCH));
        }
        Ok(BSTR::clone(&record.Anonymous.bstrVal))
    }
}
fn percentage(value: &VARIANT) -> Option<i32> {
    number(value).filter(|n| (0..=100).contains(n))
}
unsafe fn read_current(item: &IWbemClassObject) -> Option<i32> {
    percentage(&property(item, w!("CurrentBrightness")).ok()?)
}
unsafe fn query(req: &Request, end: Instant) -> Result<Vec<(String, i32)>> {
    let locator: IWbemLocator = CoCreateInstance(&WbemLocator, None, CLSCTX_INPROC_SERVER)?;
    let empty = BSTR::new();
    let svc =
        locator.ConnectServer(&r"ROOT\WMI".into(), &empty, &empty, &empty, 0, &empty, None)?;
    CoSetProxyBlanket(
        &svc,
        RPC_C_AUTHN_WINNT,
        RPC_C_AUTHZ_NONE,
        None,
        RPC_C_AUTHN_LEVEL_CALL,
        RPC_C_IMP_LEVEL_IMPERSONATE,
        None,
        EOAC_NONE,
    )?;
    let rows = active(&svc, "WmiMonitorBrightness")?;
    if req.action == "set" {
        let requested = req
            .key
            .strip_prefix("panel:")
            .ok_or_else(|| Error::new(E_INVALIDARG, "Не указан экран"))?;
        let panel = lookup(&rows, requested)
            .ok_or_else(|| Error::new(E_FAIL, "Встроенный экран отключён"))?;
        let supported = property(panel, w!("Level"))
            .ok()
            .and_then(|v| levels(&v))
            .unwrap_or_default();
        let wanted = nearest(req.value, &supported);
        if read_current(panel) != Some(wanted) {
            write(&svc, requested, wanted, end)?
        }
        for delay in [0, 55, 120] {
            if delay > 0 {
                std::thread::sleep(Duration::from_millis(delay))
            }
            if Instant::now() >= end {
                break;
            }
            let current = active(&svc, "WmiMonitorBrightness")?;
            if let Some(read) = lookup(&current, requested) {
                if read_current(read) == Some(wanted) {
                    return Ok(vec![(requested.to_owned(), wanted)]);
                }
            }
        }
        return Err(Error::new(
            E_FAIL,
            "Встроенный экран не подтвердил новую яркость",
        ));
    }
    Ok(rows
        .into_iter()
        .filter_map(|(id, obj)| read_current(&obj).map(|n| (id, n)))
        .collect())
}

pub fn read(req: &Request, end: Instant) -> Result<Vec<(String, i32)>> {
    unsafe {
        CoInitializeEx(None, COINIT_MULTITHREADED).ok()?;
        let rows = query(req, end);
        CoUninitialize();
        rows
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn supported_wmi_steps_and_safe_array_bounds() {
        use windows::Win32::System::Ole::{SafeArrayCreateVector, SafeArrayPutElement};
        let values = [95u8, 50, 5, 50, 101];
        let variant = unsafe {
            let array = SafeArrayCreateVector(VT_UI1, 7, values.len() as u32);
            assert!(!array.is_null());
            for (i, n) in values.iter().enumerate() {
                SafeArrayPutElement(array, &(7 + i as i32), std::ptr::from_ref(n).cast()).unwrap()
            }
            VARIANT {
                Anonymous: VARIANT_0 {
                    Anonymous: std::mem::ManuallyDrop::new(VARIANT_0_0 {
                        vt: VARENUM(VT_ARRAY.0 | VT_UI1.0),
                        Anonymous: VARIANT_0_0_0 { parray: array },
                        ..Default::default()
                    }),
                },
            }
        };
        let steps = levels(&variant).unwrap();
        assert_eq!(steps, [95, 50, 5, 50]);
        assert_eq!(nearest(33, &steps), 50);
        assert_eq!(nearest(-5, &steps), 5);
        assert_eq!(nearest(124, &steps), 95);
        assert_eq!(nearest(50, &[80, 20]), 20);
        assert_eq!(nearest(96, &[]), 96);
        assert!(levels(&VARIANT::from(80i32)).is_none());
        assert_eq!(percentage(&VARIANT::default()), None);
        assert_eq!(percentage(&VARIANT::from(101i32)), None);
        assert_eq!(percentage(&VARIANT::from(55u8)), Some(55));
    }
    #[test]
    fn panel_method_matches_entire_uid() {
        let mut panels = vec![
            (r"DISPLAY\ABC\UID10_0".into(), 10),
            (r"DISPLAY\ABC\UID1_0".into(), 1),
        ];
        assert_eq!(lookup(&panels, r"display\abc\uid1_0"), Some(&1));
        assert_eq!(lookup(&panels, r"display\abc\uid1_1"), Some(&1));
        assert_eq!(lookup(&panels, r"display\abc\uid"), None);
        panels.push((r"DISPLAY\ABC\UID1_2".into(), 2));
        assert_eq!(lookup(&panels, r"display\abc\uid1_1"), None);
    }
}
