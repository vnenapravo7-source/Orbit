# sTools and the Slint winit backend

The vendored dependency is [i-slint-backend-winit 1.13.1](https://crates.io/api/v1/crates/i-slint-backend-winit/1.13.1/download), upstream archive SHA-256 `ba2a1f40bf70d4dfc5e7009673da72730ec32b4af680654975c6b39908bcd739`. The original license notices and source headers are retained.

- `frame_throttle.rs` falls back to 60 Hz for missing and invalid monitor refresh rates, including the Windows 0 Hz and 1 Hz default values. The upper target is 144 Hz. The timer rounds to whole milliseconds.
- `renderer/sw.rs` transfers the full backing bitmap when repainting a Win32 software surface. Rendering still uses incremental damage. This prevents blank areas after showing an obscured or hidden window.

The application uses this dependency through the local patch in the root Cargo.toml.
