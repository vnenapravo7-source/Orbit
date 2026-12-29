use hub::{core::Profile, equalizer};

// Render just the transfer curve when a filter changes. Both the GPU and
// Slint's software renderer support alpha images. The software renderer on
// Windows does not render dynamic SVG path commands.
pub(super) fn draw_response(p: &Profile) -> slint::Image {
    let db = equalizer::curve(p);
    let mut buffer = slint::SharedPixelBuffer::<slint::Rgba8Pixel>::new(1152, 360);
    let mut pixels = tiny_skia::PixmapMut::from_bytes(buffer.make_mut_bytes(), 1152, 360).unwrap();
    let mut paint = tiny_skia::Paint::default();
    paint.set_color_rgba8(255, 255, 255, 255);
    let mut line = tiny_skia::PathBuilder::new();
    line.move_to(0., 180. - db[0] * 14.8);
    for (i, v) in db.iter().enumerate().skip(1) {
        line.line_to(3. * i as f32, 180. - v * 14.8);
    }
    if let Some(path) = line.finish() {
        let stroke = tiny_skia::Stroke {
            width: 3.5,
            line_join: tiny_skia::LineJoin::Round,
            ..Default::default()
        };
        pixels.stroke_path(
            &path,
            &paint,
            &stroke,
            tiny_skia::Transform::identity(),
            None,
        );
    }
    slint::Image::from_rgba8_premultiplied(buffer)
}
