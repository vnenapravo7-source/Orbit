use std::collections::HashMap;
use std::time::{Duration, Instant};

#[derive(Default)]
pub(super) struct Failures {
    probes: HashMap<String, (u8, Instant)>,
}

impl Failures {
    const LIMIT: u8 = 3;

    pub fn record_probe(&mut self, id: &str, now: Instant) -> bool {
        let entry = self.probes.entry(id.into()).or_insert((0, now));
        entry.0 = entry.0.saturating_add(1);
        entry.1 = now + Duration::from_secs(u64::from(entry.0.min(Self::LIMIT)) * 10);
        entry.0 >= Self::LIMIT
    }

    pub fn blocked(&self, id: &str, now: Instant) -> bool {
        self.probes.get(id).is_some_and(|&(count, retry)| count >= Self::LIMIT || now < retry)
    }

    pub fn reset(&mut self, id: &str) {
        self.probes.remove(id);
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn backoff_then_blocks_until_reset() {
        let mut faults = Failures::default();
        let now = Instant::now();
        assert!(!faults.record_probe("brightness", now));
        assert!(faults.blocked("brightness", now + Duration::from_secs(9)));
        assert!(!faults.blocked("brightness", now + Duration::from_secs(10)));
        assert!(!faults.record_probe("brightness", now + Duration::from_secs(10)));
        assert!(faults.record_probe("brightness", now + Duration::from_secs(30)));
        assert!(faults.blocked("brightness", now + Duration::from_secs(3600)));
        assert!(!faults.blocked("audio", now));
        faults.reset("brightness");
        assert!(!faults.blocked("brightness", now));
        assert!(!faults.record_probe("brightness", now));
    }
}
