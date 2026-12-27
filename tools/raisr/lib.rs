//! Optional AVX2 backend for the high-resolution 8-bit RAISR filter.
//! See modules/camera/Raisr.cs and docs/raisr.md for the scalar implementation.
//! Algorithm and coefficients copyright (c) 2022, Intel Corporation.
//! SPDX-License-Identifier: BSD-3-Clause

#![cfg_attr(not(test), no_std)]
use core::arch::x86_64::*;
use core::ptr;

// This library has no constructors or runtime dependencies. The MSVC linker
// emits this conventional marker for floating-point code even with /NOENTRY.
#[cfg(all(not(test), target_env = "msvc"))]
#[no_mangle]
static _fltused: i32 = 0x9875;

// A panic must never unwind through the caller's P/Invoke stack. All
// supported input sizes are checked before entering the vector kernels.
#[cfg(not(test))]
#[panic_handler]
fn abort(_: &core::panic::PanicInfo<'_>) -> ! {
    unsafe { core::arch::asm!("ud2", options(noreturn, nostack)) }
}

const BORDER: usize = 6;
const PATCH: usize = 11;
const STRIDE: usize = 12;
const G: [f32; 6] = [
    0.200_565_41,
    0.176_998_36,
    0.121_649_07,
    0.065_114_06,
    0.027_143_577,
    0.008_812_229,
];

#[no_mangle]
pub extern "C" fn stools_raisr_supported() -> i32 {
    // Includes OSXSAVE, XCR0 state and hardware checks. Never compile this
    // entry point, or the whole library, with target-cpu=native.
    unsafe {
        const FLAGS: u32 = (1 << 12) | (1 << 26) | (1 << 27) | (1 << 28);
        i32::from(
            __cpuid(0).eax >= 7
                && __cpuid(1).ecx & FLAGS == FLAGS
                && _xgetbv(0) & 6 == 6
                && __cpuid_count(7, 0).ebx & (1 << 5) != 0,
        )
    }
}

#[repr(C)]
pub struct Stripe {
    source: *const f32,
    result: *mut f32,
    valid: *const u8,
    filters: *const f32,
    scratch: *mut f32,
    pixels: *mut u8,
    stride: i32,
    width: i32,
    height: i32,
    phases: i32,
    first: i32,
    end: i32,
    strength: i32,
    stage: i32,
    strength_low: f32,
    strength_high: f32,
    coherence_low: f32,
    coherence_high: f32,
}

impl Stripe {
    fn valid(&self) -> bool {
        (20..=8192).contains(&self.width)
            && (13..=8192).contains(&self.height)
            && self.width * self.height <= 9_000_000
            && self.stride.unsigned_abs() >= self.width as u32 * 4
            && self.stride.unsigned_abs() <= 65536
            && self.stride % 4 == 0
            && matches!(self.phases, 1 | 4)
            && self.first >= BORDER as i32
            && self.end <= self.height - BORDER as i32
            && self.first < self.end
            && (0..=100).contains(&self.strength)
            && matches!(self.stage, 0 | 1)
            && !self.source.is_null()
            && !self.result.is_null()
            && !self.valid.is_null()
            && !self.filters.is_null()
            && !self.scratch.is_null()
            && !self.pixels.is_null()
    }
}

/// # Safety
/// Caller pins disjoint arrays of width*height bytes for valid and that many
/// floats each for source/result. The phase bank holds 216*phases*11*12 floats.
/// Each worker has a separate width*3*12-float ring. Pixel row y begins at
/// pixels+y*stride and contains at least width*4 bytes. No concurrent writes
/// outside the worker's half-open row range [first,end). Never overlap stages.
#[no_mangle]
pub unsafe extern "C" fn stools_raisr_batch(input: *const Stripe) -> i32 {
    let Some(s) = input.as_ref() else {
        return 0;
    };
    if !s.valid() || stools_raisr_supported() == 0 {
        return 0;
    }
    match s.stage {
        0 => filter(s),
        _ => blend(s),
    }
    1
}

#[target_feature(enable = "avx2")]
#[inline]
unsafe fn gaussian(p: *const f32) -> __m256 {
    let mut total = _mm256_mul_ps(_mm256_set1_ps(G[0]), _mm256_loadu_ps(p));
    for (i, &weight) in G.iter().enumerate().skip(1) {
        let pair = _mm256_add_ps(_mm256_loadu_ps(p.sub(i)), _mm256_loadu_ps(p.add(i)));
        total = _mm256_add_ps(total, _mm256_mul_ps(_mm256_set1_ps(weight), pair));
    }
    total
}

#[target_feature(enable = "avx2")]
#[inline]
unsafe fn gradients(s: &Stripe, y: usize) {
    let w = s.width as usize;
    let src = s.source.add(y * w);
    let temp = s.scratch.add(PATCH * 3 * w);
    let dst = s.scratch.add((y % PATCH) * 3 * w);
    let k = _mm256_set1_ps(1.0 / 510.0);
    // The final vector may overlap the previous one; stores are identical.
    let mut x = 1;
    loop {
        let line = src.add(x);
        let a = _mm256_mul_ps(
            k,
            _mm256_sub_ps(_mm256_loadu_ps(line.add(w)), _mm256_loadu_ps(line.sub(w))),
        );
        let b = _mm256_mul_ps(
            k,
            _mm256_sub_ps(_mm256_loadu_ps(line.add(1)), _mm256_loadu_ps(line.sub(1))),
        );
        _mm256_storeu_ps(temp.add(x), _mm256_mul_ps(a, a));
        _mm256_storeu_ps(temp.add(x + w), _mm256_mul_ps(a, b));
        _mm256_storeu_ps(temp.add(x + 2 * w), _mm256_mul_ps(b, b));
        if x == w - 9 {
            break;
        }
        x = (x + 8).min(w - 9);
    }
    for channel in 0..3 {
        let mut x = BORDER;
        loop {
            let at = x + channel * w;
            _mm256_storeu_ps(dst.add(at), gaussian(temp.add(at)));
            if x == w - BORDER - 8 {
                break;
            }
            x = (x + 8).min(w - BORDER - 8);
        }
    }
}

#[target_feature(enable = "avx2")]
#[inline]
unsafe fn vertical(lines: &[*const f32; PATCH], x: usize) -> __m256 {
    let mut total = _mm256_mul_ps(_mm256_set1_ps(G[0]), _mm256_loadu_ps(lines[5].add(x)));
    for (i, &weight) in G.iter().enumerate().skip(1) {
        let pair = _mm256_add_ps(
            _mm256_loadu_ps(lines[5 - i].add(x)),
            _mm256_loadu_ps(lines[5 + i].add(x)),
        );
        total = _mm256_add_ps(total, _mm256_mul_ps(_mm256_set1_ps(weight), pair));
    }
    total
}

#[target_feature(enable = "avx2")]
#[inline]
unsafe fn buckets(s: &Stripe, a: __m256, b: __m256, d: __m256) -> [i32; 8] {
    let zero = _mm256_setzero_ps();
    let delta = _mm256_sub_ps(a, d);
    let root = _mm256_sqrt_ps(_mm256_add_ps(
        _mm256_mul_ps(delta, delta),
        _mm256_mul_ps(_mm256_mul_ps(_mm256_set1_ps(4.0), b), b),
    ));
    let large = _mm256_mul_ps(
        _mm256_add_ps(_mm256_add_ps(a, d), root),
        _mm256_set1_ps(0.5),
    );
    let small = _mm256_max_ps(
        zero,
        _mm256_mul_ps(
            _mm256_sub_ps(_mm256_add_ps(a, d), root),
            _mm256_set1_ps(0.5),
        ),
    );
    let v = _mm256_andnot_ps(_mm256_set1_ps(-0.0), b);
    let u = _mm256_max_ps(zero, _mm256_sub_ps(large, d));
    let range = _mm256_max_ps(_mm256_max_ps(u, v), _mm256_set1_ps(f32::MIN_POSITIVE));
    let t = _mm256_div_ps(_mm256_min_ps(u, v), range);
    let mut bin = _mm256_setzero_si256();
    for cut in [
        0.131_652_5,
        0.267_949_2,
        0.414_213_57,
        0.577_350_26,
        0.767_327,
        1.,
    ] {
        bin = _mm256_sub_epi32(
            bin,
            _mm256_castps_si256(_mm256_cmp_ps::<_CMP_GE_OQ>(t, _mm256_set1_ps(cut))),
        );
    }
    let steep = _mm256_cmp_ps::<_CMP_GT_OQ>(v, u);
    bin = _mm256_blendv_epi8(
        bin,
        _mm256_sub_epi32(_mm256_set1_epi32(11), bin),
        _mm256_castps_si256(steep),
    );
    let neg = _mm256_sub_epi32(
        _mm256_sub_epi32(_mm256_set1_epi32(23), bin),
        _mm256_castps_si256(_mm256_cmp_ps::<_CMP_EQ_OQ>(v, u)),
    );
    bin = _mm256_blendv_epi8(
        bin,
        neg,
        _mm256_castps_si256(_mm256_cmp_ps::<_CMP_LT_OQ>(b, zero)),
    );
    let mut k = _mm256_mullo_epi32(bin, _mm256_set1_epi32(9));
    for cut in [s.strength_low, s.strength_high] {
        let higher = _mm256_cmp_ps::<_CMP_GT_OQ>(large, _mm256_set1_ps(cut));
        k = _mm256_add_epi32(
            k,
            _mm256_and_si256(_mm256_castps_si256(higher), _mm256_set1_epi32(3)),
        );
    }
    for cut in [s.coherence_low, s.coherence_high] {
        let lower = _mm256_cmp_ps::<_CMP_LT_OQ>(small, _mm256_mul_ps(large, _mm256_set1_ps(cut)));
        k = _mm256_sub_epi32(k, _mm256_castps_si256(lower));
    }
    let mut result = [0; 8];
    _mm256_storeu_si256(result.as_mut_ptr().cast(), k);
    result
}

// The last four lanes overlap by one tap. Its second coefficient is zero,
// so no layer of row padding or load past the 11x11 stencil is necessary.
#[target_feature(enable = "avx2,fma")]
#[inline]
unsafe fn dot(mut src: *const f32, mut coeff: *const f32, w: usize) -> f32 {
    let mut left = _mm256_setzero_ps();
    let mut right = _mm_setzero_ps();
    let mut odd_left = _mm256_setzero_ps();
    let mut odd_right = _mm_setzero_ps();
    for row in 0..PATCH {
        let (lo, hi) = if row & 1 == 0 {
            (&mut left, &mut right)
        } else {
            (&mut odd_left, &mut odd_right)
        };
        *lo = _mm256_fmadd_ps(_mm256_loadu_ps(src), _mm256_loadu_ps(coeff), *lo);
        *hi = _mm_fmadd_ps(_mm_loadu_ps(src.add(7)), _mm_loadu_ps(coeff.add(8)), *hi);
        if row + 1 < PATCH {
            src = src.add(w);
            coeff = coeff.add(STRIDE);
        }
    }
    let sum = _mm256_add_ps(left, odd_left);
    let pairs = _mm_add_ps(
        _mm_add_ps(_mm256_castps256_ps128(sum), _mm256_extractf128_ps::<1>(sum)),
        _mm_add_ps(right, odd_right),
    );
    let two = _mm_add_ps(pairs, _mm_movehl_ps(pairs, pairs));
    _mm_cvtss_f32(_mm_add_ss(two, _mm_shuffle_ps::<0x55>(two, two)))
}

#[target_feature(enable = "avx2,fma")]
unsafe fn filter(s: &Stripe) {
    let w = s.width as usize;
    let phases = s.phases as usize;
    let first = s.first as usize;
    let mut lines = [ptr::null(); PATCH];
    for y in first - 5..first + 5 {
        gradients(s, y);
    }
    for y in first..s.end as usize {
        gradients(s, y + 5);
        for (i, line) in lines.iter_mut().enumerate() {
            *line = s.scratch.add((y + i - 5) % PATCH * 3 * w);
        }
        let mut x = BORDER;
        loop {
            let p = y * w + x;
            let mut allowed = 0x0101010101010101u64;
            for dy in 0..=2 * BORDER {
                allowed &= ptr::read_unaligned(s.valid.add(p + dy * w - BORDER * w).cast::<u64>());
            }
            if allowed != 0 {
                let a = vertical(&lines, x);
                let d = vertical(&lines, x + 2 * w);
                let mut nonflat = _mm256_movemask_ps(_mm256_cmp_ps::<_CMP_GT_OQ>(
                    _mm256_add_ps(a, d),
                    _mm256_setzero_ps(),
                )) as u32;
                if allowed != 0x0101010101010101u64 {
                    nonflat &= _mm_movemask_epi8(_mm_cmpeq_epi8(
                        _mm_cvtsi64_si128(allowed as i64),
                        _mm_set1_epi8(1),
                    )) as u32;
                }
                if nonflat != 0 {
                    let buckets = buckets(s, a, vertical(&lines, x + w), d);
                    for (n, bin) in buckets.iter().enumerate() {
                        if nonflat & (1 << n) == 0 {
                            continue;
                        }
                        let phase = if phases == 1 {
                            0
                        } else {
                            ((y - 5) & 1) * 2 + ((x + n - 5) & 1)
                        };
                        let k = ((*bin as usize) * phases + phase) * PATCH * STRIDE;
                        let value = dot(s.source.add(p + n - 5 * w - 5), s.filters.add(k), w);
                        if (0.0..=255.0).contains(&value) {
                            *s.result.add(p + n) = value;
                        }
                    }
                }
            }
            if x == w - BORDER - 8 {
                break;
            }
            x = (x + 8).min(w - BORDER - 8);
        }
    }
}

#[target_feature(enable = "avx2")]
unsafe fn blend(s: &Stripe) {
    let w = s.width as usize;
    let gain = s.strength as f32 / 800.;
    let offsets = [
        -(w as isize) - 1,
        -(w as isize),
        1 - (w as isize),
        -1,
        1,
        w as isize - 1,
        w as isize,
        w as isize + 1,
    ];
    let zero = _mm256_setzero_si256();
    let rgb = _mm256_set1_epi32(0x00010101);
    for y in s.first as usize..s.end as usize {
        let line = s
            .pixels
            .offset(y as isize * s.stride as isize)
            .cast::<u32>();
        let mut x = BORDER;
        while x + 8 <= w - BORDER {
            let raw = s.source.add(y * w + x);
            let filtered = s.result.add(y * w + x);
            let a = _mm256_loadu_ps(raw);
            let b = _mm256_loadu_ps(filtered);
            let mut n = _mm256_set1_epi32(8);
            for offset in offsets {
                let p = _mm256_cmp_ps::<_CMP_LT_OQ>(_mm256_loadu_ps(raw.offset(offset)), a);
                let q = _mm256_cmp_ps::<_CMP_LT_OQ>(_mm256_loadu_ps(filtered.offset(offset)), b);
                n = _mm256_add_epi32(n, _mm256_castps_si256(_mm256_xor_ps(p, q)));
            }
            let delta = _mm256_mul_ps(
                _mm256_mul_ps(_mm256_sub_ps(b, a), _mm256_cvtepi32_ps(n)),
                _mm256_set1_ps(gain),
            );
            let amount =
                _mm256_cvttps_epi32(_mm256_floor_ps(_mm256_add_ps(delta, _mm256_set1_ps(0.5))));
            let up = _mm256_mullo_epi32(_mm256_max_epi32(zero, amount), rgb);
            let down =
                _mm256_mullo_epi32(_mm256_max_epi32(zero, _mm256_sub_epi32(zero, amount)), rgb);
            let at = line.add(x).cast::<__m256i>();
            let src = _mm256_loadu_si256(at);
            _mm256_storeu_si256(at, _mm256_subs_epu8(_mm256_adds_epu8(src, up), down));
            x += 8;
        }
        while x < w - BORDER {
            let raw = s.source.add(y * w + x);
            let filtered = s.result.add(y * w + x);
            let mut n = 8;
            for offset in offsets {
                n -= i32::from(
                    (*raw.offset(offset) < *raw) != (*filtered.offset(offset) < *filtered),
                );
            }
            let amount = (*filtered - *raw) * n as f32 * gain + 0.5;
            let d = amount as i32 - i32::from(amount < (amount as i32) as f32);
            if d != 0 {
                let color = ptr::read_unaligned(line.add(x));
                let mut result = color & 0xff00_0000;
                for ch in [0, 8, 16] {
                    let v = ((color >> ch) & 255) as i32;
                    result |= ((v + d).clamp(0, 255) as u32) << ch;
                }
                ptr::write_unaligned(line.add(x), result);
            }
            x += 1;
        }
    }
}

#[repr(C)]
pub struct Resize {
    input: *const u8,
    output: *mut u8,
    columns: *const i32,
    rows: *const i32,
    source: *mut f32,
    result: *mut f32,
    valid: *mut u8,
    input_stride: i32,
    output_stride: i32,
    input_width: i32,
    input_height: i32,
    width: i32,
    height: i32,
    first: i32,
    end: i32,
}

/// # Safety
/// Caller pins the input/output ARGB buffers and three disjoint luma/valid
/// arrays as in stools_raisr_batch. Maps have width and height entries, each
/// an unsigned 8-bit fraction position. Only rows [first,end) are written.
#[no_mangle]
pub unsafe extern "C" fn stools_raisr_resize(input: *const Resize) -> i32 {
    checked_resize::<false>(input)
}

/// # Safety
/// Same ownership and size requirements as stools_raisr_resize. Only
/// geometry which is doubled on both axes is accepted by this entry.
#[no_mangle]
pub unsafe extern "C" fn stools_raisr_resize_exact2(input: *const Resize) -> i32 {
    checked_resize::<true>(input)
}

unsafe fn checked_resize<const EXACT:bool>(input:*const Resize) -> i32 {
    let Some(s) = input.as_ref() else {
        return 0;
    };
    if s.input.is_null()
        || s.output.is_null()
        || s.columns.is_null()
        || s.rows.is_null()
        || s.source.is_null()
        || s.result.is_null()
        || s.valid.is_null()
        || !(20..=8192).contains(&s.width)
        || !(13..=8192).contains(&s.height)
        || s.width * s.height > 9_000_000
        || s.first < 0
        || s.end > s.height
        || s.first >= s.end
        || !(1..=s.width).contains(&s.input_width)
        || !(1..=s.height).contains(&s.input_height)
        || !(4 * s.input_width as u32..=65536).contains(&s.input_stride.unsigned_abs())
        || !(4 * s.width as u32..=65536).contains(&s.output_stride.unsigned_abs())
        || stools_raisr_supported() == 0
    {
        return 0;
    }
    if EXACT && (s.width!=s.input_width*2 || s.height!=s.input_height*2) {return 0;}
    resize::<EXACT>(s);
    1
}

#[target_feature(enable = "avx2")]
#[inline]
unsafe fn mix(a: __m256i, b: __m256i, amount: __m256i) -> __m256i {
    // Two independent 16-bit lanes per pixel. Rounding at both stages
    // deliberately matches PortraitEffects.Sample in the managed backend.
    let low = _mm256_set1_epi16(255);
    let half = _mm256_set1_epi16(128);
    let f = _mm256_or_si256(amount, _mm256_slli_epi32::<16>(amount));
    let g = _mm256_sub_epi16(_mm256_set1_epi16(256), f);
    let rb = _mm256_add_epi16(
        _mm256_mullo_epi16(_mm256_and_si256(a, low), g),
        _mm256_mullo_epi16(_mm256_and_si256(b, low), f),
    );
    let ag = _mm256_add_epi16(
        _mm256_mullo_epi16(_mm256_srli_epi16::<8>(a), g),
        _mm256_mullo_epi16(_mm256_srli_epi16::<8>(b), f),
    );
    _mm256_or_si256(
        _mm256_srli_epi16::<8>(_mm256_add_epi16(rb, half)),
        _mm256_andnot_si256(low, _mm256_add_epi16(ag, half)),
    )
}

// Boundary/tail pixels interpolate premultiplied colours and convert back
// to straight alpha. Never recover hidden RGB from a fully transparent sample.
fn sample(colors: [u32; 4], u: u32, v: u32) -> u32 {
    let [p, q, r, s] = colors;
    if (p & q & r & s) >> 24 == 255 {
        let lerp = |a: u32, b: u32, t: u32| (a * (256 - t) + b * t + 128) >> 8;
        let mut out = 0xff000000;
        for shift in [0, 8, 16] {
            let channel = |pixel: u32| (pixel >> shift) & 255;
            let a = lerp(channel(p), channel(q), u);
            let b = lerp(channel(r), channel(s), u);
            out |= lerp(a, b, v) << shift;
        }
        return out;
    }
    let weights = [
        (p >> 24) * (256 - u) * (256 - v),
        (q >> 24) * u * (256 - v),
        (r >> 24) * (256 - u) * v,
        (s >> 24) * u * v,
    ];
    let total: u32 = weights.iter().sum();
    let alpha = (total + 32768) >> 16;
    if alpha == 0 {
        return 0;
    }
    let mut out = alpha << 24;
    for shift in [0, 8, 16] {
        let mut sum = total / 2;
        for z in 0..4 {
            sum += ((colors[z] >> shift) & 255) * weights[z];
        }
        out |= (sum / total) << shift;
    }
    out
}

// A single rounding, including scalar tails. Keep 16-bit lanes.
fn quarter(colors:[u32;4],u:u32,v:u32) -> u32 {
    let [a,b,c,d]=colors;
    if (a&b&c&d)<0xff000000 {return sample(colors,u,v);}
    let lanes=0x00ff00ff00ff00ffu64;
    let expand=|t:u32|((t as u64)|((t as u64)<<24))&lanes;
    let x=(u>>6) as u64;
    let y=(v>>6) as u64;
    let upper=expand(a)*(4-x)+expand(b)*x;
    let lower=expand(c)*(4-x)+expand(d)*x;
    let sum=((upper*(4-y)+lower*y+0x0008000800080008)>>4)&lanes;
    (sum|(sum>>24)) as u32
}

#[target_feature(enable = "avx2")]
#[inline]
unsafe fn duplicate4(p:*const i32)->__m256i {
    _mm256_shuffle_epi32::<0xa0>(_mm256_cvtepu32_epi64(_mm_loadu_si128(p.cast())))
}

#[target_feature(enable = "avx2")]
#[inline]
unsafe fn four(a:__m256i,b:__m256i,t:__m256i)->__m256i {
    _mm256_add_epi16(_mm256_slli_epi16::<2>(a),_mm256_mullo_epi16(_mm256_sub_epi16(b,a),t))
}

#[target_feature(enable = "avx2")]
#[inline]
unsafe fn quarter_lanes(a:__m256i,b:__m256i,c:__m256i,d:__m256i,y:__m256i)->__m256i {
    let x=_mm256_set1_epi64x(0x0003_0003_0001_0001);
    let sum=four(four(a,b,x),four(c,d,x),y);
    _mm256_srli_epi16::<4>(_mm256_add_epi16(sum,_mm256_set1_epi16(8)))
}

#[target_feature(enable = "avx2")]
#[inline]
unsafe fn quarter_pixels(a:__m256i,b:__m256i,c:__m256i,d:__m256i,fy:i32)->__m256i{
    let y=_mm256_set1_epi16((fy>>6) as i16);
    let mask=_mm256_set1_epi16(255);
    let rb=quarter_lanes(_mm256_and_si256(a,mask),_mm256_and_si256(b,mask),
        _mm256_and_si256(c,mask),_mm256_and_si256(d,mask),y);
    let ga=quarter_lanes(_mm256_srli_epi16::<8>(a),_mm256_srli_epi16::<8>(b),
        _mm256_srli_epi16::<8>(c),_mm256_srli_epi16::<8>(d),y);
    _mm256_or_si256(rb,_mm256_slli_epi16::<8>(ga))
}

#[target_feature(enable = "avx2")]
unsafe fn resize<const EXACT:bool>(s:&Resize){
    let w = s.width as usize;
    let last = s.input_width - 1;
    let max_x = _mm256_set1_epi32(last);
    let full = _mm256_set1_epi32(-1);
    let mask = _mm256_set1_epi32(255);
    let alpha = _mm256_slli_epi32::<24>(mask);
    for y in s.first as usize..s.end as usize {
        let v = (*s.rows.add(y)).clamp(0, (s.input_height - 1) * 256);
        let top = v >> 8;
        let bottom = (top + 1).min(s.input_height - 1);
        let a = s
            .input
            .offset(top as isize * s.input_stride as isize)
            .cast::<i32>();
        let b = s
            .input
            .offset(bottom as isize * s.input_stride as isize)
            .cast::<i32>();
        let out = s
            .output
            .offset(y as isize * s.output_stride as isize)
            .cast::<u32>();
        let vertical = _mm256_set1_epi32(v & 255);
        let mut run = 0usize;
        let mut x = 0usize;
        while x < w {
            let at = y * w + x;
            // x=0 duplicates the left edge. Interior vectors start at
            // odd x and span exactly five adjacent source pixels.
            let count=if EXACT && x==0 {1}else{(w-x).min(8)};
            if count==8 {
                let (p,q,r,t,u)=if EXACT {
                    let i=(x-1)/2;
                    (duplicate4(a.add(i)),duplicate4(a.add(i+1)),
                     duplicate4(b.add(i)),duplicate4(b.add(i+1)),_mm256_setzero_si256())
                } else {
                    let u = _mm256_loadu_si256(s.columns.add(x).cast());
                    let left = _mm256_min_epu32(_mm256_srli_epi32::<8>(u), max_x);
                    let right = _mm256_min_epu32(_mm256_sub_epi32(left, full), max_x);
                    (_mm256_i32gather_epi32::<4>(a, left),
                     _mm256_i32gather_epi32::<4>(a, right),
                     _mm256_i32gather_epi32::<4>(b, left),
                     _mm256_i32gather_epi32::<4>(b, right),u)
                };
                let solid = _mm256_and_si256(_mm256_and_si256(p, q), _mm256_and_si256(r, t));
                if _mm256_testc_si256(solid, alpha) != 0 {
                    let fx = _mm256_and_si256(u, mask);
                    let pixel = if EXACT {quarter_pixels(p,q,r,t,v&255)}else{mix(mix(p, q, fx), mix(r, t, fx), vertical)};
                    _mm256_storeu_si256(out.add(x).cast(), pixel);
                    let rb = _mm256_madd_epi16(
                        _mm256_and_si256(pixel, _mm256_set1_epi16(255)),
                        _mm256_set1_epi32(19 + (54 << 16)),
                    );
                    let green = _mm256_and_si256(_mm256_srli_epi32::<8>(pixel), mask);
                    let g = _mm256_mullo_epi16(green, _mm256_set1_epi32(183));
                    let value = _mm256_cvtepi32_ps(_mm256_srli_epi32::<8>(_mm256_add_epi32(
                        _mm256_add_epi32(rb, g),
                        _mm256_set1_epi32(128),
                    )));
                    _mm256_storeu_ps(s.source.add(at), value);
                    _mm256_storeu_ps(s.result.add(at), value);
                    if run >= 2 * BORDER {
                        ptr::write_unaligned(
                            s.valid.add(at - BORDER).cast::<u64>(),
                            0x0101010101010101,
                        );
                    } else {
                        for i in 0..8 {
                            if x + i >= 2 * BORDER {
                                *s.valid.add(at + i - BORDER) = u8::from(run + i >= 2 * BORDER);
                            }
                        }
                    }
                    x += 8;
                    run += 8;
                    continue;
                }
            }
            for _ in 0..count {
                let u = (*s.columns.add(x)).clamp(0, last * 256) as u32;
                let l = (u >> 8) as usize;
                let r = (l + 1).min(last as usize);
                let values=[
                        ptr::read_unaligned(a.add(l)) as u32,
                        ptr::read_unaligned(a.add(r)) as u32,
                        ptr::read_unaligned(b.add(l)) as u32,
                        ptr::read_unaligned(b.add(r)) as u32,
                    ];
                let pixel=if EXACT {quarter(values,u&255,(v&255) as u32)}
                    else {sample(values,u&255,(v&255) as u32)};
                ptr::write_unaligned(out.add(x), pixel);
                let y8 = (((pixel >> 16 & 255) * 54
                    + (pixel >> 8 & 255) * 183
                    + (pixel & 255) * 19
                    + 128)
                    >> 8) as f32;
                let at = y * w + x;
                *s.source.add(at) = y8;
                *s.result.add(at) = y8;
                run = if pixel >> 24 == 255 { run + 1 } else { 0 };
                if x >= 2 * BORDER {
                    *s.valid.add(at - BORDER) = u8::from(run > 2 * BORDER);
                }
                x += 1;
            }
        }
    }
}

#[cfg(test)]
mod tests;
