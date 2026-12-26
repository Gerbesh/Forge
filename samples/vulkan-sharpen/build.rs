use std::{env, path::PathBuf, process::Command};

fn main() {
    const SOURCE: &str = "../dx12-sharpen/sharpen.hlsl";
    println!("cargo:rerun-if-changed={SOURCE}");
    println!("cargo:rerun-if-env-changed=FORGE_DXC");
    let output = PathBuf::from(env::var_os("OUT_DIR").unwrap()).join("sharpen.spv");
    let compiler = env::var_os("FORGE_DXC").unwrap_or_else(|| "dxc".into());
    let status = Command::new(compiler)
        .args([
            "-spirv",
            "-T",
            "cs_6_0",
            "-E",
            "sharpen",
            "-O3",
            "-WX",
            "-Ges",
            "-fvk-u-shift",
            "1",
            "0",
            "-fvk-s-shift",
            "2",
            "0",
            "-Fo",
        ])
        .arg(output)
        .arg(SOURCE)
        .status()
        .expect("Set FORGE_DXC to a DXC executable with SPIR-V support");
    assert!(
        status.success(),
        "HLSL compilation failed. Use DXC with SPIR-V support."
    );
}
