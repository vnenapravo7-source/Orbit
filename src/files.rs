use image::{ImageFormat, ImageReader, Limits};
use std::{
    fs::File,
    io::{BufReader, Read, Write},
    path::Path,
};
pub enum View {
    Text(String),
    Pixels(image::RgbaImage),
    Saved(String),
}
pub fn open(name: &str, action: &str) -> Result<View, String> {
    let p = Path::new(name.trim().trim_matches('"'));
    #[cfg(windows)]
    if !matches!(p.components().next(),Some(std::path::Component::Prefix(x)) if matches!(x.kind(),std::path::Prefix::Disk(_)))
        || !p.is_absolute()
    {
        return Err("Укажите полный путь на локальном диске".into());
    }
    process(p, action).map_err(|e| e.to_string())
}
fn process(p: &Path, action: &str) -> Result<View, Box<dyn std::error::Error>> {
    if !p.is_file() {
        return Err("Файл не найден".into());
    }
    let f = File::open(p)?;
    let ext = p
        .extension()
        .unwrap_or_default()
        .to_string_lossy()
        .to_lowercase();
    if matches!(
        ext.as_str(),
        "txt"
            | "md"
            | "rs"
            | "toml"
            | "json"
            | "csv"
            | "log"
            | "xml"
            | "ini"
            | "py"
            | "js"
            | "css"
            | "html"
    ) {
        if action != "read" {
            return Err("Выберите изображение".into());
        }
        let mut buf = Vec::new();
        f.take(131073).read_to_end(&mut buf)?;
        let more = buf.len() > 131072;
        buf.truncate(131072);
        let mut text = String::from_utf8_lossy(&buf).into_owned();
        if more {
            text.push_str("\n… Показаны первые 128 КиБ")
        }
        return Ok(View::Text(text));
    }
    if f.metadata()?.len() > 48 * 1024 * 1024 {
        return Err("Лимит файла 48 МиБ".into());
    }
    let mut r = ImageReader::new(BufReader::new(f)).with_guessed_format()?;
    if !matches!(
        r.format(),
        Some(ImageFormat::Png | ImageFormat::Jpeg | ImageFormat::Bmp | ImageFormat::WebP)
    ) {
        return Err("Поддерживаются текст, PNG, JPEG, BMP и WebP".into());
    }
    let mut l = Limits::default();
    l.max_image_width = Some(8192);
    l.max_image_height = Some(8192);
    l.max_alloc = Some(128 << 20);
    r.limits(l);
    let img = r.decode()?;
    if action == "read" {
        return Ok(View::Pixels(img.thumbnail(1400, 950).into_rgba8()));
    }
    let fmt = match action {
        "png" => ImageFormat::Png,
        "jpg" => ImageFormat::Jpeg,
        _ => return Err("Неизвестный формат".into()),
    };
    let path = p.with_extension(format!("orbit.{action}"));
    let mut bytes = std::io::Cursor::new(Vec::new());
    if fmt == ImageFormat::Jpeg {
        image::DynamicImage::ImageRgb8(img.to_rgb8()).write_to(&mut bytes, fmt)?
    } else {
        img.write_to(&mut bytes, fmt)?
    }
    let mut out = File::create_new(&path)?;
    out.write_all(bytes.get_ref())?;
    Ok(View::Saved(path.display().to_string()))
}
#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn conversion() {
        let p = std::env::temp_dir().join(format!("orbit-{}.png", std::process::id()));
        image::RgbImage::new(8, 8).save(&p).unwrap();
        assert!(matches!(process(&p, "read"), Ok(View::Pixels(_))));
        assert!(process(&p, "jpg").is_ok());
        assert!(process(&p, "jpg").is_err());
        let dest = p.with_extension("orbit.jpg");
        assert_eq!(image::open(&dest).unwrap().width(), 8);
        std::fs::remove_file(dest).unwrap();
        std::fs::remove_file(p).unwrap();
    }
}
