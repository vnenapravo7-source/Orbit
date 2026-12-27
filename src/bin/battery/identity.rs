// Only an explicitly identified remote Bluetooth address can connect aliases
// across Windows services. A 12-digit number elsewhere in an instance path
// may be a component ID or part of a service identifier.
pub fn address(key: &str) -> Option<u64> {
    let key = key.to_ascii_uppercase();
    let mut fields = key.split('\\');
    let kind = fields.next()?;
    if !matches!(kind, "BTHENUM" | "BTHLE" | "BTHLEDEVICE" | "BTHHFENUM") {
        return None;
    }
    let device = fields.next()?;
    let instance = fields.next()?;
    if device.is_empty() || instance.is_empty() || fields.next().is_some() {
        return None;
    }
    let parse = |s: &str| {
        (s.len() == 12 && s.bytes().all(|b| b.is_ascii_hexdigit()))
            .then(|| u64::from_str_radix(s, 16).ok())
            .flatten()
            .filter(|&v| v != 0 && v != 0xffff_ffff_ffff)
    };
    if let Some(remote) = device
        .strip_prefix("DEV_")
        .or_else(|| device.rsplit_once("_DEV_").map(|(_, v)| v))
    {
        return parse(remote.split('_').next()?);
    }
    // Bluetooth Classic service instance ...&<remote-address>_C00000000.
    if kind == "BTHENUM" && device.starts_with('{') {
        let (_, suffix) = instance.rsplit_once('&')?;
        let (remote, service) = suffix.split_once("_C")?;
        if service.len() == 8 && service.bytes().all(|v| v.is_ascii_hexdigit()) {
            return parse(remote);
        }
    }
    None
}

#[test]
fn match_remote_device_across_services_only_by_full_address() {
    for path in [
        r"BTHENUM\DEV_AABBCCDDEEFF\7&FA&0",
        r"BTHLE\dev_aabbccddeeff\8&114&0",
        r"BTHLEDEVICE\{0000180F-0000-1000-8000-00805F9B34FB}_DEV_AABBCCDDEEFF\8&0",
        r"BTHENUM\{service}_VID&1234\7&0&AABBCCDDEEFF_C00000000",
    ] {
        assert_eq!(address(path), Some(0xaabb_ccdd_eeff));
    }
    for path in [
        r"USB\DEV_AABBCCDDEEFF\1",
        r"BTHENUM\DEV_000000000000\7&FA&0",
        r"BTHENUM\DEV_FFFFFFFFFFFF\7&FA&0",
        r"BTHLE\DEV_00112233445566\7&FA&0",
        r"BTHENUM\{service}_VID&1234\7&AABBCCDDEEFF&0",
        r"BTHLEDEVICE\{service}_DEV_BROKEN\7&0&AABBCCDDEEFF_C00000000",
    ] {
        assert_eq!(address(path), None);
    }
}
