use crate::{platform, Hub};
use slint::{ComponentHandle, Image, Rgba8Pixel, SharedPixelBuffer, Timer, TimerMode};
use std::rc::Rc;
use std::time::{Duration, Instant};

const DURATION: Duration = Duration::from_millis(1420);
const DISTANCE_UNITS: f32 = 12_000.0;

#[derive(Default)]
pub(crate) struct Transition {
    timer: Rc<Timer>,
}

impl Transition {
    pub(crate) fn begin(&self, ui: &Hub) {
        if ui.get_theme_transition_visible() {
            self.timer.stop();
            clear(ui);
            return;
        }
        if !platform::client_animations() || !ui.window().is_visible() {
            return;
        }

        let size = ui.window().size();
        let scale = ui.window().scale_factor();
        if size.width == 0 || size.height == 0 || size.width as u64 * size.height as u64 > 9_000_000
        {
            return;
        }
        let Ok(mut snapshot) = ui.window().take_snapshot() else {
            return;
        };
        if snapshot.width() != size.width || snapshot.height() != size.height {
            return;
        }
        // The hub is opaque. The software renderer's snapshot only populates RGB.
        for pixel in snapshot.make_mut_slice() {
            pixel.a = 255;
        }

        let mask = Mask::new(
            size.width as usize,
            size.height as usize,
            ui.get_theme_origin_x(),
            ui.get_theme_origin_y(),
        );
        ui.set_previous_theme(Image::from_rgba8(snapshot.clone()));
        ui.set_theme_transition_visible(true);

        let start = Instant::now();
        let weak_ui = ui.as_weak();
        let weak_timer = Rc::downgrade(&self.timer);
        self.timer
            .start(TimerMode::Repeated, Duration::from_millis(20), move || {
                let Some(timer) = weak_timer.upgrade() else {
                    return;
                };
                let Some(ui) = weak_ui.upgrade() else {
                    timer.stop();
                    return;
                };
                let progress = start.elapsed().as_secs_f32() / DURATION.as_secs_f32();
                if progress >= 1.0
                    || !ui.window().is_visible()
                    || ui.window().size() != size
                    || ui.window().scale_factor() != scale
                {
                    timer.stop();
                    clear(&ui);
                    return;
                }

                let mut frame: SharedPixelBuffer<Rgba8Pixel> = snapshot.clone();
                let front = mask.front(progress);
                for (pixel, &arrival) in frame.make_mut_slice().iter_mut().zip(&mask.arrival) {
                    pixel.a = alpha(arrival, front, mask.feather);
                }
                ui.set_previous_theme(Image::from_rgba8(frame));
            });
    }
}

fn clear(ui: &Hub) {
    ui.set_theme_transition_visible(false);
    ui.set_previous_theme(Image::default());
}

struct Mask {
    arrival: Vec<i16>,
    min: i32,
    max: i32,
    feather: i32,
}

impl Mask {
    fn new(width: usize, height: usize, origin_x: f32, origin_y: f32) -> Self {
        // Evaluate the warped shape on a coarse grid, then interpolate the arrival
        // time at each physical pixel so the contour stays smooth at high DPI.
        const STEP: usize = 4;
        let columns = width.div_ceil(STEP) + 1;
        let rows = height.div_ceil(STEP) + 1;
        let extent = width.max(height) as f32;
        let feather = (1.5 * DISTANCE_UNITS / extent).round().max(1.0) as i32;
        let origin_x = origin_x.clamp(0.0, 1.0) * width as f32 / extent;
        let origin_y = origin_y.clamp(0.0, 1.0) * height as f32 / extent;
        let mut grid = Vec::with_capacity(columns * rows);
        for row in 0..rows {
            let y = (row * STEP) as f32 / extent;
            for column in 0..columns {
                let x = (column * STEP) as f32 / extent;
                grid.push(ink_distance(x, y, origin_x, origin_y));
            }
        }

        let mut arrival = Vec::with_capacity(width * height);
        let mut min = i32::MAX;
        let mut max = i32::MIN;
        for y in 0..height {
            let row = y / STEP * columns;
            let v = (y % STEP) as f32 / STEP as f32;
            for x in 0..width {
                let index = row + x / STEP;
                let u = (x % STEP) as f32 / STEP as f32;
                let top = mix(grid[index], grid[index + 1], u);
                let bottom = mix(grid[index + columns], grid[index + columns + 1], u);
                let sample = (mix(top, bottom, v) * DISTANCE_UNITS).round() as i16;
                min = min.min(i32::from(sample));
                max = max.max(i32::from(sample));
                arrival.push(sample);
            }
        }

        Self {
            arrival,
            min,
            max,
            feather,
        }
    }

    fn front(&self, progress: f32) -> i32 {
        // Keep the first motion near the switch and ease into the far edge.
        let eased = 1.0 - (1.0 - progress).powf(1.35);
        mix(
            (self.min - self.feather) as f32,
            (self.max + self.feather) as f32,
            eased,
        ) as i32
    }
}

fn alpha(arrival: i16, front: i32, feather: i32) -> u8 {
    let distance = i32::from(arrival) - front;
    if distance <= -feather {
        0
    } else if distance >= feather {
        255
    } else {
        ((distance + feather) * 255 / (2 * feather)) as u8
    }
}

fn mix(first: f32, second: f32, fraction: f32) -> f32 {
    first + (second - first) * fraction
}

fn ink_distance(x: f32, y: f32, origin_x: f32, origin_y: f32) -> f32 {
    let dx = x - origin_x;
    let dy = y - origin_y;
    let distance = dx.hypot(dy);
    // Keep the first exposed region at the switch. Away from the switch,
    // a warped contour creates broad lobes, finer wisps and small islands.
    let warp_x = x + noise(x * 7.0 + 29.0, y * 7.0) * 0.15;
    let warp_y = y + noise(x * 7.0, y * 7.0 + 41.0) * 0.15;
    let edge = noise(warp_x * 13.0, warp_y * 13.0) * 0.14
        + noise(warp_x * 29.0 + 48.0, warp_y * 34.0) * 0.067
        + noise(warp_x * 72.0, warp_y * 68.0 + 66.0) * 0.026;
    distance + edge * (distance / 0.13).min(1.0)
}

fn noise(x: f32, y: f32) -> f32 {
    let i = x.floor() as i32;
    let j = y.floor() as i32;
    let u = x - x.floor();
    let v = y - y.floor();
    let u = u * u * (3.0 - 2.0 * u);
    let v = v * v * (3.0 - 2.0 * v);
    let top = mix(hash(i, j), hash(i + 1, j), u);
    let bottom = mix(hash(i, j + 1), hash(i + 1, j + 1), u);
    mix(top, bottom, v)
}

fn hash(x: i32, y: i32) -> f32 {
    let mut value = (x as u32).wrapping_mul(0x9e37_79b9) ^ (y as u32).wrapping_mul(0x85eb_ca6b);
    value = (value ^ (value >> 16)).wrapping_mul(0x7feb_352d);
    value = (value ^ (value >> 15)).wrapping_mul(0x846c_a68b);
    ((value ^ (value >> 16)) >> 16) as f32 / 65_535.0 - 0.5
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn wipe_reveals_from_the_switch_and_clears_the_entire_frame() {
        for (width, height) in [(240, 150), (150, 240), (243, 151)] {
            let mask = Mask::new(width, height, 0.9, 0.05);
            let near = mask.arrival[(height / 20) * width + (width * 9 / 10)];
            let far = mask.arrival[(height - 1) * width];
            assert_eq!(alpha(near, mask.front(0.08), mask.feather), 0);
            assert_eq!(alpha(far, mask.front(0.08), mask.feather), 255);
            for sample in mask.arrival {
                assert_eq!(alpha(sample, mask.min - mask.feather, mask.feather), 255);
                assert_eq!(alpha(sample, mask.max + mask.feather, mask.feather), 0);
            }
        }
    }

    #[test]
    fn contour_advances_without_recovering_revealed_pixels() {
        let mask = Mask::new(240, 150, 0.85, 0.22);
        for sample in mask.arrival.iter().step_by(101).copied() {
            let coverage =
                (0..=50).map(|step| alpha(sample, mask.front(step as f32 / 50.0), mask.feather));
            assert!(coverage.clone().zip(coverage.skip(1)).all(|(a, b)| a >= b));
        }
    }
}
