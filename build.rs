use std::{env, fs, path::PathBuf};
fn main() {
    if env::var("CARGO_CFG_TARGET_OS").as_deref() == Ok("windows") {
        println!("cargo:rerun-if-changed=assets/stools.rc");
        println!("cargo:rerun-if-changed=assets/stools.ico");
        let out = PathBuf::from(env::var_os("OUT_DIR").unwrap());
        let res = if env::var("CARGO_CFG_TARGET_ENV").unwrap() == "msvc" {
            let path = out.join("stools.res");
            let status = std::process::Command::new("rc.exe")
                .args(["/nologo", "/fo"])
                .arg(&path)
                .arg("assets/stools.rc")
                .status()
                .expect("Run from Visual Studio Developer PowerShell with Windows SDK");
            assert!(status.success(), "Cannot compile sTools icon");
            path
        } else {
            let path = out.join("stools.o");
            let status = std::process::Command::new("x86_64-w64-mingw32-windres")
                .args(["-i", "assets/stools.rc", "-O", "coff", "-o"])
                .arg(&path)
                .status()
                .expect("MinGW windres");
            assert!(status.success(), "Cannot compile sTools icon");
            path
        };
        println!("cargo:rustc-link-arg-bin=hub={}", res.display());
    }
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
