use super::*;

#[test]
fn layout_and_rejected_abi() {
    assert_eq!(core::mem::size_of::<Stripe>(), 96);
    assert_eq!(core::mem::size_of::<Resize>(), 88);
    unsafe {
        assert_eq!(stools_raisr_batch(ptr::null()), 0);
        assert_eq!(stools_raisr_resize(ptr::null()), 0);
        assert_eq!(stools_raisr_resize_exact2(ptr::null()), 0);
    }
}

#[test]
fn alpha_safety() {
    assert_eq!(sample([0x00ff00ff; 4], 0, 0), 0);
    assert_eq!(sample([0xffffffff; 4], 255, 255), 0xffffffff);
    assert_eq!(sample([0x00ff00ff, 0xff00ff00, 0, 0], 128, 0), 0x8000ff00);
    assert_eq!(sample([0x7f123456; 4], 233, 87), 0x7f123456);
}

fn axis(input: usize, output: usize) -> Vec<i32> {
    (0..output)
        .map(|pos| {
            let v = ((2 * pos + 1) * input * 128 + output / 2) / output;
            v.saturating_sub(128).min((input - 1) * 256) as i32
        })
        .collect()
}

#[test]
fn all_vector_remainders_and_bottom_up_rows() {
    check_resize(false)
}
#[test]
fn exact_vectors_and_bottom_up_rows() {
    check_resize(true)
}
fn check_resize(exact:bool) {
    if stools_raisr_supported() == 0 {
        return;
    }
    let mut weights = vec![0.0; 216 * 4 * PATCH * STRIDE];
    // An identity kernel in every orientation, strength, coherence and phase.
    for block in weights.chunks_mut(PATCH * STRIDE) {
        block[5 * STRIDE + 5] = 1.;
    }
    for factor in [3, 4] {
        for iw in 10..42 {
            let ih = 12;
            let w = iw * factor / 2;
            let h = ih * factor / 2;
            if w < 20 {
                continue;
            }
            let mut input = vec![0u32; iw * ih];
            for (p, sample) in input.iter_mut().enumerate() {
                let v = ((p * 457 + p * p * 73) % 256) as u32;
                let alpha = if iw % 2 == 1 && p % iw < 3 {
                    [0, 97, 223][p % 3]
                } else {
                    255
                };
                *sample = alpha << 24 | (255 - v) << 16 | v << 8 | (v / 3);
            }
            let mut output = vec![0x452a27d3u32; w * h + 2];
            let mut src = vec![f32::NAN; w * h];
            let mut dest = vec![f32::NAN; w * h];
            let mut valid = vec![0u8; w * h];
            let mut scratch = vec![0f32; 3 * w * (PATCH + 1)];
            let xx = axis(iw, w);
            let yy = axis(ih, h);
            let mut sample_job = Resize {
                input: input[(ih - 1) * iw..].as_ptr().cast(),
                output: output[1 + (h - 1) * w..].as_mut_ptr().cast(),
                columns: xx.as_ptr(),
                rows: yy.as_ptr(),
                source: src.as_mut_ptr(),
                result: dest.as_mut_ptr(),
                valid: valid.as_mut_ptr(),
                input_stride: -(iw as i32) * 4,
                output_stride: -(w as i32) * 4,
                input_width: iw as i32,
                input_height: ih as i32,
                width: w as i32,
                height: h as i32,
                first: 0,
                end: h as i32,
            };
            unsafe {
                let entry=if exact{stools_raisr_resize_exact2}else{stools_raisr_resize};
                if exact && factor !=4{
                    assert_eq!(entry(&sample_job),0);
                    continue;
                }
                assert_eq!(entry(&sample_job), 1);
                sample_job.end += 1;
                assert_eq!(entry(&sample_job), 0);
            }
            for (y, &sy) in yy.iter().enumerate() {
                let row = (sy >> 8) as usize;
                let top = (ih - 1 - row) * iw;
                let bottom = top.saturating_sub(iw);
                for (x, &sx) in xx.iter().enumerate() {
                    let l = (sx >> 8) as usize;
                    let r = (l + 1).min(iw - 1);
                    let oracle=if exact{oracle_exact}else{sample};
                    let rgb = oracle(
                        [
                            input[top + l],
                            input[top + r],
                            input[bottom + l],
                            input[bottom + r],
                        ],
                        sx as u32 & 255,
                        sy as u32 & 255,
                    );
                    assert_eq!(rgb, output[1 + (h - 1 - y) * w + x]);
                    let luma =
                        (((rgb >> 16 & 255) * 54 + (rgb >> 8 & 255) * 183 + (rgb & 255) * 19 + 128)
                            >> 8) as f32;
                    assert_eq!(src[y * w + x], luma);
                    assert_eq!(dest[y * w + x], luma);
                    if (BORDER..w - BORDER).contains(&x) {
                        let center = 1 + (h - 1 - y) * w + x;
                        let opaque = output[center - BORDER..=center + BORDER]
                            .iter()
                            .all(|v| v >> 24 == 255);
                        assert_eq!(valid[y * w + x], u8::from(opaque));
                    }
                }
            }
            let before = output.clone();
            let mut stripe = Stripe {
                source: src.as_ptr(),
                result: dest.as_mut_ptr(),
                valid: valid.as_ptr(),
                filters: weights.as_ptr(),
                scratch: scratch.as_mut_ptr(),
                pixels: sample_job.output,
                stride: sample_job.output_stride,
                width: w as i32,
                height: h as i32,
                phases: if factor == 3 { 1 } else { 4 },
                first: BORDER as i32,
                end: (h - BORDER) as i32,
                strength: 100,
                stage: 0,
                strength_low: 0.001,
                strength_high: 0.02,
                coherence_low: 0.46,
                coherence_high: 0.17,
            };
            unsafe {
                assert_eq!(stools_raisr_batch(&stripe), 1);
                assert_eq!(dest, src);
                stripe.stage = 1;
                assert_eq!(stools_raisr_batch(&stripe), 1);
                stripe.first -= 1;
                assert_eq!(stools_raisr_batch(&stripe), 0);
            }
            assert_eq!(output, before);
            assert_eq!(output[0], 0x452a27d3);
            assert_eq!(output[w * h + 1], 0x452a27d3);
        }
    }
}


// Independent rational bilinear reference including premultiplied alpha.
fn oracle_exact(values:[u32;4],u:u32,v:u32) -> u32 {
    let weights = [(256-u)*(256-v),u*(256-v),(256-u)*v,u*v];
    let mut total=0u64;let mut channels=[0u64;3];
    for (pixel,weight) in values.iter().zip(weights) {
        let c=(pixel>>24) as u64*weight as u64;
        total+=c;
        for (i,s) in channels.iter_mut().enumerate(){*s+=((pixel>>(8*i))&255) as u64*c;}
    }
    let coverage=((total+32768)/65536) as u32;
    if coverage==0{return 0;}
    let mut result=coverage<<24;
    for (i,s) in channels.iter().enumerate(){result|=(((s+total/2)/total) as u32)<<(8*i);}
    result
}

#[test]
fn fractional_coverage(){
    for x in [0,64,192] {for y in [0,64,192] {
        for a in 0..=255 {for b in 0..=255 {
            let mixed=[0xff123456,a*0x01010101,b*0x01010101,0xff0000ff];
            let opaque=mixed.map(|c|c|0xff000000);
            for colors in [mixed,opaque] {
                assert_eq!(quarter(colors,x,y),oracle_exact(colors,x,y));
            }
        }}
    }}
}
