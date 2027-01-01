//! USB Audio 1.0 at full speed. Each device has exactly one direction.
//! Endpoint volume/mute are software controls of the Windows audio engine.
pub const NAMES: [&str; 3] = ["sTools Gaming", "sTools Chat", "sTools Microphone"];
pub const SERIALS: [&str; 3] = ["STGAMING01", "STCHAT01", "STMIC01"];
pub const VENDOR: u16 = 0xffff; // local, never exported as physical hardware
pub const PRODUCT: u16 = 0xe501;
pub const PACKET: usize = 48 * 2 * 2;
pub const RATE: [u8; 3] = [0x80, 0xbb, 0];
pub const INPUT: usize = 2;

#[derive(Default)]
pub struct Device {
    pub bus: usize,
    pub streaming: bool,
    configuration: u8,
}

fn usb_string(s: &str) -> Vec<u8> {
    let mut bytes = vec![0, 3];
    bytes.extend(s.encode_utf16().take(126).flat_map(u16::to_le_bytes));
    bytes[0] = bytes.len() as u8;
    bytes
}
impl Device {
    pub fn new(bus: usize) -> Self {
        Self {
            bus,
            // USB/IP imports a device in its configured state. A subsequent
            // SET_CONFIGURATION(0) revokes all streaming permissions.
            configuration: 1,
            ..Default::default()
        }
    }

    fn config(&self) -> Vec<u8> {
        // AC interface, header, input terminal, output terminal. No hardware gain.
        let (source, sink, link, ep, attr) = if self.bus == INPUT {
            (2, 1, 2, 0x82, 0x0d) // physical mic -> USB IN synchronous
        } else {
            (1, 3, 1, 1, 0x09) // USB OUT adaptive -> headphones
        };
        let mut bytes = vec![
            9,
            2,
            0,
            0,
            2,
            1,
            0,
            0x80,
            1,
            9,
            4,
            0,
            0,
            0,
            1,
            1,
            0,
            0,
            9,
            0x24,
            1,
            0,
            1,
            30,
            0,
            1,
            1,
            12,
            0x24,
            2,
            1,
            1,
            source,
            0,
            2,
            3,
            0,
            0,
            2,
            9,
            0x24,
            3,
            2,
            if self.bus == INPUT { 1 } else { 2 }, // USB streaming or headphones, respectively.
            sink,
            0,
            1,
            2,
            // AS alt 0 releases bandwidth. Alt 1 is stereo, signed PCM.
            9,
            4,
            1,
            0,
            0,
            1,
            2,
            0,
            0,
            9,
            4,
            1,
            1,
            1,
            1,
            2,
            0,
            0,
            7,
            0x24,
            1,
            link,
            1,
            1,
            0,
            11,
            0x24,
            2,
            1,
            2,
            2,
            16,
            1,
            RATE[0],
            RATE[1],
            RATE[2],
            9,
            5,
            ep,
            attr,
            PACKET as u8,
            0,
            1,
            0,
            0,
            7,
            0x25,
            1,
            0,
            0,
            0,
            0,
        ];
        let len = bytes.len() as u16;
        bytes[2..4].copy_from_slice(&len.to_le_bytes());
        bytes
    }

    fn descriptor(&self, kind: u8, index: u8) -> Option<Vec<u8>> {
        Some(match (kind, index) {
            (1, 0) => {
                let mut bytes = vec![18, 1, 0x10, 1, 0, 0, 0, 64, 0, 0, 0, 0, 0, 1, 1, 2, 3, 1];
                bytes[8..10].copy_from_slice(&VENDOR.to_le_bytes());
                bytes[10..12].copy_from_slice(&(PRODUCT + self.bus as u16).to_le_bytes());
                bytes
            }
            (2, 0) => self.config(),
            (3, 0) => vec![4, 3, 9, 4],
            (3, 1) => usb_string("sTools"),
            (3, 2) => usb_string(NAMES[self.bus]),
            (3, 3) => usb_string(SERIALS[self.bus]),
            _ => return None,
        })
    }

    // Return None for a control-pipe STALL, especially unsupported string
    // descriptors and USB 2.0 queries. Never trust host-provided lengths.
    pub fn control(&mut self, setup: &[u8; 8], payload: &[u8]) -> Option<Vec<u8>> {
        let [kind, request, lo, hi, i, j, l, h] = *setup;
        let size = u16::from_le_bytes([l, h]) as usize;
        let mut reply = match (kind, request) {
            (0x80..=0x82, 0 | 12) => vec![0, 0],
            (0..=2, 1 | 3) | (0, 5) => vec![],
            (0x80, 6) => self.descriptor(hi, lo)?,
            (0x80, 8) => vec![self.configuration],
            (0, 9) if lo < 2 && hi == 0 => {
                self.configuration = lo;
                self.streaming = false;
                vec![]
            }
            (0x81, 10) if j == 0 && i < 2 => vec![u8::from(i == 1 && self.streaming)],
            (1, 11) if self.configuration == 1 && i < 2 && j == 0 && lo <= i && hi == 0 => {
                if i == 1 {
                    self.streaming = lo == 1;
                }
                vec![]
            }
            (0x22 | 0xa2, _) if hi == 1 && i == if self.bus == INPUT { 0x82 } else { 1 } => {
                match (kind, request) {
                    (0x22, 1) if payload == RATE => vec![],
                    (0xa2, 0x81..=0x83) => RATE.to_vec(),
                    (0xa2, 0x84) => vec![1, 0, 0],
                    _ => return None,
                }
            }
            _ => return None,
        };
        reply.truncate(size);
        Some(reply)
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn topology_has_single_valid_stream() {
        for bus in 0..3 {
            let mut d = Device::new(bus);
            assert_eq!(
                d.control(&[128, 6, 0, 1, 0, 0, 8, 0], &[]).unwrap().len(),
                8
            );
            let config = d.control(&[128, 6, 0, 2, 0, 0, 0xff, 0], &[]).unwrap();
            assert_eq!(config.len(), config[2] as usize);
            assert_eq!(config[4], 2);
            let mut stream_count = 0;
            let mut cursor = &config[..];
            while !cursor.is_empty() {
                let n = cursor[0] as usize;
                assert!((2..=cursor.len()).contains(&n));
                if cursor[1] == 5 {
                    assert_eq!(cursor[2], if bus == INPUT { 130 } else { 1 });
                    assert_eq!(cursor[4], 192);
                    stream_count += 1;
                }
                cursor = &cursor[n..];
            }
            assert_eq!(stream_count, 1);
            let name = d.control(&[128, 6, 2, 3, 9, 4, 255, 0], &[]).unwrap();
            let text = String::from_utf16(
                &name[2..]
                    .chunks_exact(2)
                    .map(|p| u16::from_le_bytes([p[0], p[1]]))
                    .collect::<Vec<_>>(),
            )
            .unwrap();
            assert_eq!(hub::routes::virtual_id(&text), Some(bus));
            assert!(d.control(&[128, 6, 0, 6, 0, 0, 8, 0], &[]).is_none());
        }
    }
    #[test]
    fn reset_rejects_alt_until_configured() {
        let mut d = Device::new(INPUT);
        let play = [1, 11, 1, 0, 1, 0, 0, 0];
        assert!(d.control(&play, &[]).is_some());
        assert!(d.control(&[0, 9, 0, 0, 0, 0, 0, 0], &[]).is_some());
        assert!(d.control(&play, &[]).is_none());
        assert!(!d.streaming);
        assert!(d.control(&[0, 9, 1, 0, 0, 0, 0, 0], &[]).is_some());
        assert!(d.control(&play, &[]).is_some() && d.streaming);
    }
    #[test]
    fn start_stop_and_frequency() {
        let mut d = Device::new(INPUT);
        assert!(d.control(&[0, 9, 1, 0, 0, 0, 0, 0], &[]).is_some());
        assert!(!d.streaming);
        assert!(d.control(&[1, 11, 1, 0, 1, 0, 0, 0], &[]).is_some());
        assert!(d.streaming);
        assert_eq!(
            d.control(&[0xa2, 0x81, 0, 1, 130, 0, 3, 0], &[]).unwrap(),
            RATE
        );
        assert!(d
            .control(&[0x22, 1, 0, 1, 130, 0, 3, 0], &[0x44, 0xac, 0])
            .is_none());
        assert!(d.control(&[1, 11, 0, 0, 1, 0, 0, 0], &[]).is_some());
        assert!(!d.streaming);
    }
}
