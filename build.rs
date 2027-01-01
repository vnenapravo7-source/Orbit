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
    println!("cargo:rerun-if-env-changed=STOOLS_CATALOG_MANIFEST_DIR");
    let manifests = env::var_os("STOOLS_CATALOG_MANIFEST_DIR")
        .map(PathBuf::from)
        .unwrap_or_else(|| PathBuf::from(env!("CARGO_MANIFEST_DIR")));
    for (name, variable) in [
        ("packages.sha256", "STOOLS_PACKAGE_HASHES"),
        ("packages.sizes", "STOOLS_PACKAGE_SIZES"),
    ] {
        let path = manifests
            .join(name)
            .canonicalize()
            .unwrap_or_else(|e| panic!("Could not open catalogue manifest {name}: {e}"));
        // Canonical Windows paths may use extended syntax, supported by include_str!.
        println!("cargo:rerun-if-changed={}", path.display());
        println!("cargo:rustc-env={variable}={}", path.display());
    }
    println!("cargo:rerun-if-changed=modules/shared/components.tsv");
}
