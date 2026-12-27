//! Shared routing data. Device selectors store endpoint IDs, never a row index.
//! App rules outlive a session or PID, including after a game restarts.
use crate::core::{Item, Profile};
use serde::{Deserialize, Serialize};
use std::collections::{BTreeMap, HashSet};

pub const CHANNELS: [&str; 3] = ["Gaming", "Chat", "Микрофон"];
#[derive(Clone, Debug, Default, PartialEq, Eq, Serialize, Deserialize)]
#[serde(default, deny_unknown_fields)]
pub struct Plan {
    /// 1 = Gaming, 2 = Chat. Absence means Windows owns this application.
    pub assignments: BTreeMap<String, u8>,
    pub priority: [Vec<String>; 3],
    pub labels: BTreeMap<String, String>,
    pub virtual_devices: bool,
}
#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
pub struct Settings {
    pub plan: Plan,
    pub profiles: BTreeMap<String, Profile>,
    /// Guard setting in percent, applied to each physical render mix only.
    #[serde(default)]
    pub ceiling: Option<u8>,
}
#[derive(Clone, Debug, Default, PartialEq, Serialize, Deserialize)]
pub struct Report {
    pub active: [String; 3],
    pub attached: bool,
    pub message: String,
}
pub fn application(title: &str) -> Option<String> {
    let app = title.lines().next()?.trim().to_lowercase();
    (app.ends_with(".exe")
        && app.len() <= 255
        && !app.contains(['/', '\\', ':'])
        && !app.chars().any(char::is_control))
    .then_some(app)
}
pub fn endpoint_name(title: &str) -> &str {
    title.split_once(" · ").map_or(title, |(_, name)| name)
}
pub fn virtual_id(title: &str) -> Option<usize> {
    let normalized = title.to_ascii_lowercase();
    ["stools gaming", "stools chat", "stools microphone"]
        .iter()
        .position(|name| normalized.contains(name))
}
fn valid_endpoint(k: &str, bus: usize) -> bool {
    k.starts_with(if bus == 2 { "in:" } else { "out:" })
        && k.len() <= 512
        && !k.chars().any(char::is_control)
}
impl Plan {
    pub fn valid(&self) -> bool {
        self.assignments.len() <= 2048
            && self
                .assignments
                .iter()
                .all(|(name, n)| matches!(n, 1 | 2) && application(name).as_deref() == Some(name))
            && self.priority.iter().enumerate().all(|(bus, list)| {
                list.len() <= 128
                    && list.iter().collect::<HashSet<_>>().len() == list.len()
                    && list.iter().all(|v| valid_endpoint(v, bus))
            })
            && self.labels.len() <= 384
            && self.labels.iter().all(|(k, v)| {
                (valid_endpoint(k, 0) || valid_endpoint(k, 2))
                    && v.len() <= 1024
                    && !v.chars().any(char::is_control)
            })
    }
    pub fn needs_worker(&self) -> bool {
        self.virtual_devices || !self.assignments.is_empty()
    }
    pub fn target(&self, bus: usize, items: &[Item]) -> Option<String> {
        let available = |id: &str| {
            items
                .iter()
                .any(|d| d.0 == id && virtual_id(&d.1).is_none())
        };
        let priority = self.priority.get(bus)?;
        priority
            .iter()
            .find(|id| available(id))
            .cloned()
            .or_else(|| {
                let eligible = |d: &&Item| valid_endpoint(&d.0, bus) && virtual_id(&d.1).is_none();
                items
                    .iter()
                    .filter(eligible)
                    .find(|d| {
                        d.1.starts_with("Выход • основной") || d.1.starts_with("Вход • основной")
                    })
                    .or_else(|| items.iter().find(eligible))
                    .map(|d| d.0.clone())
            })
    }
    pub fn list(&self, bus: usize, items: &[Item]) -> Vec<String> {
        let mut list = self.priority[bus].clone();
        if list.is_empty() {
            if let Some(first) = self.target(bus, items) {
                list.push(first);
            }
        }
        for item in items {
            if valid_endpoint(&item.0, bus)
                && virtual_id(&item.1).is_none()
                && !list.contains(&item.0)
            {
                list.push(item.0.clone());
            }
        }
        list
    }
    pub fn remember(&mut self, items: &[Item]) {
        for item in items
            .iter()
            .filter(|d| self.priority.iter().any(|list| list.contains(&d.0)))
        {
            self.labels
                .insert(item.0.clone(), endpoint_name(&item.1).to_owned());
        }
        self.labels
            .retain(|id, _| self.priority.iter().any(|list| list.contains(id)));
    }
    pub fn cycle(&mut self, bus: usize, items: &[Item]) -> bool {
        let mut list = self.list(bus, items);
        let connected: Vec<usize> = list
            .iter()
            .enumerate()
            .filter_map(|(i, id)| {
                items
                    .iter()
                    .any(|d| d.0 == *id && virtual_id(&d.1).is_none())
                    .then_some(i)
            })
            .collect();
        if connected.len() < 2 {
            return false;
        }
        let first = list[connected[0]].clone();
        for pair in connected.windows(2) {
            list[pair[0]] = list[pair[1]].clone();
        }
        list[*connected.last().unwrap()] = first;
        self.priority[bus] = list;
        self.remember(items);
        true
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    fn row(key: &str, name: &str) -> Item {
        Item(key.into(), name.into(), 50, false)
    }
    #[test]
    fn fallback_then_reconnect() {
        let mut plan = Plan::default();
        plan.priority[0] = vec!["out:b".into(), "out:a".into()];
        let mut items = vec![
            row("out:v", "Speakers (sTools Gaming)"),
            row("out:a", "Выход • основной · A"),
            row("in:m", "Вход · Mic"),
        ];
        assert_eq!(plan.target(0, &items).as_deref(), Some("out:a"));
        assert!(!plan.cycle(0, &items));
        items.push(row("out:b", "Выход · B"));
        assert_eq!(plan.target(0, &items).as_deref(), Some("out:b"));
        assert_eq!(plan.target(1, &items).as_deref(), Some("out:a"));
        assert_eq!(plan.target(2, &items).as_deref(), Some("in:m"));
        assert!(plan.cycle(0, &items));
        assert_eq!(plan.target(0, &items).as_deref(), Some("out:a"));
        assert_eq!(plan.labels["out:b"], "B");
        assert!(plan.valid());
    }
    #[test]
    fn never_route_into_own_output_or_invalid_rules() {
        let mut plan = Plan::default();
        assert_eq!(
            plan.target(
                1,
                &[row("out:v", "Выход • основной · Speakers (sTools Chat)")]
            ),
            None
        );
        assert_eq!(
            application("MY.APP.EXE\nTest").as_deref(),
            Some("my.app.exe")
        );
        assert_eq!(application("PID 55"), None);
        plan.assignments.insert("a.exe".into(), 2);
        assert!(plan.valid());
        plan.priority[0].push("in:mic".into());
        assert!(!plan.valid());
    }
}
