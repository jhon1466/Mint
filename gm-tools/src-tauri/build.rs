fn main() {
    println!("cargo:rerun-if-changed=icons/icon.ico");
    println!("cargo:rerun-if-changed=app.manifest");
    // The release workflow bakes its version in; the self-updater compares against it.
    println!("cargo:rerun-if-env-changed=MINT_BUILD_VERSION");
    // Release builds always run as administrator: Mint.Launcher needs the hosts file and port 443.
    // Debug builds skip it so `cargo test` works without elevation.
    let mut windows = tauri_build::WindowsAttributes::new();
    if std::env::var("PROFILE").as_deref() == Ok("release") {
        windows = windows.app_manifest(include_str!("app.manifest"));
    }
    tauri_build::try_build(tauri_build::Attributes::new().windows_attributes(windows))
        .expect("failed to run tauri build script");
}
