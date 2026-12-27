use native::HidDevice;
use windows::Win32::Devices::HumanInterfaceDevice::{HidP_Feature, HidP_Input, HidP_Output};

#[path = "battery/native.rs"]
mod native;
#[path = "battery/paths.rs"]
mod paths;
use hub::core::*;
use sha2::{Digest, Sha256};
use std::collections::{BTreeMap, VecDeque};
use std::sync::{mpsc, Arc, Mutex};
use std::time::{Duration, Instant};

#[path = "battery/bluetooth.rs"]
mod bluetooth;
#[path = "battery/headsets.rs"]
mod headsets;
#[path = "battery/identity.rs"]
mod identity;
use identity::address;
#[path = "battery/standard.rs"]
mod standard;
#[path = "battery/windows_battery.rs"]
mod windows_battery;

#[derive(Clone, Copy, Debug, Default)]
struct Identity {
    container: Option<u128>,
    address: Option<u64>,
}
fn container_id(value: u128) -> Option<u128> {
    // Windows uses the same machine-wide container for some built-in devices.
    (!matches!(value, 0 | 0xffff_ffff_ffff_ffff | u128::MAX)).then_some(value)
}
impl Identity {
    fn same(self, other: Self) -> bool {
        if let (Some(a), Some(b)) = (self.address, other.address) {
            return a == b;
        }
        self.container.is_some() && self.container == other.container
    }
}
// The ordering is the preference for live measurements, not for alias keys.
#[derive(Clone, Copy, Debug, PartialEq, Eq, PartialOrd, Ord)]
enum Origin {
    System,
    Bluetooth,
    Standard,
    Gatt,
    Vendor,
}
#[derive(Debug)]
struct Reading {
    item: Item,
    physical: Identity,
    origin: Origin,
}
impl Reading {
    fn new(key: String, name: String, level: i32, physical: Identity, origin: Origin) -> Self {
        Self {
            item: Item(key, name, level, false),
            physical,
            origin,
        }
    }
}
enum Message {
    Reading(Reading),
    Error(String),
}
type Sender = mpsc::Sender<Message>;

fn emit(sender: &Sender, reading: Option<Reading>) {
    if let Some(item) = reading {
        let _ = sender.send(Message::Reading(item));
    }
}

// Query independent radios concurrently. The pools and number of probes are
// bounded. No source is allowed to hold already completed readings hostage.
fn pool<T, F>(sender: Sender, jobs: Vec<T>, limit: usize, query: F) -> Result<(), String>
where
    T: Send + 'static,
    F: Fn(T) -> Option<Reading> + Sync + Send + 'static,
{
    let count = jobs.len().min(limit);
    let work = Arc::new(Mutex::new(VecDeque::from(jobs)));
    let query = Arc::new(query);
    for _ in 0..count {
        let queue = Arc::clone(&work);
        let run = Arc::clone(&query);
        let tx = sender.clone();
        std::thread::Builder::new()
            .spawn(move || loop {
                let Some(job) = queue.lock().ok().and_then(|mut q| q.pop_front()) else {
                    break;
                };
                emit(&tx, run(job));
            })
            .map_err(|e| format!("Опрос устройств: {e}"))?;
    }
    Ok(())
}
fn normalize(mut readings: Vec<Reading>) -> Vec<Item> {
    // Use the pre-existing BTH* instance or hid:<digest> as the key even when
    // a second provider returns a fresher level. Same names are not evidence
    // of identity: two identical receivers must keep separate settings.
    readings.retain(|d| matches!(d.item.2, 0..=100 | -2) && !d.item.0.is_empty());
    // A PnP service may expose only the Bluetooth address; a second service
    // may only expose the container. Bridge those records before choosing
    // providers, and never let a shared dongle join conflicting addresses.
    let mut addresses = BTreeMap::new();
    for r in &readings {
        if let (Some(container), Some(address)) = (r.physical.container, r.physical.address) {
            addresses
                .entry(container)
                .and_modify(|stored| {
                    if *stored != Some(address) {
                        *stored = None;
                    }
                })
                .or_insert(Some(address));
        }
    }
    for r in &mut readings {
        if let Some(address) = r.physical.container.and_then(|id| addresses.get(&id)) {
            if address.is_none() {
                r.physical.container = None;
            } else {
                r.physical.address = *address;
            }
        }
    }
    readings.sort_by(|a, b| {
        let rank = |r: &Reading| match r.origin {
            Origin::Vendor => 0,
            Origin::Bluetooth => 1,
            Origin::Gatt => 2,
            Origin::Standard => 3,
            Origin::System => 4,
        };
        rank(a).cmp(&rank(b)).then(a.item.0.cmp(&b.item.0))
    });
    let mut data = Vec::<Reading>::new();
    for reading in readings {
        if let Some(old) = data
            .iter_mut()
            .find(|r| r.item.0 == reading.item.0 || r.physical.same(reading.physical))
        {
            old.physical.container = old.physical.container.or(reading.physical.container);
            old.physical.address = old.physical.address.or(reading.physical.address);
            if reading.item.2 >= 0 && (reading.origin > old.origin || old.item.2 < 0) {
                old.item.2 = reading.item.2;
                old.origin = reading.origin;
            }
        } else {
            data.push(reading);
        }
    }
    let mut items = data.into_iter().map(|d| d.item).collect::<Vec<_>>();
    items.sort_by(|a, b| a.0.cmp(&b.0));
    // Keep identically named headsets or BLE peripherals distinguishable
    // without exposing their address in the UI.
    let mut titles = BTreeMap::new();
    for item in &items {
        *titles.entry(item.1.clone()).or_insert(0usize) += 1;
    }
    for item in &mut items {
        if titles.get(&item.1).is_some_and(|count| *count > 1) {
            let label = format!("{:x}", Sha256::digest(item.0.as_bytes()));
            item.1.push_str(" · ");
            item.1.push_str(&label[..5]);
        }
    }
    items
}
fn collect(recv: &mpsc::Receiver<Message>, deadline: Instant) -> Output {
    let mut readings = vec![];
    let mut errors = vec![];
    loop {
        match recv.recv_timeout(deadline.saturating_duration_since(Instant::now())) {
            Ok(Message::Reading(item)) => readings.push(item),
            Ok(Message::Error(message)) => errors.push(message),
            Err(mpsc::RecvTimeoutError::Disconnected) => break,
            Err(mpsc::RecvTimeoutError::Timeout) => {
                errors.push("Часть устройств не ответила за время опроса".into());
                break;
            }
        }
        if readings.len() >= 256 {
            break;
        }
    }
    let items = normalize(readings);
    if items.is_empty() && !errors.is_empty() {
        return Err(errors.join(" · "));
    }
    Ok(items)
}
fn scan() -> Output {
    let (tx, rx) = mpsc::channel();
    let deadline = Instant::now() + Duration::from_secs(3);
    for source in [
        windows_battery::system as fn(Sender) -> Result<(), String>,
        bluetooth::windows,
        bluetooth::ble,
        hid,
    ] {
        let sender = tx.clone();
        if let Err(e) = std::thread::Builder::new().spawn(move || {
            if let Err(message) = source(sender.clone()) {
                let _ = sender.send(Message::Error(message));
            }
        }) {
            let _ = tx.send(Message::Error(format!("Источник заряда: {e}")));
        }
    }
    drop(tx);
    // This worker runs one scan and exits, handing back successful readings
    // even if a driver is stuck in a synchronous feature request.
    collect(&rx, deadline)
}

fn main() {
    worker(|_| scan())
}

fn listen_for(d: &HidDevice, timeout: u64, parse: impl Fn(&[u8]) -> Option<i32>) -> Option<i32> {
    let deadline = Instant::now() + Duration::from_millis(timeout);
    let mut bytes = [0; 128];
    while Instant::now() < deadline {
        let n = d.read_timeout(&mut bytes, 50)?;
        if let Some(level) = parse(bytes.get(..n)?) {
            return Some(level);
        }
    }
    None
}
fn listen(d: &HidDevice, parse: impl Fn(&[u8]) -> Option<i32>) -> Option<i32> {
    listen_for(d, 550, parse)
}
fn compx(b: &[u8], id: u8) -> Option<i32> {
    if b.len() != 17
        || b[..3] != [id, 4, 0]
        || b[6] > 100
        || b[7] > 2
        || (id == 9 && b[5..8] == [0, 0, 0])
        || b.iter().fold(0u8, |a, v| a.wrapping_add(*v)) != 0x55
    {
        return None;
    }
    Some(b[6] as i32)
}
fn wl(b: &[u8]) -> Option<i32> {
    b.strip_prefix(&[0])
        .unwrap_or(b)
        .get(..8)
        .filter(|s| matches!(s[0], 0xa1 | 0xa2) && s[3..6] == [2, 0, 0x83] && s[7] <= 100)
        .map(|s| s[7] as i32)
}
fn heartbeat(b: &[u8]) -> Option<i32> {
    let data = b.strip_prefix(&[0]).unwrap_or(b);
    match data {
        [3, 0, n, flag, ..] if *n <= 100 && *flag <= 1 => Some(i32::from(*n)),
        _ => None,
    }
}
fn beast(d: &HidDevice) -> Option<i32> {
    let mut q = [0; 65];
    q[1..7].copy_from_slice(&[0, 0, 2, 2, 0, 0x83]);
    if d.send_feature_report(&q).is_some() {
        for _ in 0..10 {
            std::thread::sleep(Duration::from_millis(50));
            if let Some(value) = d.get_report(true, 0).as_deref().and_then(wl) {
                return Some(value);
            }
        }
    }
    listen_for(d, 440, heartbeat)
}
fn kick(data: &[u8]) -> Option<i32> {
    match data {
        [3, n, 3] if *n <= 100 => Some(i32::from(*n)),
        // This firmware substitutes 100 while charging. It is not a measured level.
        [3, n, 4] if *n <= 100 => Some(-2),
        _ => None,
    }
}
fn atk(data: &[u8], seq: u8) -> Option<i32> {
    let b = data.strip_prefix(&[0]).unwrap_or(data);
    (b.len() == 32 && b[..2] == [0xaa, 48] && b[5] == seq && b[8] <= 100 && b[9] <= 2)
        .then(|| i32::from(b[8]))
}
fn yogo(d: &HidDevice) -> Option<i32> {
    let first = (std::process::id() % 249 + 1) as u8;
    for (cmd, seq) in [(16, first), (48, first + 1)] {
        let mut b = [0; 33];
        b[1] = 0xaa;
        b[2] = cmd;
        b[6] = seq;
        if d.write(&b)? != b.len() {
            return None;
        }
    }
    listen(d, |b| atk(b, first + 1))
}
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
enum Model {
    Beast,
    Yogo,
    Kick,
    Lamzu,
    Compx,
    Headset(headsets::Headset),
    Standard,
}
fn normalized(text: &str) -> String {
    text.chars()
        .filter(char::is_ascii_alphanumeric)
        .map(|c| c.to_ascii_uppercase())
        .collect()
}
fn beast_name(pid: u16) -> Option<&'static str> {
    match pid {
        0xa860 => Some("WLmouse Beast G"),
        0xa887 => Some("WLmouse Beast X"),
        0xa868 => Some("WLmouse Beast X Mini Pro"),
        0xa880 => Some("WLmouse Beast X Max"),
        _ => None,
    }
}
fn model(i: &HidDevice) -> Option<Model> {
    let (vid, pid, page, usage, interface) =
        (i.vid, i.pid, i.caps.UsagePage, i.caps.Usage, i.interface);
    // Actions / IO Graphite has no confirmed battery telemetry over USB.
    // In particular its vendor collections must never be probed for charge.
    if vid == 0x10d6 && pid == 0x4801 {
        return None;
    }
    if i.vendor_path() {
        let product = if matches!(vid, 0x373b | 0x19f5) {
            normalized(&i.name().unwrap_or_default())
        } else {
            String::new()
        };
        if let Some(protocol) = headsets::Headset::detect(vid, pid, page, usage, interface) {
            return Some(Model::Headset(protocol));
        }
        match (vid, pid, page) {
            (0x36a7, _, 0xffff) if beast_name(pid).is_some() => return Some(Model::Beast),
            (0x373b, _, 0xff60) if product.contains("YOGO75") && usage == 0x61 => {
                return Some(Model::Yogo)
            }
            (0x19f5, 0x3247, 12)
                if usage == 1
                    && (product.contains("KICK75")
                        || product.is_empty() && bluetooth::kick_parent(&i.path)) =>
            {
                return Some(Model::Kick)
            }
            (0x3554, 0xf50d | 0xf510, 0xff00..=0xffff) => return Some(Model::Lamzu),
            (0x25a7, 0xfa7c, 0xff01) if interface == 1 => return Some(Model::Compx),
            _ => {}
        }
    }
    // Only inspect explicitly declared battery fields. Generic HID probing
    // does not access vendor pages or send control/output reports.
    (matches!(page, 1 | 6 | 0xb | 0xc | 0xd | 0x84 | 0x85) && standard::supported(i))
        .then_some(Model::Standard)
}

// Windows assigns separate HID paths to top-level collections on the same receiver.
fn receiver(path: &str) -> String {
    let path = path.to_ascii_lowercase();
    let Some((head, tail)) = path.split_once("&col") else {
        return path;
    };
    let Some((col, instance)) = tail.split_once('#') else {
        return path;
    };
    if col.len() != 2 || u8::from_str_radix(col, 16).is_err() {
        return path;
    }
    let id = instance.split('#').next().unwrap_or_default();
    let Some((stem, num)) = id.rsplit_once('&') else {
        return path;
    };
    if num.len() != 4 || u16::from_str_radix(num, 16).is_err() {
        return path;
    }
    format!("{head}#{stem}")
}

fn measure(d: &HidDevice, group: &[HidDevice], m: Model) -> Option<i32> {
    let mut query = [0; 17];
    query[0] = 8;
    query[1] = 4;
    query[16] = 0x49;
    match m {
        Model::Beast => beast(d),
        Model::Yogo => yogo(d),
        Model::Kick => listen_for(d, 1900, kick),
        Model::Standard => standard::read(d),
        Model::Headset(h) => h.read(d),
        Model::Lamzu
            if d.has(HidP_Output, 8) && d.has(HidP_Input, 8) && d.write(&query) == Some(17) =>
        {
            listen(d, |b| compx(b, 8))
        }
        Model::Compx => {
            let id = receiver(&d.path);
            let mut peers = group
                .iter()
                .filter(|j| j.is_compx_sender() && receiver(&j.path) == id);
            let tx = peers.next()?;
            if peers.next().is_some() {
                return None;
            }
            let tx = tx.compx_request()?;
            if !tx.has(HidP_Feature, 8) || !d.has(HidP_Input, 9) {
                return None;
            }
            tx.send_feature_report(&query)?;
            listen(d, |b| compx(b, 9))
        }
        _ => None,
    }
}

fn hid_reading(group: &[HidDevice], i: &HidDevice, m: Model, key: &str) -> Option<Reading> {
    let d = i.for_reading(m)?;
    let level = measure(&d, group, m)?;
    let physical = bluetooth::hid_identity(&i.path);
    let hash = format!("{:x}", Sha256::digest(key.as_bytes()));
    let id = &hash[..5];
    let title = match m {
        Model::Beast => format!("{} · USB {id}", beast_name(i.pid)?),
        Model::Yogo => "ATK YOGO 75 Pro · HID".into(),
        Model::Kick => "NuPhy Kick75 · QMK".into(),
        Model::Lamzu => "Lamzu Atlantis OG V2 PRO · HID".into(),
        Model::Compx => format!("CompX · 2,4 ГГц {id}"),
        Model::Headset(h) => format!("{} · USB", h.title()),
        Model::Standard => {
            let label = i.name();
            let name = label
                .as_deref()
                .map(str::trim)
                .filter(|s| !s.is_empty())
                .unwrap_or("Устройство");
            format!(
                "{} · HID",
                name.chars()
                    .filter(|c| !c.is_control())
                    .take(96)
                    .collect::<String>()
            )
        }
    };
    Some(Reading::new(
        format!("hid:{hash}"),
        title,
        level,
        physical,
        if m == Model::Standard {
            Origin::Standard
        } else {
            Origin::Vendor
        },
    ))
}
fn hid(tx: Sender) -> Result<(), String> {
    let mut groups = BTreeMap::<String, Vec<String>>::new();
    for path in paths::present()? {
        groups.entry(receiver(&path)).or_default().push(path);
    }
    let mut jobs = groups.into_iter().collect::<Vec<_>>();
    jobs.sort_by_key(|(_, paths)| !paths::known(&paths[0]));
    pool(tx, jobs, 8, |(key, paths)| {
        let mut handles = paths
            .iter()
            .filter_map(|path| HidDevice::inspect(path))
            .collect::<Vec<_>>();
        handles.sort_by_key(|i| i.caps.Usage != 0);
        let mut candidates = handles
            .iter()
            .filter_map(|i| model(i).map(|m| (i, m)))
            .collect::<Vec<_>>();
        candidates.sort_by_key(|(_, m)| *m == Model::Standard);
        candidates
            .into_iter()
            .find_map(|(i, m)| hid_reading(&handles, i, m, &key))
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    fn sample(key: &str, container: u128, origin: Origin, pct: i32) -> Reading {
        Reading::new(
            key.into(),
            "Наушники".into(),
            pct,
            Identity {
                container: container_id(container),
                address: None,
            },
            origin,
        )
    }
    #[test]
    fn silent_receiver_does_not_discard_successful_readings() {
        let (sender, receiver) = mpsc::channel();
        emit(&sender, Some(sample("hid:b", 2, Origin::Vendor, 64)));
        let rows = collect(&receiver, Instant::now() + Duration::from_millis(10)).unwrap();
        assert_eq!(rows.len(), 1);
        assert_eq!(rows[0].2, 64);
        emit(&sender, Some(sample("hid:a", 1, Origin::Vendor, 50)));
        assert_eq!(rows.len(), 1);
    }
    #[test]
    fn next_scan_starts_empty_and_reconnection_uses_the_same_key() {
        let scan_once = |pct: Option<i32>| {
            let (sender, receiver) = mpsc::channel();
            emit(
                &sender,
                pct.map(|level| sample("hid:a", 90, Origin::Vendor, level)),
            );
            drop(sender);
            collect(&receiver, Instant::now() + Duration::from_millis(10)).unwrap()
        };
        assert_eq!(scan_once(Some(9))[0].2, 9);
        assert!(scan_once(None).is_empty());
        let last = scan_once(Some(80));
        assert_eq!(last[0].0, "hid:a");
        assert_eq!(last[0].2, 80);
    }
    #[test]
    fn stable_key_freshest_source_and_identical_receivers() {
        let mut sources = vec![
            sample("BTHENUM-PREVIOUS", 1, Origin::Bluetooth, 13),
            sample("BTHLE-NEW", 1, Origin::Gatt, 78),
            sample("hid:a", 2, Origin::Vendor, 13),
            sample("hid:b", 3, Origin::Vendor, 85),
            sample("hid:wrong", 3, Origin::Standard, 62),
            sample("hid:empty", 4, Origin::Standard, -1),
            sample("hid:empty", 5, Origin::Standard, 101),
        ];
        let mut previous = String::new();
        for _ in 0..2 {
            let rows = normalize(
                sources
                    .iter()
                    .map(|d| Reading {
                        item: d.item.clone(),
                        physical: d.physical,
                        origin: d.origin,
                    })
                    .collect(),
            );
            assert_eq!(rows.len(), 3);
            assert_eq!(rows[0].0, "BTHENUM-PREVIOUS");
            assert_eq!(rows[0].2, 78);
            assert_eq!((rows[1].2, rows[2].2), (13, 85));
            assert_ne!(rows[1].1, rows[2].1);
            let fresh = serde_json::to_string(&rows).unwrap();
            if !previous.is_empty() {
                assert_eq!(previous, fresh)
            }
            previous = fresh;
            sources.reverse();
        }
    }
    #[test]
    fn only_a_shared_identity_merges_bluetooth_sources() {
        let mut a = sample("BTHENUM", 7, Origin::Bluetooth, 50);
        let mut b = sample("BTHLE", 8, Origin::Gatt, 80);
        let mut c = sample("BTHLE-other", 7, Origin::Gatt, 10);
        a.physical.address = Some(0x123456788765);
        b.physical.address = a.physical.address;
        c.physical.address = Some(0x123456788766);
        let items = normalize(vec![c, b, a]);
        assert_eq!(items.len(), 2);
        assert_eq!(items[0].0, "BTHENUM");
        assert_eq!(items[0].2, 80);
        assert_eq!(items[1].2, 10);
        assert_eq!(container_id(0xffff_ffff_ffff_ffff), None);
    }
    #[test]
    fn identity_bridge_is_order_independent_and_shared_radios_do_not_mix() {
        let address = 0xffee_4433_1221;
        let bridge = |name: &str, container: u128, origin: Origin, pct: i32, addr: Option<u64>| {
            let mut r = sample(name, container, origin, pct);
            r.physical.address = addr;
            r
        };
        let rows = normalize(vec![
            bridge("hid:1", 7, Origin::Standard, 63, None),
            bridge("BTH", 0, Origin::Bluetooth, 45, Some(address)),
            bridge("LE", 7, Origin::Gatt, 76, Some(address)),
        ]);
        assert_eq!(rows.len(), 1);
        assert_eq!((&*rows[0].0, rows[0].2), ("BTH", 76));
        let rows = normalize(vec![
            bridge("hid:1", 7, Origin::Standard, 63, None),
            bridge("BTH", 7, Origin::Bluetooth, 45, Some(address)),
            bridge("LE", 7, Origin::Gatt, 76, Some(address + 1)),
        ]);
        assert_eq!(rows.iter().map(|r| r.2).collect::<Vec<_>>(), [45, 76, 63]);
    }
    #[test]
    fn source_failures_cannot_fabricate_rows_or_mask_success() {
        let (sender, receiver) = mpsc::channel();
        sender.send(Message::Error("Ошибка".into())).unwrap();
        drop(sender);
        assert_eq!(collect(&receiver, Instant::now()).unwrap_err(), "Ошибка");
        let (sender, receiver) = mpsc::channel();
        sender.send(Message::Error("Ошибка".into())).unwrap();
        pool(sender, vec![Some(55), None], 2, |v| {
            v.map(|pct| sample("hid:a", 8, Origin::Standard, pct))
        })
        .unwrap();
        let rows = collect(&receiver, Instant::now() + Duration::from_secs(2)).unwrap();
        assert_eq!(rows.len(), 1);
        assert_eq!(rows[0].2, 55);
    }
    #[test]
    fn check_vendor_protocols() {
        assert_eq!(kick(&[3, 100, 4]), Some(-2));
        assert_eq!(kick(&[3, 101, 4]), None);
        assert_eq!(kick(&[3, 88, 3]), Some(88));
        let mut packet = [0; 33];
        packet[1] = 0xaa;
        packet[2] = 48;
        packet[6] = 12;
        packet[9] = 43;
        packet[10] = 1;
        assert_eq!(atk(&packet, 12), Some(43));
        assert_eq!(atk(&packet[1..], 12), Some(43));
        assert_eq!(atk(&packet, 13), None);
        packet[10] = 3;
        assert_eq!(atk(&packet, 12), None);
        assert_eq!(heartbeat(&[0, 3, 0, 85, 1]), Some(85));
        assert_eq!(heartbeat(&[3, 0, 250, 1]), None);
        assert_eq!(normalized("ATK_YOGO-75 Pro"), "ATKYOGO75PRO");
    }

    #[test]
    fn validate() {
        assert_eq!(wl(&[0, 0xa1, 0, 0, 2, 0, 0x83, 0, 67]), Some(67));
        assert_eq!(wl(&[0xa1, 0, 0, 2, 0, 0x83, 0, 255]), None);
        assert_eq!(wl(&[1, 0xa1, 0, 0, 2, 0, 0x83, 0, 67]), None);
        assert_eq!(compx(&[0; 17], 9), None);
        let mut packet = [0u8; 17];
        packet[0] = 9;
        packet[1] = 4;
        packet[6] = 35;
        packet[16] = 0x55 - 9 - 4 - 35;
        assert_eq!(compx(&packet, 9), Some(35));
        packet[6] = 34;
        assert_eq!(compx(&packet, 9), None);
    }
    #[test]
    fn distinct_receivers_share_only_their_own_collections() {
        let rx = receiver(r"hid#vid_25a7&pid_fa7c&mi_01&col01#7&abcd&0&0000#{guid}");
        assert_eq!(
            rx,
            receiver(r"HID#VID_25A7&PID_FA7C&MI_01&COL02#7&abcd&0&0001#{guid}")
        );
        assert_ne!(
            rx,
            receiver(r"hid#vid_25a7&pid_fa7c&mi_01&col01#7&abce&0&0000#{guid}")
        );
    }
    #[test]
    fn bluetooth_instance() {
        assert_eq!(
            address(r"BTHENUM\DEV_AABBCCDDEEFF\7&fa&0"),
            Some(0xaabbccddeeff)
        );
        assert_eq!(address(r"BTHENUM\DEV_000000000000\7&fa&0"), None);
    }
}
