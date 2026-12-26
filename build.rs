use std::{env, fs, path::PathBuf};
fn main() {
    println!("cargo:rerun-if-changed=packages.sha256");
    let out = PathBuf::from(env::var_os("OUT_DIR").unwrap()).join("embedded.rs");
    if env::var_os("CARGO_FEATURE_OFFLINE").is_none() {
        fs::write(out, "fn embedded(_:&str)->Option<&'static [u8]>{None}").unwrap();
        return;
    }
    let mut src = String::from("fn embedded(id:&str)->Option<&'static [u8]>{match id {");
    for line in fs::read_to_string("packages.sha256").unwrap().lines() {
        let (_, name) = line.split_once("  ").unwrap();
        let id = name.strip_suffix(".exe").unwrap();
        assert!(id.bytes().all(|c| c.is_ascii_lowercase()));
        let path = format!("/dist/compressed/{name}.gz");
        println!("cargo:rerun-if-changed=.{path}");
        src.push_str(&format!(
            "{id:?}=>Some(include_bytes!(concat!(env!(\"CARGO_MANIFEST_DIR\"),{path:?}))),"
        ));
    }
    src.push_str("_=>None}}");
    fs::write(out, src).unwrap();
}
