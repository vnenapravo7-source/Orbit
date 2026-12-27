// HID Usage Tables: Generic Device Controls / Battery Strength, Battery
// System / RelativeStateOfCharge, AbsoluteStateOfCharge, RemainingCapacity.
// Use the Windows HID parser so bit offsets, report IDs and the capabilities
// of each top-level collection always refer to the current device handle.
use super::HidDevice;
use windows::Win32::Devices::HumanInterfaceDevice::*;

struct Field {
    cap: HIDP_VALUE_CAPS,
    usage: u16,
    priority: u8,
}
impl Field {
    fn percent(&self, value: u32) -> Option<i32> {
        let scale = self.cap.LogicalMax as u32;
        (value <= scale).then(|| ((value * 100 + scale / 2) / scale) as i32)
    }
}
fn single_usage(cap: &HIDP_VALUE_CAPS) -> Option<u16> {
    // SAFETY: IsRange selects the valid member, as specified by HIDP.
    unsafe {
        if cap.IsRange {
            let r = cap.Anonymous.Range;
            (r.UsageMin == r.UsageMax).then_some(r.UsageMin)
        } else {
            Some(cap.Anonymous.NotRange.Usage)
        }
    }
}
fn battery_field(cap: &HIDP_VALUE_CAPS) -> Option<Field> {
    if cap.IsAlias
        || !cap.IsAbsolute
        || cap.LogicalMin != 0
        || !(7..=16).contains(&cap.BitSize)
        || cap.ReportCount != 1
        || cap.LogicalMax >= (1 << cap.BitSize)
    {
        return None;
    }
    let usage = single_usage(cap)?;
    let priority = match (cap.UsagePage, usage, cap.LogicalMax) {
        (0x85, 0x64, 100) => 0,
        (6, 0x20, 100 | 255) => 1,
        (0x85, 0x65, 100) => 2,
        (0x85, 0x66, 100) if cap.Units == 0 && cap.UnitsExp == 0 => 3,
        _ => return None,
    };
    Some(Field {
        cap: *cap,
        usage,
        priority,
    })
}
fn fields(values: &[HIDP_VALUE_CAPS], buttons: &[HIDP_BUTTON_CAPS]) -> Vec<Field> {
    let mut fields = values
        .iter()
        .filter_map(battery_field)
        .filter(|field| {
            // Ignore keyboard, input and vendor data, even when a battery usage
            // is embedded in the same report. Power status flags may co-exist.
            let id = field.cap.ReportID;
            !buttons
                .iter()
                .any(|b| b.ReportID == id && !matches!(b.UsagePage, 0x84 | 0x85))
                && !values.iter().any(|v| {
                    v.ReportID == id
                        && !matches!(v.UsagePage, 0x84 | 0x85)
                        && !(v.UsagePage == 6 && single_usage(v) == Some(0x20))
                })
        })
        .collect::<Vec<_>>();
    fields.sort_by_key(|f| f.priority);
    fields
}
fn candidates(device: &HidDevice, kind: HIDP_REPORT_TYPE) -> Vec<Field> {
    device
        .caps(kind)
        .map(|(v, b)| fields(&v, &b))
        .unwrap_or_default()
}
pub(super) fn supported(device: &HidDevice) -> bool {
    [HidP_Feature, HidP_Input]
        .iter()
        .any(|&kind| !candidates(device, kind).is_empty())
}
pub(super) fn read(device: &HidDevice) -> Option<i32> {
    for kind in [HidP_Feature, HidP_Input] {
        for field in candidates(device, kind).into_iter().take(3) {
            let Some(report) = device.get_report(kind == HidP_Feature, field.cap.ReportID) else {
                continue;
            };
            if let Some(level) = device
                .usage(kind, &field.cap, field.usage, &report)
                .and_then(|v| field.percent(v))
            {
                return Some(level);
            }
        }
    }
    None
}

#[cfg(test)]
mod tests {
    use super::*;
    fn cap(page: u16, usage: u16, max: i32) -> HIDP_VALUE_CAPS {
        HIDP_VALUE_CAPS {
            UsagePage: page,
            IsAbsolute: true,
            BitSize: 8,
            ReportCount: 1,
            LogicalMax: max,
            ReportID: 4,
            Anonymous: HIDP_VALUE_CAPS_0 {
                NotRange: HIDP_VALUE_CAPS_0_1 {
                    Usage: usage,
                    ..Default::default()
                },
            },
            ..Default::default()
        }
    }
    #[test]
    fn only_explicit_battery_percentages() {
        let mut values = vec![
            cap(0x85, 0x65, 100),
            cap(6, 0x20, 255),
            cap(0x85, 0x64, 100),
            cap(0x85, 0x66, 100),
        ];
        let valid = fields(&values, &[]);
        assert_eq!(valid.len(), 4);
        assert_eq!(valid[0].usage, 0x64);
        assert_eq!(valid[1].percent(128), Some(50));
        assert_eq!(valid[1].percent(255), Some(100));
        assert_eq!(valid[2].percent(101), None);
        assert_eq!(valid[2].percent(0), Some(0));
        values[3].Units = 1;
        values[2].IsAlias = true;
        values[1].BitSize = 7;
        values[0].ReportCount = 0;
        assert!(fields(&values, &[]).is_empty());
        for v in [
            cap(0xff00, 0x64, 100),
            cap(0x85, 0x66, 1000),
            cap(6, 0x20, 10),
            cap(0x85, 0x67, 100),
        ] {
            assert!(fields(&[v], &[]).is_empty());
        }
    }
    #[test]
    fn no_mixed_reports_or_ambiguous_ranges() {
        let mut v = cap(6, 0x20, 100);
        let mut button = HIDP_BUTTON_CAPS {
            UsagePage: 9,
            ReportID: 4,
            ..Default::default()
        };
        assert!(fields(&[v], &[button]).is_empty());
        button.ReportID = 3;
        assert_eq!(fields(&[v], &[button]).len(), 1);
        assert!(fields(&[v, cap(0xff00, 2, 100)], &[]).is_empty());
        assert!(fields(&[v, cap(6, 0x21, 100)], &[]).is_empty());
        assert_eq!(fields(&[v, cap(0x84, 0x22, 100)], &[]).len(), 1);
        v.IsRange = true;
        v.Anonymous = HIDP_VALUE_CAPS_0 {
            Range: HIDP_VALUE_CAPS_0_0 {
                UsageMin: 0x20,
                UsageMax: 0x21,
                ..Default::default()
            },
        };
        assert!(fields(&[v], &[]).is_empty());
    }
}
