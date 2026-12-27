use hub::core::Profile;
use nnnoiseless::DenoiseState;
use std::f32::consts::TAU;

pub const BLOCK: usize = DenoiseState::FRAME_SIZE;
const RATE: f32 = 48000.;

#[derive(Clone, Copy, Default)]
struct Peak {
    b: [f32; 3],
    a: [f32; 2],
    mem: [[f32; 2]; 2],
}
impl Peak {
    // Normalized RBJ peaking biquad, transposed direct form II.
    fn new(db: i32, hz: i32, q: i32) -> Self {
        let w = TAU * hz.clamp(20, 20000) as f32 / RATE;
        let g = 10f32.powf(db.clamp(-12, 12) as f32 / 40.);
        let alpha = w.sin() * 5. / q.clamp(3, 50) as f32;
        let norm = 1. / (1. + alpha / g);
        let b1 = -2. * w.cos() * norm;
        Self {
            b: [(1. + alpha * g) * norm, b1, (1. - alpha * g) * norm],
            a: [b1, (1. - alpha / g) * norm],
            mem: Default::default(),
        }
    }
    fn next(&mut self, c: usize, x: f32) -> f32 {
        let z = &mut self.mem[c];
        let y = x * self.b[0] + z[0];
        z[0] = x * self.b[1] - self.a[0] * y + z[1];
        z[1] = x * self.b[2] - self.a[1] * y;
        y
    }
}
#[derive(Clone)]
pub struct Equalizer {
    filters: [Peak; 10],
    gain: f32,
    bypass: bool,
    gate: f32,
    compression: f32,
    level: f32,
    attenuation: f32,
}
impl Equalizer {
    fn new(p: &Profile, mic: bool) -> Self {
        Self {
            filters: std::array::from_fn(|i| Peak::new(p.bands[i], p.hz[i], p.q[i])),
            gain: 10f32.powf(p.preamp.clamp(-24, 6) as f32 / 20.),
            bypass: p.bypass,
            level: 0.,
            attenuation: 1.,
            gate: if mic && p.gate > 0 {
                10f32.powf((p.gate.min(60) - 70) as f32 / 20.)
            } else {
                0.
            },
            compression: p.compression.clamp(0, 100) as f32 / 100.,
        }
    }
    fn frame(&mut self, mut x: [f32; 2]) -> [f32; 2] {
        for (c, v) in x.iter_mut().enumerate() {
            if !v.is_finite() {
                *v = 0.;
            }
            if !self.bypass {
                *v *= self.gain;
                for f in &mut self.filters {
                    *v = f.next(c, *v);
                }
            }
        }
        // Linked stereo peak follower. Smooth gate transitions keep pauses click-free.
        if !self.bypass && (self.compression > 0. || self.gate > 0.) {
            let peak = x[0].abs().max(x[1].abs());
            self.level = peak.max(self.level * 0.9997);
            let goal = if self.level < self.gate {
                0.
            } else if self.level > 0.25 {
                1. - self.compression * (1. - 0.25 / self.level)
            } else {
                1.
            };
            let speed = if goal == 0. {
                0.002
            } else if goal < self.attenuation {
                0.025
            } else if self.attenuation < 0.1 {
                0.01
            } else {
                0.001
            };
            self.attenuation += (goal - self.attenuation) * speed;
            for v in &mut x {
                *v *= self.attenuation;
            }
        }
        for v in &mut x {
            *v = v.clamp(-1., 1.);
        }
        x
    }
}
pub struct Processor {
    eq: Equalizer,
    old: Option<Equalizer>,
    noise: Option<Box<DenoiseState<'static>>>,
    delayed: [f32; BLOCK],
    wet: f32,
    floor: f32,
    open: f32,
    hold: usize,
}
impl Processor {
    pub fn new(p: &Profile, mic: bool) -> Self {
        Self {
            eq: Equalizer::new(p, mic),
            old: None,
            noise: mic.then(DenoiseState::new),
            delayed: [0.; BLOCK],
            wet: Self::amount(p),
            floor: 0.,
            open: 1.,
            hold: 15,
        }
    }
    fn amount(p: &Profile) -> f32 {
        if p.bypass {
            0.
        } else {
            p.denoise.clamp(0, 100) as f32 / 100.
        }
    }
    pub fn update(&mut self, p: &Profile) {
        self.old = Some(std::mem::replace(
            &mut self.eq,
            Equalizer::new(p, self.noise.is_some()),
        ));
        self.wet = Self::amount(p);
    }
    pub fn process(&mut self, frames: &mut [[f32; 2]; BLOCK]) {
        if let Some(state) = self.noise.as_mut() {
            let input: [f32; BLOCK] = std::array::from_fn(|i| {
                let s = (frames[i][0] + frames[i][1]) * 0.5;
                if s.is_finite() {
                    s.clamp(-1., 1.) * 32767.
                } else {
                    0.
                }
            });
            let mut out = [0.; BLOCK];
            let prob = state.process_frame(&mut out, &input);
            // Supplement the speech model on stationary broadband hiss. Preserve transients,
            // voiced cycles and short unvoiced consonants with a 160 ms hold.
            let power = input.iter().map(|x| x * x).sum::<f32>() / BLOCK as f32;
            let correlation = input.windows(2).map(|p| p[0] * p[1]).sum::<f32>().abs()
                / (1. + power * BLOCK as f32);
            if self.floor < 1. {
                self.floor = power;
            }
            let stable = power < self.floor * 1.65 && power < 4e6;
            if !stable || correlation > 0.22 || prob > 0.96 {
                self.hold = 16;
            }
            self.hold = self.hold.saturating_sub(1);
            let weight = if power <= self.floor {
                0.12
            } else if self.hold == 0 {
                0.04
            } else {
                0.001
            };
            self.floor += weight * (power - self.floor);
            let target = if self.hold == 0 { 0.15 } else { 1. };
            let before = self.open;
            self.open += (target - self.open) * if target > self.open { 1. } else { 0.17 };
            // RNNoise lags the raw microphone by one frame. Align before blending.
            for (i, s) in frames.iter_mut().enumerate() {
                *s = [(out[i]
                    * (before + (self.open - before) * i as f32 / BLOCK as f32)
                    * self.wet
                    + self.delayed[i] * (1. - self.wet))
                    / 32767.; 2];
            }
            self.delayed = input;
        }
        let mut old = self.old.take();
        for (i, s) in frames.iter_mut().enumerate() {
            let mut y = self.eq.frame(*s);
            if let Some(prev) = old.as_mut() {
                let x = prev.frame(*s);
                let a = (i + 1) as f32 / BLOCK as f32;
                for c in 0..2 {
                    y[c] = x[c] * (1. - a) + y[c] * a;
                }
            }
            *s = y;
        }
    }
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn dynamics() {
        let mut p = Profile {
            compression: 100,
            gate: 40,
            ..Default::default()
        };
        let mut eq = Equalizer::new(&p, true);
        for _ in 0..4800 {
            eq.frame([0.8, 0.4]);
        }
        let [l, r] = eq.frame([0.8, 0.4]);
        assert!((l - 0.25).abs() < 0.001 && (l - 2. * r).abs() < 0.001);
        for _ in 0..24000 {
            eq.frame([0.001; 2]);
        }
        assert!(eq.frame([0.001; 2])[0] < 0.00001);
        p.bypass = true;
        assert_eq!(Equalizer::new(&p, true).frame([0.8; 2]), [0.8; 2]);
    }
    #[test]
    fn response() {
        for n in 0..10 {
            let mut p = Profile::default();
            p.bands[n] = 6;
            let mut eq = Equalizer::new(&p, false);
            let (mut a, mut b) = (0., 0.);
            for i in 0..24000 {
                let x = 0.1 * (TAU * p.hz[n] as f32 * i as f32 / RATE).sin();
                let [y, r] = eq.frame([x, 0.]);
                assert_eq!(r, 0.);
                if i >= 12000 {
                    a += x * x;
                    b += y * y;
                }
            }
            let db = 10. * (b / a).log10();
            println!("{} Hz {db:.3} dB", p.hz[n]);
            assert!((db - 6.).abs() < 0.1);
        }
    }
    #[test]
    fn attenuates_noise() {
        let mut p = Processor::new(&Profile::default(), true);
        let mut seed = 31u32;
        let (mut input, mut output) = (0., 0.);
        for n in 0..200 {
            let mut s = std::array::from_fn(|_| {
                seed = seed.wrapping_mul(1664525).wrapping_add(1013904223);
                let x = seed as i32 as f32 * 1e-11;
                if n > 100 {
                    input += x * x;
                }
                [x; 2]
            });
            p.process(&mut s);
            if n > 100 {
                for x in s {
                    output += x[0] * x[0];
                }
            }
        }
        println!("Noise reduction {:.1} dB", 10. * (input / output).log10());
        assert!(output < input * 0.25);
    }
    #[test]
    fn dry_is_aligned() {
        let mut stage = Processor::new(
            &Profile {
                bypass: true,
                ..Default::default()
            },
            true,
        );
        let mut s = [[0.125; 2]; BLOCK];
        stage.process(&mut s);
        assert_eq!(s[0][0], 0.);
        stage.process(&mut s);
        assert_eq!(s[0][0], 0.125);
    }
}
