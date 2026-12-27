// One short-lived worker per image. No file paths or network input.
// Downsample large sheets before sending BGRA pixels over the anonymous pipe.
use std::io::{self, Cursor, Read, Write};
type ResultOf<T> = Result<T, Box<dyn std::error::Error>>;

pub fn decode() -> Result<(), Box<dyn std::error::Error>> {
    let mut compressed = Vec::new();
    io::stdin()
        .take(32 * 1024 * 1024 + 1)
        .read_to_end(&mut compressed)?;
    if compressed.len() > 32 * 1024 * 1024 {
        return Err("WebP size".into());
    }
    let mut out = io::BufWriter::new(io::stdout().lock());
    decode_frame(&compressed, &mut out)?;
    out.flush()?;
    Ok(())
}
fn decode_frame(compressed: &[u8], out: &mut impl Write) -> ResultOf<usize> {
    let mut reader = image_webp::WebPDecoder::new(Cursor::new(compressed))?;
    reader.set_memory_limit(560 * 1024 * 1024);
    let (w, h) = reader.dimensions();
    let (w, h) = (w as usize, h as usize);
    if w == 0 || h == 0 || w * h > 115_000_000 || reader.is_animated() {
        return Err("WebP dimensions".into());
    }
    let (tw, th) = if w % 24 == 0 && h % 11 == 0 && w / 24 * 13 == h / 11 * 12 && w > 4608 {
        (4608, 2288)
    } else {
        (w, h)
    };
    if tw * th > 16_000_000 {
        return Err("WebP canvas".into());
    }
    let mut data = vec![0; reader.output_buffer_size().ok_or("WebP")?];
    reader.read_image(&mut data)?;
    let stride = if reader.has_alpha() { 4 } else { 3 };
    out.write_all(&(tw as u32).to_le_bytes())?;
    out.write_all(&(th as u32).to_le_bytes())?;
    if tw == w && th == h && stride == 4 {
        for pixel in data.chunks_exact_mut(4) {
            if pixel[3] == 0 {
                pixel[..3].fill(0)
            } else {
                pixel.swap(0, 2);
            }
        }
        out.write_all(&data)?;
        return Ok(w * h);
    }
    let mut row = vec![0; tw * 4];
    for y in 0..th {
        let y0 = y * h / th;
        let y1 = (y + 1) * h / th;
        for (x, pixel) in row.chunks_exact_mut(4).enumerate() {
            let x0 = x * w / tw;
            let x1 = (x + 1) * w / tw;
            let mut sum = [0u32; 4];
            for v in y0..y1 {
                for u in x0..x1 {
                    let i = (v * w + u) * stride;
                    let a = if stride == 4 { data[i + 3] as u32 } else { 255 };
                    for c in 0..3 {
                        sum[c] += a * data[i + 2 - c] as u32;
                    }
                    sum[3] += a;
                }
            }
            for c in 0..3 {
                pixel[c] = (sum[c] / sum[3].max(1)) as u8;
            }
            pixel[3] = (sum[3] / ((x1 - x0) * (y1 - y0)) as u32) as u8;
        }
        out.write_all(&row)?;
    }
    Ok(w * h)
}

#[test]
fn webp_keeps_pixels_and_alpha() {
    use image_webp::{ColorType, WebPEncoder};
    for color in [ColorType::Rgba8, ColorType::Rgb8] {
        let mut compressed = Vec::new();
        let mut out = Vec::new();
        let (bytes, expected): (&[u8], &[u8]) = if color == ColorType::Rgba8 {
            (&[4, 5, 6, 127, 7, 9, 13, 0], &[6, 5, 4, 127, 0, 0, 0, 0])
        } else {
            (&[1, 2, 3, 7, 8, 9], &[3, 2, 1, 255, 9, 8, 7, 255])
        };
        WebPEncoder::new(&mut compressed)
            .encode(bytes, 2, 1, color)
            .unwrap();
        assert_eq!(decode_frame(&compressed, &mut out).unwrap(), 2);
        assert_eq!(&out[8..], expected);
        compressed.truncate(8);
        assert!(decode_frame(&compressed, &mut Vec::new()).is_err());
    }
}
