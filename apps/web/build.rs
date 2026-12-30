use std::{env, fs, path::PathBuf, process::Command};

fn main() {
    println!("cargo:rerun-if-changed=../../assets/CodexTray.ico");
    println!("cargo:rerun-if-env-changed=RC_EXE");
    let out = PathBuf::from(env::var_os("OUT_DIR").unwrap());
    let rc = env::var_os("RC_EXE").unwrap_or_else(|| "rc.exe".into());
    fs::write(
        out.join("app.rc"),
        "1 ICON \"../../assets/CodexTray.ico\"\r\n",
    )
    .unwrap();
    let status = Command::new(rc)
        .args(["/nologo", "/fo"])
        .arg(out.join("app.res"))
        .arg(out.join("app.rc"))
        .status()
        .expect("Install Windows SDK or use build.ps1 to locate rc.exe");
    assert!(status.success(), "Failed to compile application icon");
    println!("cargo:rustc-link-arg={}", out.join("app.res").display());
}
