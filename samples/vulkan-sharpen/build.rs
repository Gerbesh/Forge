use std::{env, path::PathBuf, process::Command};

fn main() {
    const SOURCE: &str = "../dx12-sharpen/sharpen.hlsl";
    println!("cargo:rerun-if-changed={SOURCE}");
    let output = PathBuf::from(env::var_os("OUT_DIR").unwrap()).join("sharpen.spv");
    let (variable, fallback, args): (&str, &str, &[&str]) = if cfg!(feature = "slang") {
        (
            "FORGE_SLANGC",
            "slangc",
            &[
                "-lang",
                "slang",
                "-target",
                "spirv",
                "-entry",
                "sharpen",
                "-stage",
                "compute",
                "-profile",
                "sm_6_0",
                "-fvk-use-entrypoint-name",
                "-DFORGE_SPIRV=1",
                "-fvk-t-shift",
                "0",
                "0",
                "-warnings-as-errors",
                "all",
            ],
        )
    } else {
        (
            "FORGE_DXC",
            "dxc",
            &["-spirv", "-T", "cs_6_0", "-E", "sharpen", "-WX", "-Ges"],
        )
    };
    println!("cargo:rerun-if-env-changed={variable}");
    let compiler = env::var_os(variable).unwrap_or_else(|| fallback.into());
    let status = Command::new(compiler)
        .args(args)
        .args(["-O3", "-fvk-u-shift", "1", "0", "-fvk-s-shift", "2", "0"])
        .arg(if cfg!(feature = "slang") { "-o" } else { "-Fo" })
        .arg(output)
        .arg(SOURCE)
        .status()
        .unwrap_or_else(|e| {
            panic!("Set {variable} to a {fallback} executable with SPIR-V support: {e}")
        });
    assert!(
        status.success(),
        "{fallback} failed to compile the shader to SPIR-V"
    );
}
