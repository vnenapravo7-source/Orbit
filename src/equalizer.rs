//! One coefficient implementation drives both the plotted transfer function
//! and the 48 kHz stereo processor. Q uses tenths for compatibility with 0.4.
use crate::core::Profile;
use std::f64::consts::TAU;

pub const SAMPLE_RATE: f64 = 48000.;
pub const SLOTS: usize = 10;
pub const DISABLED: u8 = 0;
pub const PEAK: u8 = 1;
pub const LOW_SHELF: u8 = 2;
pub const HIGH_SHELF: u8 = 3;
pub const HIGH_PASS: u8 = 4;
pub const LOW_PASS: u8 = 5;
pub const NOTCH: u8 = 6;

#[derive(Clone, Copy, Debug)]
pub struct Coefficients {
    pub b: [f64; 3],
    pub a: [f64; 2],
}
impl Coefficients {
    /// RBJ Audio EQ Cookbook. The shelves use Q directly, not the slope
    /// parameter S. High-pass, low-pass and notch have no independent gain.
    pub fn design(kind: u8, hz: f64, gain: f64, q: f64) -> Option<Self> {
        if !hz.is_finite()
            || !gain.is_finite()
            || !q.is_finite()
            || kind == DISABLED
            || (kind <= HIGH_SHELF && gain == 0.)
        {
            return None;
        }
        let (s, c) = (TAU * hz.clamp(20., 20000.) / SAMPLE_RATE).sin_cos();
        let a = 10f64.powf(gain.clamp(-12., 12.) / 40.);
        let alpha = s / (2. * q.clamp(0.1, 20.));
        let beta = 2. * a.sqrt() * alpha;
        let (p, m) = (a + 1., a - 1.);
        let (b0, b1, b2, a0, a1, a2) = match kind {
            PEAK => (
                1. + alpha * a,
                -2. * c,
                1. - alpha * a,
                1. + alpha / a,
                -2. * c,
                1. - alpha / a,
            ),
            LOW_SHELF => (
                a * (p - m * c + beta),
                2. * a * (m - p * c),
                a * (p - m * c - beta),
                p + m * c + beta,
                -2. * (m + p * c),
                p + m * c - beta,
            ),
            HIGH_SHELF => (
                a * (p + m * c + beta),
                -2. * a * (m + p * c),
                a * (p + m * c - beta),
                p - m * c + beta,
                2. * (m - p * c),
                p - m * c - beta,
            ),
            HIGH_PASS => (
                (1. + c) / 2.,
                -(1. + c),
                (1. + c) / 2.,
                1. + alpha,
                -2. * c,
                1. - alpha,
            ),
            LOW_PASS => (
                (1. - c) / 2.,
                1. - c,
                (1. - c) / 2.,
                1. + alpha,
                -2. * c,
                1. - alpha,
            ),
            NOTCH => (1., -2. * c, 1., 1. + alpha, -2. * c, 1. - alpha),
            _ => return None,
        };
        Some(Self {
            b: [b0 / a0, b1 / a0, b2 / a0],
            a: [a1 / a0, a2 / a0],
        })
    }
    fn response_db(&self, hz: f64) -> f64 {
        let (s, c) = (TAU * hz / SAMPLE_RATE).sin_cos();
        let square = |[x, y, z]: [f64; 3]| {
            // Multiply by e^jw, leaving the magnitude unchanged.
            let real = y + (x + z) * c;
            let imag = (x - z) * s;
            real * real + imag * imag
        };
        10. * (square(self.b).max(1e-32) / square([1., self.a[0], self.a[1]]).max(1e-32)).log10()
    }
}
pub fn coefficients(p: &Profile) -> impl Iterator<Item = Coefficients> + '_ {
    let points = (0..SLOTS).map(|i| (p.shape[i], p.hz[i], p.bands[i], p.q[i] as f64 / 10.));
    points
        .chain([
            (LOW_SHELF, 130., p.quick[0] as f64, 0.707),
            (PEAK, 1600., p.quick[1] as f64, 0.8),
            (HIGH_SHELF, 6000., p.quick[2] as f64, 0.707),
        ])
        .filter_map(|(kind, hz, db, q)| Coefficients::design(kind, hz, db, q))
}
pub fn curve(p: &Profile) -> [f32; 385] {
    let filters: Vec<_> = coefficients(p).collect();
    std::array::from_fn(|i| {
        let hz = 20. * 1000f64.powf(i as f64 / 384.);
        let db = if p.bypass {
            0.
        } else {
            filters.iter().map(|f| f.response_db(hz)).sum::<f64>()
        };
        db.clamp(-12., 12.) as f32
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn filter_landmarks_and_fractional_tuning() {
        let hz = 6540.8;
        let db = |kind, h| {
            Coefficients::design(kind, hz, 5.3, 1.)
                .unwrap()
                .response_db(h)
        };
        assert!((db(PEAK, hz) - 5.3).abs() < 1e-9);
        assert!(db(LOW_SHELF, 22.) > 5.29);
        assert!(db(HIGH_SHELF, 23500.) > 5.29);
        assert!(db(NOTCH, hz) < -100.);
        assert!(db(HIGH_PASS, 50.) < -70.);
        assert!(db(LOW_PASS, 23000.) < -40.);
        assert!(Coefficients::design(DISABLED, hz, 12., 1.).is_none());
    }
    #[test]
    fn stable_extreme_filters() {
        for kind in PEAK..=NOTCH {
            for hz in [20., 60., 1000., 20000.] {
                for q in [0.1, 0.7, 20.] {
                    for gain in [-12., 12.] {
                        let f = Coefficients::design(kind, hz, gain, q).unwrap();
                        let [a, b] = f.a;
                        // Jury stability test for the normalized denominator.
                        assert!(b.abs() < 1. && 1. + a + b > 0. && 1. - a + b > 0.);
                        assert!(f.response_db(hz).is_finite());
                    }
                }
            }
        }
    }
    #[test]
    fn curve_follows_live_filters() {
        let mut p = Profile::default();
        let flat = curve(&p);
        assert!(flat.iter().all(|v| *v == 0.));
        p.quick[0] = 6;
        assert_ne!(curve(&p), flat);
        p.bypass = true;
        assert_eq!(curve(&p), flat);
        p.bypass = false;
        p.quick = [0; 3];
        p.bands[4] = 6.;
        assert_ne!(curve(&p), flat);
        p.shape[4] = 0;
        assert_eq!(curve(&p), flat);
    }
}
