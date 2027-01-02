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
    /// Application names whose capture stream uses the microphone channel.
    pub microphone_apps: std::collections::BTreeSet<String>,
    pub priority: [Vec<String>; 3],
    pub excluded: [Vec<String>; 3],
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
    #[serde(default)]
    pub ready: [bool; 3],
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
pub fn session_pids<'a>(key: &'a str, title: &'a str) -> impl Iterator<Item = u32> + 'a {
    let ids = title.lines().nth(3).unwrap_or_else(|| key.rsplit_once('|').map_or("", |(_, pid)| pid));
    ids.split(',').filter_map(|id| id.parse().ok()).filter(|pid| *pid != 0)
}
#[test]
fn mixer_metadata_reports_all_processes_and_accepts_old_workers() {
    assert_eq!(
        session_pids("app:mixer:key", "Discord.exe\nHeadset\nout:abc\n21,22,invalid,0").collect::<Vec<_>>(),
        [21, 22]
    );
    assert_eq!(session_pids("app:legacy|42", "Discord.exe").collect::<Vec<_>>(), [42]);
    assert!(session_pids("app:mixer:key", "Системные звуки\nHeadset\nout:abc\n").next().is_none());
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
pub fn virtual_endpoint_keys(items: &[crate::core::Item]) -> Option<[&str; 3]> {
    let keys = virtual_keys_by_bus(items);
    Some([keys[0]?, keys[1]?, keys[2]?])
}
pub fn virtual_keys_by_bus(items: &[Item]) -> [Option<&str>; 3] {
    let mut keys = [None; 3];
    let mut duplicates = [false; 3];
    for crate::core::Item(key, title, _, _) in items {
        if !key.starts_with("in:") && !key.starts_with("out:") {
            continue;
        }
        let Some(bus) = virtual_id(title) else {
            continue;
        };
        if valid_endpoint(key, bus) && keys[bus].replace(key.as_str()).is_some() {
            duplicates[bus] = true;
        }
    }
    std::array::from_fn(|bus| if duplicates[bus] { None } else { keys[bus] })
}
fn valid_endpoint(k: &str, bus: usize) -> bool {
    k.starts_with(if bus == 2 { "in:" } else { "out:" })
        && k.len() <= 512
        && !k.chars().any(char::is_control)
}
#[test]
fn virtual_endpoints_have_unique_roles_and_match_their_direction() {
    use crate::core::Item;
    let mut rows = vec![
        Item("out:game".into(), "sTools Gaming".into(), 80, false),
        Item("out:chat".into(), "sTools Chat".into(), 80, false),
        Item("in:mic".into(), "sTools Microphone".into(), 80, false),
        Item("out:wrong".into(), "sTools Microphone".into(), 80, false),
    ];
    assert_eq!(
        virtual_endpoint_keys(&rows),
        Some(["out:game", "out:chat", "in:mic"])
    );
    rows.push(Item(
        "out:duplicate".into(),
        "sTools Chat".into(),
        80,
        false,
    ));
    assert_eq!(virtual_endpoint_keys(&rows), None);
    assert_eq!(virtual_keys_by_bus(&rows), [Some("out:game"), None, Some("in:mic")]);
}
impl Plan {
    pub fn valid(&self) -> bool {
        self.assignments.len() <= 2048
            && self.microphone_apps.len() <= 2048
            && self.microphone_apps.iter().all(|name| application(name).as_deref()==Some(name))
            && self
                .assignments
                .iter()
                .all(|(name, n)| matches!(n, 1 | 2) && application(name).as_deref() == Some(name))
            && self.priority.iter().enumerate().all(|(bus, list)| {
                list.len() <= 128
                    && list.iter().collect::<HashSet<_>>().len() == list.len()
                    && list.iter().all(|v| valid_endpoint(v, bus))
            })
            && self.excluded.iter().enumerate().all(|(bus, list)| {
                list.len() <= 128
                    && list.iter().collect::<HashSet<_>>().len() == list.len()
                    && list.iter().all(|id| valid_endpoint(id, bus))
            })
            && self.labels.len() <= 384
            && self.labels.iter().all(|(k, v)| {
                (valid_endpoint(k, 0) || valid_endpoint(k, 2))
                    && v.len() <= 1024
                    && !v.chars().any(char::is_control)
            })
    }
    pub fn needs_worker(&self) -> bool {
        self.virtual_devices || !self.assignments.is_empty() || !self.microphone_apps.is_empty()
    }
    pub fn target(&self, bus: usize, items: &[Item]) -> Option<String> {
        let available = |id: &str| {
            !self.is_excluded(bus, id)
                && items
                    .iter()
                    .any(|d| d.0 == id && virtual_id(&d.1).is_none())
        };
        let priority = self.priority.get(bus)?;
        priority
            .iter()
            .find(|id| available(id))
            .cloned()
            .or_else(|| {
                let eligible = |d: &&Item| {
                    valid_endpoint(&d.0, bus)
                        && virtual_id(&d.1).is_none()
                        && !self.is_excluded(bus, &d.0)
                };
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
    pub fn is_excluded(&self, bus: usize, id: &str) -> bool {
        self.excluded
            .get(bus)
            .is_some_and(|list| list.iter().any(|key| key == id))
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
        for id in &self.excluded[bus] {
            if !list.contains(id) {
                list.push(id.clone());
            }
        }
        list
    }
    pub fn remember(&mut self, items: &[Item]) {
        for item in items.iter().filter(|d| {
            self.priority
                .iter()
                .chain(&self.excluded)
                .any(|list| list.contains(&d.0))
        }) {
            self.labels
                .insert(item.0.clone(), endpoint_name(&item.1).to_owned());
        }
        self.labels.retain(|id, _| {
            self.priority
                .iter()
                .chain(&self.excluded)
                .any(|list| list.contains(id))
        });
    }
    pub fn cycle_outputs(&mut self, items: &[Item]) -> bool {
        let current = self.target(0, items);
        let mut order = self.list(0, items);
        let candidates = self.connected(&order, 0, items, Some(1));
        let Some(&first) = candidates.first() else {
            return false;
        };
        let next = if current.as_ref() == Some(&order[first]) {
            if candidates.len() == 1 && self.target(1, items) == current {
                return false;
            }
            rotate(&mut order, &candidates);
            order[first].clone()
        } else {
            let next = order.remove(first);
            order.insert(0, next.clone());
            next
        };
        self.priority[0] = order;
        let chat = &mut self.priority[1];
        chat.retain(|id| id != &next);
        chat.insert(0, next);
        self.remember(items);
        true
    }

    fn connected(
        &self,
        list: &[String],
        bus: usize,
        items: &[Item],
        other: Option<usize>,
    ) -> Vec<usize> {
        list.iter()
            .enumerate()
            .filter_map(|(i, id)| {
                (!self.is_excluded(bus, id)
                    && !other.is_some_and(|other| self.is_excluded(other, id))
                    && items
                        .iter()
                        .any(|d| d.0 == *id && virtual_id(&d.1).is_none()))
                .then_some(i)
            })
            .collect()
    }

    pub fn cycle(&mut self, bus: usize, items: &[Item]) -> bool {
        let mut list = self.list(bus, items);
        let connected = self.connected(&list, bus, items, None);
        if connected.len() < 2 {
            return false;
        }
        rotate(&mut list, &connected);
        self.priority[bus] = list;
        self.remember(items);
        true
    }
}
fn rotate(list: &mut [String], indexes: &[usize]) {
    let first = list[indexes[0]].clone();
    for pair in indexes.windows(2) {
        list[pair[0]] = list[pair[1]].clone();
    }
    list[*indexes.last().unwrap()] = first;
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

#[test]
fn shared_output_uses_gaming_order_and_keeps_microphone_priority() {
    fn item(id: &str, name: &str) -> Item {
        Item(id.into(), name.into(), 100, false)
    }
    let devices = [
        item("out:default", "Выход • основной · Динамики"),
        item("out:headset", "Выход · Наушники"),
        item("out:screen", "Выход · Монитор"),
        item("out:virtual", "Выход · sTools Gaming"),
        item("in:mic", "Вход · Микрофон"),
    ];
    let mut plan = Plan::default();
    plan.priority[0] = ["out:default", "out:offline", "out:headset", "out:screen"]
        .map(str::to_owned)
        .to_vec();
    plan.priority[1] = ["out:screen", "out:offline", "out:headset"]
        .map(str::to_owned)
        .to_vec();
    plan.priority[2] = vec!["in:mic".into()];
    assert!(plan.cycle_outputs(&devices));
    assert_eq!(plan.priority[0][1], "out:offline");
    assert_eq!(
        plan.priority[1],
        ["out:headset", "out:screen", "out:offline"]
    );
    for expected in ["out:screen", "out:default", "out:headset"] {
        assert!(plan.cycle_outputs(&devices));
        assert_eq!(plan.target(0, &devices).as_deref(), Some(expected));
        assert_eq!(plan.target(1, &devices).as_deref(), Some(expected));
        assert_eq!(plan.priority[2], ["in:mic"]);
        assert!(plan.valid());
    }
    let saved = plan.clone();
    assert!(!plan.cycle_outputs(&[devices[0].clone(), devices[3].clone()]));
    assert_eq!(plan, saved);
}

#[test]
fn excluded_devices_cannot_be_chosen_by_fallback_or_hotkey() {
    let devices = [
        Item(
            "out:default".into(),
            "Выход • основной · Динамики".into(),
            100,
            false,
        ),
        Item("out:headset".into(), "Выход · Наушники".into(), 100, false),
        Item("out:screen".into(), "Выход · Монитор".into(), 100, false),
    ];
    let mut plan: Plan = serde_json::from_str(r#"{"priority":[[],[],[]]}"#).unwrap();
    plan.excluded[0].push("out:default".into());
    plan.excluded[1].push("out:screen".into());
    assert_eq!(plan.target(0, &devices).as_deref(), Some("out:headset"));
    assert_eq!(plan.target(1, &devices).as_deref(), Some("out:default"));
    assert!(plan
        .list(0, &devices)
        .iter()
        .any(|key| key == "out:default"));
    assert!(plan.cycle(0, &devices));
    assert_eq!(plan.target(0, &devices).as_deref(), Some("out:screen"));
    assert!(plan.cycle_outputs(&devices));
    for bus in [0, 1] {
        assert_eq!(plan.target(bus, &devices).as_deref(), Some("out:headset"));
    }
    let saved = plan.clone();
    assert!(!plan.cycle_outputs(&devices));
    assert_eq!(saved, plan);
    assert!(plan.cycle(1, &devices));
    assert_eq!(plan.target(1, &devices).as_deref(), Some("out:default"));
    assert!(plan.cycle_outputs(&devices));
    assert_eq!(plan.target(1, &devices).as_deref(), Some("out:headset"));
    plan.excluded[0].clear();
    assert!(plan.cycle_outputs(&devices));
    assert_eq!(plan.target(0, &devices).as_deref(), Some("out:default"));
}
