//! Private one-shot USB/IP connection to the local usbip-win2 controller.
//! The sole operation is IMPORT of the random, in-memory ID from our attach
//! request. No discovery, remote peers, forwarded USB hardware or other services.
use super::uac::{Device, INPUT, PACKET, PRODUCT, VENDOR};
use std::collections::VecDeque;
use std::io::{self, ErrorKind, Read, Write};
use std::net::{Shutdown, TcpListener, TcpStream};
use std::sync::{
    atomic::{AtomicBool, Ordering},
    mpsc,
};
use std::time::{Duration, Instant};

pub trait Audio {
    fn playback(&mut self, pcm: &[u8]);
    fn capture(&mut self, pcm: &mut [u8]);
    fn idle(&mut self);
}
fn invalid() -> io::Error {
    io::Error::from(ErrorKind::InvalidData)
}
fn num(buf: &[u8], offset: usize) -> u32 {
    u32::from_be_bytes(buf[offset..offset + 4].try_into().unwrap())
}
fn put(buf: &mut [u8], offset: usize, n: u32) {
    buf[offset..offset + 4].copy_from_slice(&n.to_be_bytes());
}

fn handshake(socket: &mut TcpStream, bus: usize, key: &[u8; 32]) -> io::Result<()> {
    let mut req = [0; 40];
    socket.set_nodelay(true)?;
    socket.set_read_timeout(Some(Duration::from_secs(2)))?;
    socket.set_write_timeout(Some(Duration::from_secs(2)))?;
    socket.read_exact(&mut req)?;
    if req[..8] != [1, 17, 128, 3, 0, 0, 0, 0] || req[8..] != *key {
        return Err(invalid());
    }
    let mut info = [0u8; 320];
    info[..4].copy_from_slice(&[1, 17, 0, 3]);
    info[8..16].copy_from_slice(b"/stools/");
    info[16..48].copy_from_slice(key);
    info[264..296].copy_from_slice(key);
    put(&mut info, 296, 1);
    put(&mut info, 300, bus as u32 + 1);
    put(&mut info, 304, 2); // full speed
    info[308..310].copy_from_slice(&VENDOR.to_be_bytes());
    info[310..312].copy_from_slice(&(PRODUCT + bus as u16).to_be_bytes());
    info[312..314].copy_from_slice(&0x0100u16.to_be_bytes());
    info[317..].copy_from_slice(&[1, 1, 2]);
    socket.write_all(&info)?;
    socket.set_read_timeout(None)
}
pub fn accept(
    listener: TcpListener,
    bus: usize,
    key: &[u8; 32],
    stop: &AtomicBool,
) -> io::Result<TcpStream> {
    if !listener.local_addr()?.ip().is_loopback() {
        return Err(invalid());
    }
    listener.set_nonblocking(true)?;
    let start = Instant::now();
    while !stop.load(Ordering::Acquire) && start.elapsed() < Duration::from_secs(12) {
        match listener.accept() {
            Ok((mut socket, peer)) => {
                if peer.ip().is_loopback() {
                    socket.set_nonblocking(false)?;
                    if handshake(&mut socket, bus, key).is_ok() {
                        return Ok(socket);
                    }
                }
            }
            Err(e) if e.kind() == ErrorKind::WouldBlock => {
                std::thread::sleep(Duration::from_millis(4))
            }
            Err(e) => return Err(e),
        }
    }
    Err(ErrorKind::TimedOut.into())
}

#[derive(Default)]
struct Request {
    seq: u32,
    start: u32,
    size: usize,
    input: bool,
    setup: [u8; 8],
    data: Vec<u8>,
    packets: Vec<u8>,
    cursor: usize,
    actual: usize,
    unlink: Option<u32>,
}
impl Request {
    fn read(mut r: impl Read, bus: usize) -> io::Result<Self> {
        let mut h = [0; 48];
        r.read_exact(&mut h)?;
        let seq = num(&h, 4);
        match num(&h, 0) {
            2 => {
                return Ok(Self {
                    seq,
                    unlink: Some(num(&h, 20)),
                    ..Default::default()
                })
            }
            1 => {}
            _ => return Err(invalid()),
        }
        let dir = num(&h, 12);
        let ep = num(&h, 16);
        let size = num(&h, 24) as usize;
        let count = match num(&h, 32) {
            u32::MAX => 0,
            n => n as usize,
        };
        if dir > 1
            || size > 65536
            || count > 256
            || (count == 0) != (ep == 0)
            || (ep != 0 && (ep, dir) != if bus == INPUT { (2, 1) } else { (1, 0) })
        {
            return Err(invalid());
        }
        let mut data = vec![0; if dir == 0 { size } else { 0 }];
        r.read_exact(&mut data)?;
        let mut packets = vec![0u8; count * 16];
        r.read_exact(&mut packets)?;
        let mut last = 0;
        for packet in packets.chunks_exact(16) {
            let offset = num(packet, 0) as usize;
            let len = num(packet, 4) as usize;
            if offset < last || len > PACKET || offset + len > size || !len.is_multiple_of(4) {
                return Err(invalid());
            }
            last = offset + len;
        }
        Ok(Self {
            seq,
            start: num(&h, 28),
            size,
            input: dir == 1,
            setup: h[40..].try_into().unwrap(),
            data,
            packets,
            cursor: 0,
            actual: 0,
            unlink: None,
        })
    }
    fn count(&self) -> usize {
        self.packets.len() / 16
    }
    fn respond(
        &mut self,
        out: &mut impl Write,
        status: i32,
        payload: &[u8],
        actual: usize,
    ) -> io::Result<()> {
        let mut frame = vec![0u8; 48];
        put(&mut frame, 0, if self.unlink.is_some() { 4 } else { 3 });
        put(&mut frame, 4, self.seq);
        put(&mut frame, 20, status as u32);
        if self.unlink.is_none() {
            put(&mut frame, 24, actual as u32);
            if self.packets.is_empty() {
                put(&mut frame, 32, u32::MAX);
            } else {
                put(&mut frame, 28, self.start);
                put(&mut frame, 32, self.count() as u32);
                if status != 0 {
                    put(&mut frame, 36, self.count() as u32);
                }
                for packet in self.packets.chunks_exact_mut(16) {
                    let n = if status == 0 { num(packet, 4) } else { 0 };
                    put(packet, 8, n);
                    put(packet, 12, status as u32);
                }
            }
            frame.extend_from_slice(payload);
            frame.extend_from_slice(&self.packets);
        }
        out.write_all(&frame)
    }
    // One packet represents one millisecond. Service a long USB request in
    // short slices so neither side of the WASAPI bridge waits for 256 ms.
    fn next_slice(&self) -> usize {
        (self.cursor + 5).min(self.count())
    }
    fn wake_at(&self, deadline: Instant) -> Instant {
        deadline - Duration::from_millis((self.count() - self.next_slice()) as u64)
    }
    fn advance(&mut self, streaming: bool, sink: &mut impl Audio) -> bool {
        let next = self.next_slice();
        let packets = &self.packets[16 * self.cursor..16 * next];
        let bytes: usize = packets.chunks_exact(16).map(|p| num(p, 4) as usize).sum();
        if self.input {
            let pos = self.data.len();
            self.data.resize(pos + bytes, 0);
            if streaming && bytes > 0 {
                sink.capture(&mut self.data[pos..]);
            }
        } else if streaming && bytes > 0 {
            let mut pcm = [0u8; 5 * PACKET];
            let mut pos = 0;
            for packet in packets.chunks_exact(16) {
                let offset = num(packet, 0) as usize;
                let len = num(packet, 4) as usize;
                pcm[pos..pos + len].copy_from_slice(&self.data[offset..offset + len]);
                pos += len;
            }
            sink.playback(&pcm[..pos]);
        }
        self.cursor = next;
        self.actual += bytes;
        next == self.count()
    }
    fn complete(mut self, out: &mut impl Write) -> io::Result<()> {
        let payload = if self.input {
            std::mem::take(&mut self.data)
        } else {
            Vec::new()
        };
        self.respond(out, 0, &payload, self.actual)
    }
}

// One bounded queue, one deadline per transfer. A burst of ten queued 10 ms
// transfers must represent 100 ms of sound, not ten transfers finishing at once.
#[derive(Default)]
struct Schedule(VecDeque<(Instant, Request)>);
impl Schedule {
    fn enqueue(&mut self, req: Request, now: Instant) -> io::Result<()> {
        let base = self.0.back().map(|(t, _)| *t).unwrap_or(now).max(now);
        let due = base + Duration::from_millis(req.count() as u64);
        if self.0.len() >= 64 || due.duration_since(now) > Duration::from_millis(650) {
            return Err(invalid());
        }
        self.0.push_back((due, req));
        Ok(())
    }
    fn cancel(&mut self, seq: u32) -> bool {
        if let Some(i) = self.0.iter().position(|(_, r)| r.seq == seq) {
            self.0.remove(i);
            true
        } else {
            false
        }
    }
}
fn process(
    out: &mut impl Write,
    bus: usize,
    rx: mpsc::Receiver<Request>,
    stop: &AtomicBool,
    sink: &mut impl Audio,
) -> io::Result<()> {
    let mut device = Device::new(bus);
    let mut queue = Schedule::default();
    while !stop.load(Ordering::Acquire) {
        let now = Instant::now();
        let wait = match queue.0.front_mut() {
            Some((due, packet)) if packet.wake_at(*due) <= now => {
                if packet.advance(device.streaming, sink) {
                    let (_, packet) = queue.0.pop_front().unwrap();
                    packet.complete(out)?;
                }
                continue;
            }
            Some((due, packet)) => packet.wake_at(*due) - now,
            None => Duration::from_millis(180),
        };
        let mut req = match rx.recv_timeout(wait) {
            Ok(req) => req,
            Err(mpsc::RecvTimeoutError::Disconnected) => break,
            Err(mpsc::RecvTimeoutError::Timeout) => {
                if queue.0.is_empty() {
                    sink.idle();
                }
                continue;
            }
        };
        if let Some(seq) = req.unlink {
            let status = if queue.cancel(seq) { -104 } else { 0 };
            req.respond(out, status, &[], 0)?;
        } else if req.count() > 0 {
            queue.enqueue(req, Instant::now())?;
        } else {
            let was = device.streaming;
            let reply = device.control(&req.setup, &req.data);
            if was && !device.streaming {
                sink.idle();
                for (_, mut pending) in queue.0.drain(..) {
                    pending.respond(out, -104, &[], 0)?;
                }
            }
            if let Some(mut data) = reply {
                data.truncate(req.size);
                let actual = if req.input {
                    data.len()
                } else {
                    data.clear();
                    req.data.len()
                };
                req.respond(out, 0, &data, actual)?;
            } else {
                req.respond(out, -32, &[], 0)?;
            }
        }
    }
    sink.idle();
    Ok(())
}
pub fn run(
    mut socket: TcpStream,
    bus: usize,
    stop: &AtomicBool,
    sink: &mut impl Audio,
) -> io::Result<()> {
    let reader = socket.try_clone()?;
    let (tx, rx) = mpsc::sync_channel(16);
    let input = std::thread::spawn(move || {
        let mut input = io::BufReader::new(reader);
        while let Ok(req) = Request::read(&mut input, bus) {
            if tx.send(req).is_err() {
                break;
            }
        }
    });
    let outcome = process(&mut socket, bus, rx, stop, sink);
    let _ = socket.shutdown(Shutdown::Both);
    let _ = input.join();
    outcome
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::net::Ipv4Addr;
    #[derive(Default)]
    struct Sink {
        captured: usize,
        output: Vec<u8>,
        idle: usize,
    }
    impl Audio for Sink {
        fn capture(&mut self, pcm: &mut [u8]) {
            pcm.fill(0x35);
            self.captured += pcm.len();
        }
        fn playback(&mut self, pcm: &[u8]) {
            self.output.extend_from_slice(pcm);
        }
        fn idle(&mut self) {
            self.idle += 1;
        }
    }
    fn header(seq: u32, dir: u32, ep: u32, size: u32, count: u32) -> [u8; 48] {
        let mut h = [0; 48];
        for (off, n) in [
            (0, 1),
            (4, seq),
            (8, 0x10001),
            (12, dir),
            (16, ep),
            (24, size),
            (32, count),
        ] {
            put(&mut h, off, n);
        }
        h
    }
    fn isochronous(stream: &mut TcpStream, seq: u32, input: bool) {
        let h = header(seq, u32::from(input), if input { 2 } else { 1 }, 1920, 10);
        let mut msg = h.to_vec();
        if !input {
            msg.extend([0xa9; 1920]);
        }
        for n in 0..10u32 {
            msg.extend((n * 192).to_be_bytes());
            msg.extend(192u32.to_be_bytes());
            msg.extend([0; 8]);
        }
        stream.write_all(&msg).unwrap();
    }
    fn get(stream: &mut TcpStream, n: usize) -> Vec<u8> {
        let mut out = vec![0; n];
        stream.read_exact(&mut out).unwrap();
        out
    }
    fn host(bus: usize) {
        let l = TcpListener::bind((Ipv4Addr::LOCALHOST, 0)).unwrap();
        let addr = l.local_addr().unwrap();
        let token = super::super::host::token().unwrap();
        let thread = std::thread::spawn(move || {
            let stop = AtomicBool::new(false);
            let session = accept(l, bus, &token, &stop).unwrap();
            let mut sink = Sink::default();
            run(session, bus, &stop, &mut sink).unwrap();
            sink
        });
        let mut client = TcpStream::connect(addr).unwrap();
        client
            .set_read_timeout(Some(Duration::from_secs(3)))
            .unwrap();
        client.set_nodelay(true).unwrap();
        let mut msg = vec![1, 17, 128, 3, 0, 0, 0, 0];
        msg.extend(token);
        client.write_all(&msg).unwrap();
        let imported = get(&mut client, 320);
        assert_eq!(&imported[..4], &[1, 17, 0, 3]);
        assert_eq!(&imported[264..296], &token);
        assert_eq!(num(&imported, 304), 2);
        let mut desc = header(1, 1, 0, 18, u32::MAX);
        desc[40..].copy_from_slice(&[0x80, 6, 0, 1, 0, 0, 18, 0]);
        client.write_all(&desc).unwrap();
        let result = get(&mut client, 66);
        assert_eq!(num(&result, 0), 3);
        assert_eq!(&result[8..20], &[0; 12]);
        assert_eq!(num(&result, 24), 18);
        assert_eq!(&result[48..50], &[18, 1]);
        let input = bus == INPUT;
        if input {
            // Prior to SET_INTERFACE even a queued request cannot open a mic.
            isochronous(&mut client, 2, true);
            assert_eq!(get(&mut client, 48 + 1920 + 160)[48..1968], [0; 1920]);
        }
        for (seq, alt) in [(3u32, 1u8), (12, 0)] {
            let mut set = header(seq, 0, 0, 0, u32::MAX);
            set[40..].copy_from_slice(&[1, 11, alt, 0, 1, 0, 0, 0]);
            client.write_all(&set).unwrap();
            assert_eq!(num(&get(&mut client, 48), 20), 0);
            if alt == 0 {
                break;
            }
            let now = Instant::now();
            for id in 4..12 {
                isochronous(&mut client, id, input);
            }
            for id in 4..12 {
                let frame = get(&mut client, 48 + 160 + if input { 1920 } else { 0 });
                assert_eq!(num(&frame, 4), id);
                assert_eq!(num(&frame, 24), 1920);
                assert_eq!(num(&frame, 32), 10);
                if input {
                    assert_eq!(frame[48..1968], [0x35; 1920]);
                }
                assert_eq!(num(&frame, frame.len() - 8), 192);
            }
            assert!(now.elapsed() >= Duration::from_millis(70));
        }
        drop(client);
        let sink = thread.join().unwrap();
        assert!(sink.idle >= 2);
        if input {
            assert_eq!(sink.captured, 1920 * 8);
            assert!(sink.output.is_empty());
        } else {
            assert_eq!(sink.output, vec![0xa9; 1920 * 8]);
            assert_eq!(sink.captured, 0);
        }
    }
    #[test]
    fn long_requests_keep_all_samples_and_one_completion() {
        for input in [true, false] {
            let mut req = Request {
                seq: 81,
                input,
                ..Default::default()
            };
            for i in 0..256_u32 {
                req.packets.extend((i * 192).to_be_bytes());
                req.packets.extend(192u32.to_be_bytes());
                req.packets.extend([0; 8]);
                if !input {
                    req.data.extend([i as u8; 192]);
                }
            }
            let deadline = Instant::now() + Duration::from_millis(256);
            let mut last = deadline - Duration::from_millis(256);
            let mut sink = Sink::default();
            for step in 1..=52 {
                let next = req.wake_at(deadline);
                assert!(next > last && next - last <= Duration::from_millis(5));
                last = next;
                assert_eq!(req.advance(true, &mut sink), step == 52);
            }
            assert_eq!(last, deadline);
            if !input {
                assert_eq!(sink.output, req.data);
            }
            let mut reply = Vec::new();
            req.complete(&mut reply).unwrap();
            assert_eq!(num(&reply, 24), 256 * 192);
            assert_eq!(num(&reply, 32), 256);
            if input {
                assert_eq!(sink.captured, 256 * 192);
                assert!(reply[48..48 + 256 * 192].iter().all(|n| *n == 0x35));
            }
        }
    }
    #[test]
    fn loopback_streaming_playback() {
        host(0);
        host(1);
    }
    #[test]
    fn loopback_capture_only_while_active() {
        host(INPUT);
    }
    #[test]
    fn malformed_payloads_and_cancellation() {
        assert!(Request::read(header(4, 1, 2, 65537, 1).as_slice(), INPUT).is_err());
        assert!(Request::read(header(4, 1, 2, 192, 257).as_slice(), INPUT).is_err());
        let mut frame = header(4, 1, 2, 192, 1).to_vec();
        frame.extend([255u8; 16]);
        assert!(Request::read(frame.as_slice(), INPUT).is_err());
        let mut timer = Schedule::default();
        for seq in 0..4 {
            timer
                .enqueue(
                    Request {
                        seq,
                        packets: vec![0; 160],
                        ..Default::default()
                    },
                    Instant::now(),
                )
                .unwrap();
        }
        assert!(timer.cancel(2));
        assert!(!timer.cancel(2));
        assert_eq!(timer.0.len(), 3);
    }
}
