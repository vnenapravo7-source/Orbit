// Windows can aggregate several cells (including UPS units) into one system
// battery. Do not invent a 100% reading on a desktop or in a VM without one.
use super::{emit, Identity, Origin, Reading, Sender};

#[derive(Default)]
#[repr(C)]
struct SystemPowerStatus {
    ac_line_status: u8,
    battery_flag: u8,
    battery_percent: u8,
    system_status_flag: u8,
    battery_life_time: u32,
    battery_full_life_time: u32,
}
#[link(name = "kernel32")]
extern "system" {
    fn GetSystemPowerStatus(status: *mut SystemPowerStatus) -> i32;
}
fn system_status(status: &SystemPowerStatus) -> Option<Reading> {
    let level = match (status.battery_flag, status.battery_percent) {
        (flags, _) if flags & 0x80 != 0 => return None,
        (_, n @ 0..=100) => i32::from(n),
        (flags, 255) if flags & 8 != 0 => -2,
        _ => return None,
    };
    Some(Reading::new(
        "windows:power".into(),
        "Аккумулятор компьютера · Windows".into(),
        level,
        Identity::default(),
        Origin::System,
    ))
}
pub(super) fn system(tx: Sender) -> Result<(), String> {
    let mut status = SystemPowerStatus::default();
    // SAFETY: SYSTEM_POWER_STATUS is a fixed twelve-byte output record.
    if unsafe { GetSystemPowerStatus(&mut status) } == 0 {
        return Err("Windows не вернула состояние питания".into());
    }
    emit(&tx, system_status(&status));
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn no_battery_no_placeholder() {
        assert_eq!(std::mem::size_of::<SystemPowerStatus>(), 12);
        for (battery_flag, battery_percent, result) in [
            (0x80, 100, None),
            (0xff, 255, None),
            (0xff, 70, None),
            (4, 255, None),
            (8, 255, Some(-2)),
            (8, 77, Some(77)),
            (0, 0, Some(0)),
            (1, 100, Some(100)),
        ] {
            let status = SystemPowerStatus {
                battery_flag,
                battery_percent,
                ..Default::default()
            };
            assert_eq!(system_status(&status).map(|s| s.item.2), result);
        }
    }
}
