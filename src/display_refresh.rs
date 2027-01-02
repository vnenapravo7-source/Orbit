use std::time::{Duration, Instant};

const CACHE_AGE: Duration = Duration::from_secs(60);
const SETTLE: Duration = Duration::from_secs(3);

/// Full discovery uses DDC/CI, so only schedule it for an explicit visit
/// or a system notification. Leaving a panel open is not a new visit.
#[derive(Default)]
pub(super) struct DisplayRefresh {
    last_scan: Option<Instant>,
    invalidated: Option<Instant>,
}

impl DisplayRefresh {
    pub fn invalidate(&mut self, now: Instant) {
        self.invalidated = Some(now + SETTLE);
    }

    pub fn scan_on_open(&self, now: Instant) -> bool {
        if self.invalidated.is_some() {
            return self.event_due(now);
        }
        self.last_scan.is_none_or(|last| now.duration_since(last) >= CACHE_AGE)
    }

    pub fn event_due(&self, now: Instant) -> bool {
        self.invalidated.is_some_and(|deadline| now >= deadline)
    }

    pub fn started(&mut self, now: Instant) {
        self.last_scan = Some(now);
        self.invalidated = None;
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn idle_panel_never_requests_another_scan() {
        let start = Instant::now();
        let mut refresh = DisplayRefresh::default();
        assert!(refresh.scan_on_open(start));
        refresh.started(start);
        assert!(!refresh.scan_on_open(start + Duration::from_secs(59)));
        let later = start + Duration::from_secs(60);
        assert!(refresh.scan_on_open(later));
        assert!(!refresh.event_due(later));
    }

    #[test]
    fn display_changes_are_coalesced_and_consumed_once() {
        let start = Instant::now();
        let mut refresh = DisplayRefresh::default();
        refresh.invalidate(start);
        refresh.invalidate(start + Duration::from_secs(2));
        assert!(!refresh.scan_on_open(start + Duration::from_secs(3)));
        let settled = start + Duration::from_secs(5);
        assert!(refresh.event_due(settled));
        assert!(refresh.scan_on_open(settled));
        refresh.started(settled);
        assert!(!refresh.event_due(settled + Duration::from_secs(60)));
    }
}
