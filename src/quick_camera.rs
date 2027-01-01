//! Private stdio bridge to the camera module. No image ever goes to disk.
use std::{
    collections::VecDeque,
    io::{self, BufRead, BufReader, Read, Write},
    process::Child,
    sync::{Arc, Condvar, Mutex},
    thread,
    time::{Duration, Instant},
};

const RGB: usize = 320 * 180 * 3;
const MAX_AGE: Duration = Duration::from_secs(1);

#[derive(Clone)]
pub(crate) struct Snapshot {
    pub(crate) status: i32,
    pub(crate) active: bool,
    pub(crate) preview: bool,
    pub(crate) frame: bool,
    pub(crate) blur: i32,
    pub(crate) power: i32,
    pub(crate) rvm: bool,
    pub(crate) rgb: Vec<u8>,
}

impl Default for Snapshot {
    fn default() -> Self {
        Self {
            status: 0,
            active: false,
            preview: false,
            frame: false,
            blur: 0,
            power: -1,
            rvm: false,
            rgb: Vec::new(),
        }
    }
}

fn strength(s: &str) -> Option<i32> {
    percent(s).filter(|&n| n == 0 || n >= 5)
}

fn percent(s: &str) -> Option<i32> {
    if s == "0" {
        return Some(0);
    }
    if s.len() > 3 || s.starts_with('0') || !s.bytes().all(|c| c.is_ascii_digit()) {
        return None;
    }
    s.parse().ok().filter(|n| (0..=100).contains(n))
}

fn read_packet(input: &mut impl BufRead) -> io::Result<(Snapshot, bool)> {
    let bad = || io::Error::from(io::ErrorKind::InvalidData);
    let mut line = String::new();
    input.take(48).read_line(&mut line)?;
    let fields = line.strip_suffix('\n').ok_or_else(bad)?;
    let mut parts = fields.split(' ');
    let bit = |s| match s {
        Some("0") => Ok(false),
        Some("1") => Ok(true),
        _ => Err(bad()),
    };
    let acknowledgement = match parts.next() {
        Some("Q") => false,
        Some("A") => true,
        _ => return Err(bad()),
    };
    let status = match parts.next().map(str::as_bytes) {
        Some([b @ b'0'..=b'7']) => (b - b'0') as i32,
        _ => return Err(bad()),
    };
    let mut state = Snapshot {
        status,
        active: bit(parts.next())?,
        preview: bit(parts.next())?,
        frame: bit(parts.next())?,
        blur: parts.next().and_then(strength).ok_or_else(bad)?,
        power: match parts.next() {
            Some("-1") => -1,
            part => part.and_then(percent).ok_or_else(bad)?,
        },
        rvm: false,
        rgb: Vec::new(),
    };
    let size = parts.next();
    let rvm = parts.next();
    // Missing RVM data is accepted from an older adapter. Code 7 was
    // introduced with the RVM field and only acknowledges that action.
    if status == 7 && (!acknowledgement || rvm.is_none()) {
        return Err(bad());
    }
    if let Some(value) = rvm {
        state.rvm = bit(Some(value))?;
    }
    if parts.next().is_some() {
        return Err(bad());
    }
    match size {
        Some("0") => {}
        Some("172800" | "1555200")
            if !acknowledgement && status == 0 && state.active && state.preview =>
        {
            state.rgb.resize(
                if size == Some("172800") {
                    RGB
                } else {
                    960 * 540 * 3
                },
                0,
            );
            input.read_exact(&mut state.rgb)?;
        }
        _ => return Err(bad()),
    }
    Ok((state, acknowledgement))
}

#[derive(Default)]
struct State {
    // At most one value and one toggle per slider, plus priority stop.
    commands: VecDeque<String>,
    stopping: bool,
    waiting_off: bool,
    in_flight: usize,
    block_raw: bool,
    wanted: bool,
    closed: bool,
    last: Snapshot,
    image_at: Option<Instant>,
    dirty: bool,
}

impl State {
    fn queue(&mut self, cmd: &str) -> Result<(), String> {
        if self.closed {
            return Err("Канал камеры закрыт".into());
        }
        let key = match cmd {
            "info" => "info",
            "snapshot" if self.wanted => "snapshot",
            "preview=0" | "preview=1" => "preview=",
            "frame=0" | "frame=1" => "frame=",
            "rvm=0" | "rvm=1" => "rvm=",
            "power=off" | "power=on" => "power=",
            "blur=on" => "blur=",
            _ if cmd.strip_prefix("power=").and_then(percent).is_some() => "power=",
            _ if cmd.strip_prefix("blur=").and_then(strength).is_some() => "blur=",
            _ => return Err("Некорректная команда камеры".into()),
        };
        // Preserve an unsent slider value across toggles. A newer number
        // replaces both because setting a number also enables the control.
        let toggle = |s: &str| matches!(s, "power=on" | "power=off" | "blur=on" | "blur=0");
        self.commands
            .retain(|c| !c.starts_with(key) || toggle(cmd) && !toggle(c));
        // An earlier disable may be in flight while the slider still shows
        // a nonzero radius. Fence every enable, including numeric changes.
        if key == "blur=" && cmd != "blur=0" {
            self.block_raw = true;
            if self.last.blur == 0 && !self.last.rgb.is_empty() {
                self.dirty = true;
                self.last.rgb.clear();
                self.image_at = None;
            }
        }
        if cmd == "preview=0" {
            self.commands.retain(|pending| pending != "snapshot");
            self.wanted = false;
            self.stopping = true;
            // Clear locally now. Only an actual reply can confirm the stop.
            self.last = Snapshot::default();
            self.image_at = None;
            self.dirty = false;
        } else {
            self.commands.push_back(cmd.into());
        }
        Ok(())
    }

    fn next(&mut self) -> Option<String> {
        if self.stopping {
            self.stopping = false;
            self.waiting_off = true;
            self.in_flight += 1;
            return Some("preview=0".into());
        }
        // Drain any in-flight image from the old request before restarting.
        if self.waiting_off {
            return None;
        }
        let cmd = self.commands.pop_front()?;
        self.in_flight += 1;
        if cmd == "preview=1" {
            self.wanted = true;
        }
        Some(cmd)
    }

    fn acknowledge(&mut self, preview: bool) {
        self.in_flight = self.in_flight.saturating_sub(1);
        if self.in_flight == 0 {
            if !preview {
                self.waiting_off = false;
            }
            if self.commands.is_empty() {
                self.block_raw = false;
            }
        }
    }

    fn accept(&mut self, mut packet: Snapshot) {
        if self.closed || (!self.wanted && packet.preview) {
            return;
        }
        // A frame already being written can arrive after the host requested
        // blur. Do not let it repopulate the cleared thumbnail.
        if self.block_raw && packet.preview && packet.blur == 0 && packet.status == 0 {
            return;
        }
        // An immediate info poll must not hide a missing-model error.
        if self.dirty && matches!(self.last.status, 1..=3) && packet.status == 0 {
            return;
        }
        if !packet.rgb.is_empty() {
            self.image_at = Some(Instant::now());
        } else if packet.status == 0
            && packet.active
            && packet.preview
            && self.last.frame == packet.frame
            && self.last.rvm == packet.rvm
            // Settings replies can arrive much faster than the preview.
            // Keep a filtered frame during a drag, never an old raw frame
            // when switching from an unfiltered image to blur.
            && ((self.last.blur == 0 && packet.blur == 0)
                || (self.last.blur > 0 && packet.blur > 0 ))
        {
            packet.rgb = std::mem::take(&mut self.last.rgb);
        } else {
            self.image_at = None;
        }
        self.last = packet;
        self.dirty = true;
    }

    fn latest(&mut self) -> Option<Snapshot> {
        if self.image_at.is_some_and(|t| t.elapsed() >= MAX_AGE) {
            self.last.rgb = Vec::new();
            self.last.status = 6;
            self.image_at = None;
            self.dirty = true;
        }
        std::mem::take(&mut self.dirty).then(|| self.last.clone())
    }
}

#[derive(Default)]
struct Bridge {
    state: Mutex<State>,
    ready: Condvar,
}

impl Bridge {
    fn close(&self) {
        let mut state = self.state.lock().unwrap();
        if !state.closed {
            *state = State {
                closed: true,
                dirty: true,
                last: Snapshot {
                    status: 1,
                    ..Default::default()
                },
                ..Default::default()
            };
            self.ready.notify_one();
        }
    }

    fn write(&self, mut pipe: impl Write) {
        loop {
            let cmd = {
                let mut state = self.state.lock().unwrap();
                loop {
                    if state.closed {
                        drop(state);
                        let _ = pipe.write_all(b"preview=0\n");
                        return;
                    }
                    if let Some(cmd) = state.next() {
                        break cmd;
                    }
                    state = self.ready.wait(state).unwrap();
                }
            };
            if pipe.write_all(format!("{cmd}\n").as_bytes()).is_err() {
                self.close();
                return;
            }
        }
    }

    fn read(&self, pipe: impl Read) {
        let mut reader = BufReader::new(pipe);
        while let Ok((packet, ack)) = read_packet(&mut reader) {
            let mut state = self.state.lock().unwrap();
            if state.closed {
                return;
            }
            if ack {
                state.acknowledge(packet.preview);
            }
            state.accept(packet);
            self.ready.notify_one();
        }
        self.close();
    }
}

pub(crate) struct QuickCamera {
    pub(crate) pid: u32,
    bridge: Arc<Bridge>,
}

impl QuickCamera {
    pub(crate) fn attach(child: &mut Child) -> Result<Self, String> {
        if child.stdin.is_none() || child.stdout.is_none() {
            return Err("Нет каналов связи с камерой".into());
        }
        let input = child.stdin.take().unwrap();
        let output = child.stdout.take().unwrap();
        let camera = Self {
            pid: child.id(),
            bridge: Arc::default(),
        };
        let writer = camera.bridge.clone();
        let reader = camera.bridge.clone();
        thread::Builder::new()
            .name("camera-command".into())
            .spawn(move || writer.write(input))
            .map_err(|e| e.to_string())?;
        thread::Builder::new()
            .name("camera-preview".into())
            .spawn(move || reader.read(output))
            .map_err(|e| e.to_string())?;
        Ok(camera)
    }

    pub(crate) fn send(&self, command: &str) -> Result<(), String> {
        self.bridge.state.lock().unwrap().queue(command)?;
        self.bridge.ready.notify_one();
        Ok(())
    }

    pub(crate) fn latest(&self) -> Option<Snapshot> {
        self.bridge.state.lock().unwrap().latest()
    }
}

// Never join a blocked pipe operation on the UI. The host stops the child
// immediately afterwards, which releases the reader even if the child hangs.
impl Drop for QuickCamera {
    fn drop(&mut self) {
        self.bridge.close();
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn exact_framing() {
        let mut bytes = b"Q 0 1 1 1 48 2 172800\n".to_vec();
        bytes.extend((0..RGB).map(|i| i as u8));
        bytes.extend(b"Q 4 1 1 1 48 -1 0\n");
        let mut input = bytes.as_slice();
        let (image, ack) = read_packet(&mut input).unwrap();
        assert!(!ack);
        assert_eq!(image.power, 2);
        assert_eq!(image.rgb.len(), RGB);
        assert_eq!(&image.rgb[..3], &[0, 1, 2]);
        assert_eq!(read_packet(&mut input).unwrap().0.status, 4);
        let (reply, ack) = read_packet(&mut b"A 7 1 1 0 0 -1 0 0\n".as_slice()).unwrap();
        assert!(ack && reply.status == 7 && !reply.rvm);
        let (current, ack) = read_packet(&mut b"Q 0 1 1 1 48 2 0 1\n".as_slice()).unwrap();
        assert!(!ack && current.rvm);
        for bad in [
            "",
            "Q 0 1 1 0 5 -1 0",
            "Q 0 1 1 1 0 -1 172800\nshort",
            "Q 4 1 1 1 5 -1 172800\n",
            "A 0 1 1 1 5 -1 172800\n",
            "Q 0 0 1 0 5 -1 172800\n",
            "Q 0 1 1 0 5 -1 2147483647\n",
            "Q 0 1 1 0 4 -1 0\n",
            "Q 0 1 1 2 5 -1 0\n",
            "Q 0 1 1 0 5 -1 0 x\n",
            "Q 7 0 0 0 0 -1 0\n",
            "Q 7 0 0 0 0 -1 0 0\n",
            "A 7 1 1 0 0 -1 0\n",
        ] {
            assert!(read_packet(&mut bad.as_bytes()).is_err());
        }
        let huge = [b'0'; 5000];
        let mut input = huge.as_slice();
        assert!(read_packet(&mut input).is_err());
        assert_eq!(input.len(), huge.len() - 48);
    }

    #[test]
    fn stop_overtakes_flood_and_fences_old_frames() {
        let mut state = State::default();
        for bad in [
            "",
            "preview=2",
            "info\npreview=1",
            "frame=-1",
            "blur=4",
            "blur=101",
            "blur=+7",
            "blur=09",
            "power=",
            "power=00",
            "power=+5",
            "power=-1",
            "power=101",
            "power=off\npreview=1",
        ] {
            assert!(state.queue(bad).is_err());
        }
        for i in 0..1000 {
            state.queue("preview=1").unwrap();
            state.queue("info").unwrap();
            state.queue("frame=0").unwrap();
            state.queue(&format!("power={}", i % 101)).unwrap();
            state.queue("power=off").unwrap();
            state.queue(&format!("blur={}", 5 + i % 96)).unwrap();
        }
        assert_eq!(state.commands.len(), 6);
        state.queue("preview=0").unwrap();
        state.queue("preview=1").unwrap();
        assert_eq!(state.next().as_deref(), Some("preview=0"));
        assert!(state.next().is_none());
        state.accept(video());
        assert!(state.latest().is_none());
        state.accept(Snapshot::default());
        assert!(state.next().is_none());
        state.acknowledge(false);
        assert_eq!(state.next().as_deref(), Some("info"));
        assert_eq!(state.next().as_deref(), Some("frame=0"));
        assert_eq!(state.next().as_deref(), Some("power=90"));
        assert_eq!(state.next().as_deref(), Some("power=off"));
        assert_eq!(state.next().as_deref(), Some("blur=44"));
        assert_eq!(state.next().as_deref(), Some("preview=1"));
    }

    #[test]
    fn diffusion_preserves_the_filtered_frame_even_at_zero() {
        let mut state = State::default();
        for n in -1..=100 {
            let line = format!("Q 0 0 0 0 0 {n} 0\n");
            let (packet, _) = read_packet(&mut line.as_bytes()).unwrap();
            assert_eq!(packet.power, n);
            assert!(!packet.active && !packet.preview);
        }
        for bad in ["-2", "+2", "02", "101", "off", ""] {
            let line = format!("Q 0 1 1 0 5 {bad} 0\n");
            assert!(read_packet(&mut line.as_bytes()).is_err());
        }
        state.queue("power=off").unwrap();
        state.queue("power=0").unwrap();
        assert_eq!(state.next().as_deref(), Some("power=0"));
        assert!(state.next().is_none() && !state.wanted);
        state.wanted = true;
        state.accept(Snapshot {
            blur: 10,
            power: 1,
            ..video()
        });
        let stamp = state.image_at;
        let reply = |power| Snapshot {
            active: true,
            preview: true,
            blur: 55,
            power,
            ..Default::default()
        };
        state.accept(reply(2));
        assert_eq!(state.latest().unwrap().rgb.len(), RGB);
        assert_eq!(state.image_at, stamp);
        state.accept(Snapshot {
            blur: 55,
            power: 0,
            ..video()
        });
        state.accept(reply(-1));
        assert_eq!(state.latest().unwrap().rgb.len(), RGB);
    }

    #[test]
    fn toggles_retain_values_and_stop_cancels_pending_start() {
        let mut state = State::default();
        for cmd in [
            "preview=1",
            "blur=72",
            "power=3",
            "blur=0",
            "power=off",
            "blur=on",
            "power=on",
            "preview=0",
        ] {
            state.queue(cmd).unwrap();
        }
        assert_eq!(state.next().as_deref(), Some("preview=0"));
        state.acknowledge(false);
        for cmd in ["blur=72", "power=3", "blur=on", "power=on"] {
            assert_eq!(state.next().as_deref(), Some(cmd));
        }
        assert!(state.next().is_none() && !state.wanted);
    }

    #[test]
    fn late_raw_after_blur_is_blocked_until_command_reply() {
        let mut state = State {
            wanted: true,
            ..Default::default()
        };
        let raw = || Snapshot {
            blur: 0,
            power: 0,
            ..video()
        };
        state.accept(raw());
        assert_eq!(state.latest().unwrap().rgb.len(), RGB);
        state.queue("info").unwrap();
        state.next();
        state.queue("blur=42").unwrap();
        assert!(state.latest().unwrap().rgb.is_empty());
        state.next();
        state.acknowledge(true); // earlier info
        state.accept(raw());
        assert!(state.latest().is_none());
        let (reply, ack) = read_packet(&mut b"A 0 1 1 0 42 -1 0\n".as_slice()).unwrap();
        assert!(ack);
        state.acknowledge(reply.preview);
        state.accept(reply);
        assert!(state.latest().unwrap().rgb.is_empty());
        state.accept(Snapshot {
            blur: 42,
            ..video()
        });
        assert_eq!(state.latest().unwrap().rgb.len(), RGB);
    }

    #[test]
    fn late_raw_after_inflight_disable_and_radius_change() {
        let mut state = State {
            wanted: true,
            ..Default::default()
        };
        state.accept(Snapshot {
            blur: 55,
            ..video()
        });
        assert_eq!(state.latest().unwrap().rgb.len(), RGB);
        state.queue("blur=0").unwrap();
        assert_eq!(state.next().as_deref(), Some("blur=0"));
        state.queue("blur=72").unwrap();
        assert_eq!(state.next().as_deref(), Some("blur=72"));
        state.acknowledge(true);
        state.accept(Snapshot { blur: 0, ..video() });
        assert!(state.latest().is_none());
        state.acknowledge(true);
        state.accept(Snapshot {
            blur: 72,
            ..video()
        });
        assert_eq!(state.latest().unwrap().rgb.len(), RGB);
    }

    fn video() -> Snapshot {
        Snapshot {
            active: true,
            preview: true,
            rgb: vec![7; RGB],
            ..Default::default()
        }
    }

    #[test]
    fn single_frame_info_expiry_and_privacy() {
        let mut state = State {
            wanted: true,
            ..Default::default()
        };
        state.accept(video());
        assert_eq!(state.latest().unwrap().rgb.len(), RGB);
        assert!(state.latest().is_none());
        state.accept(Snapshot {
            active: true,
            preview: true,
            ..Default::default()
        });
        assert_eq!(state.latest().unwrap().rgb[0], 7);
        state.image_at = Some(Instant::now() - MAX_AGE);
        assert!(state.latest().unwrap().rgb.is_empty());
        assert!(state.latest().is_none());
        for status in [2, 3, 4, 6] {
            state.accept(video());
            state.accept(Snapshot {
                active: true,
                preview: true,
                status,
                ..Default::default()
            });
            if status == 2 || status == 3 {
                state.accept(video());
            }
            let current = state.latest().unwrap();
            assert!(current.rgb.is_empty());
            assert_eq!(current.status, status);
        }
    }

    #[test]
    fn drop_discards_queue_and_signals_worker() {
        let bridge = Arc::new(Bridge::default());
        let client = QuickCamera {
            pid: 42,
            bridge: bridge.clone(),
        };
        assert_eq!(client.pid, 42);
        client.send("preview=1").unwrap();
        client.send("frame=1").unwrap();
        drop(client);
        let mut out = Vec::new();
        bridge.write(&mut out);
        assert_eq!(out, b"preview=0\n");
    }

    #[test]
    fn info_does_not_hide_rejected_action() {
        let mut state = State::default();
        state.accept(Snapshot {
            status: 3,
            ..Default::default()
        });
        state.accept(Snapshot::default());
        assert_eq!(state.latest().unwrap().status, 3);
    }

    #[test]
    fn unrelated_child_output_closes_channel() {
        use std::process::{Command, Stdio};
        // List tests without running any child test or external application.
        let mut child = Command::new(std::env::current_exe().unwrap())
            .args(["--list", "--exact", "no-such-test"])
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .spawn()
            .unwrap();
        let client = QuickCamera::attach(&mut child).unwrap();
        assert_eq!(client.pid, child.id());
        assert!(child.stdin.is_none() && child.stdout.is_none());
        child.wait().unwrap();
        let start = Instant::now();
        while client.latest().is_none() {
            assert!(start.elapsed() < Duration::from_secs(5));
            thread::sleep(Duration::from_millis(5));
        }
        assert!(client.send("preview=1").is_err());
    }
}
