use std::{env, path::PathBuf};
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
    println!("cargo:rerun-if-changed=packages.sizes");
    println!("cargo:rerun-if-changed=modules/shared/components.tsv");
}
