// Talk to the current physical monitor only. No settings are sent on a scan.
// The simple luminance query avoids the multi-second capabilities-string
// transaction some monitors perform inside the high-level API.
use std::time::{Duration, Instant};
use windows::Win32::{Devices::Display::*, Foundation::HANDLE};

#[derive(Clone, Copy, PartialEq, Eq)]
pub(super) enum Feature { Brightness, Contrast }
impl Feature {
    fn code(self) -> u8 { match self { Self::Brightness => 0x10, Self::Contrast => 0x12 } }
    fn label(self) -> &'static str { match self { Self::Brightness => "яркости", Self::Contrast => "контрастности" } }
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Channel {
    Vcp,
    Windows,
}

#[derive(Clone, Copy, Debug)]
struct Range {
    low: u32,
    now: u32,
    high: u32,
}
impl Range {
    fn valid(&self) -> bool {
        self.low < self.high && (self.low..=self.high).contains(&self.now)
    }
    fn percent(&self) -> i32 {
        let span = u64::from(self.high - self.low);
        ((u64::from(self.now - self.low) * 100 + span / 2) / span) as i32
    }
    fn target(&self, value: i32) -> u32 {
        self.low
            + ((u64::from(self.high - self.low) * value.clamp(0, 100) as u64 + 50) / 100) as u32
    }
}
trait Driver {
    fn read(&mut self, kind: Channel) -> Option<Range>;
    fn write(&mut self, kind: Channel, value: u32) -> bool;
    fn pause(&self, ms: u64) {
        std::thread::sleep(Duration::from_millis(ms))
    }
}
struct Physical(HANDLE, Feature);
impl Driver for Physical {
    fn read(&mut self, kind: Channel) -> Option<Range> {
        let (mut low, mut now, mut high) = (0, 0, 0);
        // SAFETY: the owner holds all physical handles until this call returns.
        // Supply all output pointers, including the optional VCP code type.
        let result = unsafe {
            match kind {
                Channel::Windows if self.1 == Feature::Contrast =>
                    GetMonitorContrast(self.0, &mut low, &mut now, &mut high),
                Channel::Windows => GetMonitorBrightness(self.0, &mut low, &mut now, &mut high),
                Channel::Vcp => {
                    let mut code = MC_SET_PARAMETER;
                    GetVCPFeatureAndVCPFeatureReply(
                        self.0,
                        self.1.code(),
                        Some(&mut code),
                        &mut now,
                        Some(&mut high),
                    )
                }
            }
        };
        (result != 0).then_some(Range { low, now, high })
    }
    fn write(&mut self, kind: Channel, value: u32) -> bool {
        // SAFETY: only called for an explicitly selected, revalidated monitor.
        unsafe {
            match kind {
                Channel::Windows if self.1 == Feature::Contrast => SetMonitorContrast(self.0, value) != 0,
                Channel::Windows => SetMonitorBrightness(self.0, value) != 0,
                Channel::Vcp => SetVCPFeature(self.0, self.1.code(), value) != 0,
            }
        }
    }
}

fn probe<D: Driver>(driver: &mut D, channel: Channel, end: Instant) -> Option<Range> {
    if Instant::now() >= end {
        return None;
    }
    driver.read(channel).filter(Range::valid)
}
fn run<D: Driver>(
    driver: &mut D,
    requested: Option<i32>,
    end: Instant,
    mut still_current: impl FnMut() -> bool,
    feature: Feature,
) -> Result<Option<i32>, String> {
    use Channel::*;
    // Some devices reply only to VCP, others only to GetMonitorBrightness.
    // Retry an isolated bad packet before invoking the slower Windows API.
    // A dock may switch targets after the write while the display is
    // applying it. Revalidate on both confirmation paths before reporting.
    let mut verify = || {
        if still_current() && Instant::now() < end {
            Ok(())
        } else {
            Err("Подключение экрана изменилось. Обновите список.".to_string())
        }
    };
    let mut refused = Vec::new();
    for (channel, delay) in [(Vcp, 0), (Vcp, 55), (Windows, 0), (Vcp, 140)] {
        if refused.contains(&channel) || Instant::now() >= end {
            continue;
        }
        if delay > 0 {
            driver.pause(delay)
        }
        let Some(range) = probe(driver, channel, end) else {
            continue;
        };
        let Some(value) = requested else {
            return Ok(Some(range.percent()));
        };
        let target = range.target(value);
        verify()?;
        if target == range.now {
            return Ok(Some(range.percent()));
        }
        if !driver.write(channel, target) {
            // The alternative API must supply its own range. Never replay a
            // raw value from another API (e.g. 255-scale vs 100-scale).
            refused.push(channel);
            continue;
        }
        // Some displays acknowledge the command before applying it. A stale
        // pre-write value must never count as a successful confirmation.
        let wanted = Range {
            now: target,
            ..range
        }
        .percent();
        for delay in [0, 45, 95, 160] {
            if delay > 0 {
                driver.pause(delay)
            }
            if let Some(after) = probe(driver, channel, end) {
                let pct = after.percent();
                if (after.low, after.high) == (range.low, range.high)
                    && after.now != range.now
                    && (after.now == target || (pct - wanted).abs() <= 1)
                {
                    verify()?;
                    return Ok(Some(pct));
                }
            }
        }
        let other = if channel == Windows { Vcp } else { Windows };
        if let Some(after) = probe(driver, other, end) {
            let pct = after.percent();
            if pct != range.percent() && (pct - wanted).abs() <= 1 {
                verify()?;
                return Ok(Some(pct));
            }
        }
        return Err(format!("Монитор не подтвердил изменение {}. Проверьте DDC/CI.", feature.label()));
    }
    match (requested, !refused.is_empty()) {
        (Some(_), true) => Err(format!("Монитор отклонил изменение {}.",feature.label())),
        _ => Ok(None),
    }
}
pub(super) fn level(
    handle: HANDLE,
    feature: Feature,
    requested: Option<i32>,
    end: Instant,
    still_current: impl FnMut() -> bool,
) -> Result<Option<i32>, String> {
    run(&mut Physical(handle, feature), requested, end, still_current, feature)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::collections::VecDeque;
    use Channel::*;
    #[derive(Default)]
    struct Fake {
        reads: VecDeque<(Channel, Option<Range>)>,
        writes: Vec<(Channel, u32)>,
        deny: Option<Channel>,
    }
    impl Driver for Fake {
        fn read(&mut self, kind: Channel) -> Option<Range> {
            let (expected, value) = self.reads.pop_front()?;
            assert_eq!(kind, expected);
            value
        }
        fn write(&mut self, kind: Channel, value: u32) -> bool {
            self.writes.push((kind, value));
            self.deny != Some(kind)
        }
        fn pause(&self, _: u64) {}
    }
    fn run<D: Driver>(driver: &mut D, requested: Option<i32>, end: Instant, still_current: impl FnMut() -> bool)
        -> Result<Option<i32>, String> {
        super::run(driver, requested, end, still_current, Feature::Brightness)
    }
    #[test]
    fn ddc_feature_codes_differ() {
        assert_eq!(Feature::Brightness.code(), 0x10);
        assert_eq!(Feature::Contrast.code(), 0x12);
    }
    fn ok(low: u32, now: u32, high: u32) -> Option<Range> {
        Some(Range { low, now, high })
    }
    fn end() -> Instant {
        Instant::now() + Duration::from_secs(2)
    }
    #[test]
    fn read_retries_bad_vcp_then_falls_back_to_driver() {
        let mut f = Fake {
            reads: [
                (Vcp, None),
                (Vcp, ok(0, 245, 0)),
                (Windows, ok(10, 55, 100)),
            ]
            .into(),
            ..Default::default()
        };
        assert_eq!(run(&mut f, None, end(), || false).unwrap(), Some(50));
        assert!(f.writes.is_empty());
        f.reads = [(Vcp, ok(0, 90, 100))].into();
        assert_eq!(run(&mut f, None, end(), || false).unwrap(), Some(90));
        assert!(f.writes.is_empty());
        f.reads = [
            (Vcp, None),
            (Vcp, ok(0, 256, 255)),
            (Windows, None),
            (Vcp, None),
        ]
        .into();
        assert_eq!(run(&mut f, None, end(), || false).unwrap(), None);
    }
    #[test]
    fn stale_confirmation_is_never_accepted_or_written_twice() {
        let old = ok(0, 80, 100);
        let mut f = Fake {
            reads: [(Vcp, old), (Vcp, old), (Vcp, None), (Vcp, ok(0, 35, 100))].into(),
            ..Default::default()
        };
        assert_eq!(run(&mut f, Some(35), end(), || true).unwrap(), Some(35));
        assert_eq!(f.writes, [(Vcp, 35)]);
        f.reads = vec![(Vcp, old); 5].into();
        assert!(run(&mut f, Some(35), end(), || true).is_err());
        assert_eq!(f.writes, [(Vcp, 35), (Vcp, 35)]);
    }
    #[test]
    fn switching_apis_rescales_without_reusing_raw_value() {
        let mut f = Fake {
            reads: [
                (Vcp, ok(0, 30, 255)),
                (Windows, ok(20, 50, 100)),
                (Windows, ok(20, 60, 100)),
            ]
            .into(),
            deny: Some(Vcp),
            ..Default::default()
        };
        assert_eq!(run(&mut f, Some(50), end(), || true).unwrap(), Some(50));
        assert_eq!(f.writes, [(Vcp, 128), (Windows, 60)]);
        let full = ok(0, u32::MAX, u32::MAX).unwrap();
        assert_eq!(full.percent(), 100);
        assert_eq!(full.target(105), u32::MAX);
        assert_eq!(full.target(-5), 0);
    }
    #[test]
    fn hot_swap_during_confirmation_cannot_report_success() {
        let old = ok(0, 70, 100);
        for confirmation in [
            vec![(Vcp, ok(0, 35, 100))],
            vec![
                (Vcp, old),
                (Vcp, old),
                (Vcp, old),
                (Vcp, old),
                (Windows, ok(0, 35, 100)),
            ],
        ] {
            let mut f = Fake::default();
            f.reads.push_back((Vcp, old));
            f.reads.extend(confirmation);
            let mut connected = true;
            assert!(run(&mut f, Some(35), end(), || std::mem::take(&mut connected)).is_err());
            assert_eq!(f.writes, [(Vcp, 35)]);
        }
    }
    #[test]
    fn hot_swap_denies_write_and_no_op_does_not_send() {
        let old = ok(0, 70, 100);
        let mut f = Fake {
            reads: [(Vcp, old), (Vcp, old)].into(),
            ..Default::default()
        };
        assert!(run(&mut f, Some(35), end(), || false).is_err());
        assert_eq!(run(&mut f, Some(70), end(), || true).unwrap(), Some(70));
        assert_eq!(
            run(&mut f, Some(80), Instant::now(), || true).unwrap(),
            None
        );
        assert!(f.writes.is_empty());
    }
}
