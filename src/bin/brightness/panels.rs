use hub::core::Request;
use windows::{
    core::{w, Error, Result, BSTR, PCWSTR},
    Win32::{
        Foundation::*,
        System::{
            Com::*,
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
        WBEM_FLAG_FORWARD_ONLY | WBEM_FLAG_RETURN_IMMEDIATELY,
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
        let instance = BSTR::try_from(&property(&obj, w!("InstanceName"))?)?.to_string();
        rows.push((instance, obj));
    }
    Ok(rows)
}

unsafe fn write(svc: &IWbemServices, id: &str, value: i32) -> Result<()> {
    let methods = active(svc, "WmiMonitorBrightnessMethods")?;
    let (_, obj) = methods
        .iter()
        .find(|(instance, _)| instance.eq_ignore_ascii_case(id))
        .ok_or_else(|| Error::new(E_FAIL, "Встроенный экран отключён"))?;
    let path = BSTR::try_from(&property(obj, w!("__PATH"))?)?;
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
    let mut level = VARIANT::default();
    VariantChangeType(
        &mut level,
        &VARIANT::from(value.clamp(0, 100)),
        VAR_CHANGE_FLAGS(0),
        VT_UI1,
    )?;
    input.Put(w!("Brightness"), 0, &level, 0)?;
    input.Put(w!("Timeout"), 0, &VARIANT::from(0i32), 0)?;
    let mut out = None;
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
        if u32::try_from(&property(&result, w!("ReturnValue"))?)? != 0 {
            return Err(Error::new(E_FAIL, "Не удалось изменить яркость экрана"));
        }
    }
    Ok(())
}

unsafe fn query(req: &Request) -> Result<Vec<(String, i32)>> {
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
    if req.action == "set" {
        if let Some(instance) = req.key.strip_prefix("panel:") {
            write(&svc, instance, req.value)?;
        }
    }
    active(&svc, "WmiMonitorBrightness")?
        .into_iter()
        .map(|(id, obj)| {
            Ok((
                id,
                i32::try_from(&property(&obj, w!("CurrentBrightness"))?)?,
            ))
        })
        .collect()
}

pub fn read(req: &Request) -> Result<Vec<(String, i32)>> {
    unsafe {
        CoInitializeEx(None, COINIT_MULTITHREADED).ok()?;
        let rows = query(req);
        CoUninitialize();
        rows
    }
}
