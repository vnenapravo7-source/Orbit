// Only documented, read-only status requests on the exact vendor collections.
// Device IDs and packet fields are cross-checked against the HeadsetControl
// support tables listed in docs/battery.md. No settings or pairing commands.
use super::{listen, listen_for, HidDevice};
use windows::Win32::Devices::HumanInterfaceDevice::{HidP_Input, HidP_Output};

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub(super) enum Headset {
    Nova5,
    Nova3,
    Nova7,
    Nova7Steps,
    SevenPlus,
    Cloud2,
    Cloud3s,
    InzoneBuds,
    Void,
    Hs70,
}
use Headset::*;

impl Headset {
    pub(super) fn detect(
        vid: u16,
        pid: u16,
        page: u16,
        usage: u16,
        interface: i32,
    ) -> Option<Self> {
        match (vid, pid, page, usage, interface) {
            (0x1038, 0x2232 | 0x2253, 0xffc0, 0x01, 3) => Some(Nova5),
            (0x1038, 0x2269 | 0x226d, 0xffc0, 0x01, 3) => Some(Nova3),
            (
                0x1038,
                0x22a1 | 0x227e | 0x2258 | 0x229e | 0x22ad | 0x22a9 | 0x22a5 | 0x22a7 | 0x2298,
                0xffc0,
                0x01,
                3,
            ) => Some(Nova7),
            (0x1038, 0x2202 | 0x2206 | 0x220a | 0x223a | 0x227a | 0x22a4, 0xffc0, 0x01, 3) => {
                Some(Nova7Steps)
            }
            (0x1038, 0x220e | 0x2212 | 0x2216 | 0x2236, 0xffc0, 0x01, 3) => Some(SevenPlus),
            (0x03f0, 0x0696 | 0x018b, 0xff90, 0x0303, 0) => Some(Cloud2),
            (0x03f0, 0x02cc, 0x01c0, 0x01, 3) => Some(Cloud3s),
            (0x054c, 0x0ec2, 0xff00..=0xffff, _, _) => Some(InzoneBuds),
            (0x1b1c, 0x0a38 | 0x0a4f, 0xffc5, 1, 3) => Some(Hs70),
            (
                0x1b1c,
                0x1b1c | 0x1b27 | 0x0a14 | 0x0a16 | 0x0a17 | 0x0a1d | 0x0a1a | 0x1b2a | 0x1b23
                | 0x1b29 | 0x0a55 | 0x0a51 | 0x0a52 | 0x0a2b | 0x0a75 | 0x0a56,
                0xffc5,
                1,
                3,
            ) => Some(Void),
            _ => None,
        }
    }
    pub(super) fn passive(self) -> bool {
        self == InzoneBuds
    }
    pub(super) fn title(self) -> &'static str {
        match self {
            Nova5 => "SteelSeries Arctis Nova 5",
            Nova3 => "SteelSeries Arctis Nova 3",
            Nova7 => "SteelSeries Arctis Nova 7",
            Nova7Steps => "SteelSeries Arctis Nova 7 · шаг 25%",
            SevenPlus => "SteelSeries Arctis 7+ · шаг 25%",
            Cloud2 => "HyperX Cloud II Wireless",
            Cloud3s => "HyperX Cloud III S Wireless",
            InzoneBuds => "Sony INZONE Buds · минимум",
            Void => "Corsair Void",
            Hs70 => "Corsair HS70",
        }
    }
    fn response(self, packet: &[u8]) -> Option<i32> {
        match self {
            InzoneBuds => {
                if packet.len() != 64 || packet[..3] != [2, 0x12, 4] {
                    return None;
                }
                let (right, left) = (packet[14], packet[16]);
                if right > 100
                    || left > 100
                    || right.wrapping_add(left).wrapping_add(117) != packet[19]
                {
                    return None;
                }
                Some(i32::from(right.min(left)))
            }
            Hs70 | Void => {
                let [0x64, 0, raw, 0xb1, 1 | 2 | 4 | 5, ..] = packet else {
                    return None;
                };
                let n = raw & 0x7f;
                (n <= 100).then_some(i32::from(n))
            }
            Cloud2 => {
                let [6, 0xff, 0xbb, 2, _, hi, lo, n, ..] = packet else {
                    return None;
                };
                (*n <= 100 && (*hi != 0 || *lo != 0)).then_some(*n as i32)
            }
            Cloud3s => {
                let [0x0c, 2, 3, 1, 0, 6, n, _, _, ..] = packet else {
                    return None;
                };
                (*n <= 100).then_some(*n as i32)
            }
            _ => {
                let b = packet.strip_prefix(&[0]).unwrap_or(packet);
                if b.len() < 4 || b[0] != 0xb0 {
                    return None;
                }
                match self {
                    Nova3 | Nova5 if b.len() >= 16 && b[1] != 0x02 && b[3] <= 100 && b[4] <= 2 => {
                        Some(b[3] as i32)
                    }
                    Nova7 if b[3] != 0 && b[3] != 0xff && b[2] <= 100 => Some(b[2] as i32),
                    Nova7Steps if b[3] != 0 && b[3] != 0xff && b[2] <= 4 => {
                        Some(i32::from(b[2]) * 25)
                    }
                    SevenPlus if b[1] != 1 && b[1] != 0xff && b[2] <= 4 => {
                        Some(i32::from(b[2]) * 25)
                    }
                    _ => None,
                }
            }
        }
    }
    pub(super) fn read(self, d: &HidDevice) -> Option<i32> {
        match self {
            InzoneBuds => {
                if d.caps.InputReportByteLength != 64 || !d.has(HidP_Input, 2) {
                    return None;
                }
                return listen_for(d, 1900, |p| self.response(p));
            }
            Hs70 | Void => {
                if !d.has(HidP_Output, 0xc9)
                    || !d.has(HidP_Input, 0x64)
                    || d.write(&[0xc9, 0x64])? != 2
                {
                    return None;
                }
            }
            Cloud2 => {
                if !d.has(HidP_Output, 6) || !d.has(HidP_Input, 6) {
                    return None;
                }
                let mut status = [0; 52];
                status[..4].copy_from_slice(&[6, 0xff, 0xbb, 2]);
                if d.write(&status)? < status.len() {
                    return None;
                }
            }
            Cloud3s => {
                if !d.has(HidP_Output, 0x0c) || !d.has(HidP_Input, 0x0c) {
                    return None;
                }
                let mut status = [0; 64];
                status[..6].copy_from_slice(&[0x0c, 2, 3, 1, 0, 2]);
                if d.write(&status)? < status.len() {
                    return None;
                }
                let connected = listen(d, |packet| match packet {
                    [0x0c, 2, 3, 1, 0, 2, state, ..] => Some(*state as i32),
                    _ => None,
                })?;
                if connected != 2 {
                    return None;
                }
                status[5] = 6;
                if d.write(&status)? < status.len() {
                    return None;
                }
            }
            Nova5 | Nova3 | Nova7 | Nova7Steps | SevenPlus => {
                if d.write(&[0, 0xb0])? < 2 {
                    return None;
                }
            }
        }
        listen(d, |packet| self.response(packet))
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn exact_headset_collections_only() {
        assert_eq!(Headset::detect(0x1038, 0x227e, 0xffc0, 1, 3), Some(Nova7));
        assert_eq!(Headset::detect(0x1038, 0x227e, 0xffc0, 1, 2), None);
        assert_eq!(
            Headset::detect(0x1038, 0x2202, 0xffc0, 1, 3),
            Some(Nova7Steps)
        );
        assert_eq!(Headset::detect(0x03f0, 0x02cc, 0x01c0, 1, 3), Some(Cloud3s));
        for page in [0x0c, 0x0b, 0xff90, 0xff82] {
            assert_eq!(Headset::detect(0x10d6, 0x4801, page, 0x303, 0), None);
        }
    }
    #[test]
    fn sony_passive_and_corsair_connected_only() {
        assert_eq!(
            Headset::detect(0x054c, 0x0ec2, 0xff04, 0, 5),
            Some(InzoneBuds)
        );
        assert_eq!(Headset::detect(0x054c, 0x0ec2, 0x0001, 0, 5), None);
        assert!(InzoneBuds.passive());
        let mut p = [0u8; 64];
        p[..3].copy_from_slice(&[2, 0x12, 4]);
        p[14] = 62;
        p[16] = 97;
        p[19] = 20;
        assert_eq!(InzoneBuds.response(&p), Some(62));
        p[19] = 0;
        assert_eq!(InzoneBuds.response(&p), None);
        assert_eq!(InzoneBuds.response(&p[..15]), None);
        assert_eq!(Headset::detect(0x1b1c, 0x0a38, 0xffc5, 1, 3), Some(Hs70));
        assert_eq!(Headset::detect(0x1b1c, 0x0a38, 0xffc5, 1, 0), None);
        assert_eq!(Hs70.response(&[0x64, 0, 0x80 | 83, 0xb1, 4]), Some(83));
        for n in [0, 3, 7, 255] {
            assert_eq!(Void.response(&[0x64, 0, 71, 0xb1, n]), None)
        }
        assert_eq!(Void.response(&[0x64, 0, 110, 0xb1, 2]), None);
    }
    #[test]
    fn status_rejects_wrong_opcode_disconnected_and_invalid_values() {
        let mut nova = [0u8; 16];
        nova[..5].copy_from_slice(&[0xb0, 0, 1, 85, 0]);
        assert_eq!(Nova5.response(&nova), Some(85));
        nova[1] = 2;
        assert_eq!(Nova5.response(&nova), None);
        for b in [
            &[][..],
            &[0xb0, 0, 5],
            &[0xb0, 0, 20, 0],
            &[0xb0, 0, 255, 1],
            &[0x20, 0, 93, 1],
        ] {
            assert_eq!(Nova7.response(b), None);
        }
        assert_eq!(Nova7.response(&[0, 0xb0, 0, 82, 1]), Some(82));
        assert_eq!(Nova7Steps.response(&[0xb0, 0, 3, 1]), Some(75));
        assert_eq!(Nova7Steps.response(&[0xb0, 0, 5, 1]), None);
        assert_eq!(SevenPlus.response(&[0xb0, 1, 3, 0]), None);
        assert_eq!(
            Cloud2.response(&[6, 255, 187, 2, 0, 0x0f, 0x20, 68]),
            Some(68)
        );
        assert_eq!(Cloud2.response(&[6, 255, 187, 2, 0, 0, 0, 0]), None);
        assert_eq!(Cloud3s.response(&[12, 2, 3, 1, 0, 6, 85, 15, 32]), Some(85));
        assert_eq!(Cloud3s.response(&[12, 2, 3, 1, 0, 6, 255, 15, 32]), None);
        assert_eq!(Cloud3s.response(&[12, 2, 3, 0, 0, 6, 85, 15, 32]), None);
    }
}
