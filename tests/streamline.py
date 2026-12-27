"""Check NVIDIA DLSS Frame Generation inputs on an isolated Win32 desktop by default."""
import argparse
from contextlib import ExitStack
import os
from pathlib import Path
import subprocess
import sys

from isolated_player import Desktop

ROOT = Path(__file__).resolve().parents[1]
EXE = ROOT / "tests/Dlss/bin/Release/net10.0-windows/Dlss.exe"


def check(module, height, output, interactive, guided):
    size = f"{height*16//9}x{height}"
    print(f"Testing {size}", flush=True)
    options = ["--ray-reconstruction"] if guided else []
    if interactive:
        env = dict(os.environ, FORGE_QA_RESOLUTION=size, FORGE_QA_SILENT="1")
        subprocess.run([EXE, "--streamline-foreground", module.resolve(), ROOT / "samples/line",
                        str(height), output.resolve(), *options], check=True, timeout=150, env=env)
        return
    with ExitStack() as stack:
        desktop = Desktop(stack, size)
        args = [EXE, "--streamline", module.resolve(), ROOT / "samples/line", height, output.resolve(), *options]
        proc, stream = stack.enter_context(desktop.process(list(map(str, args))))
        if not desktop.finished(proc, 150_000):
            raise TimeoutError(size)
        print(desktop.result(proc, stream), flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--module", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--ray-reconstruction", action="store_true",
                        help="Use reflection guides, DLAA and variable-resolution DLSS through sl.dlss_d")
    parser.add_argument("--foreground", action="store_true",
                        help="Open visible windows and require observed double presents before and after pause")
    a = parser.parse_args()
    if sys.platform != "win32" or not EXE.exists() or not a.module.is_file():
        parser.error("Build tests/Dlss in Release and the Streamline module on Windows first")
    os.environ["WGPU_BACKEND"] = "dx12"
    a.output.mkdir(parents=True, exist_ok=False)
    for h in (1080, 1440):
        check(a.module, h, a.output, a.foreground, a.ray_reconstruction)
