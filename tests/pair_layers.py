"""Run both FSR swaps with repeatable overlays on an isolated Win32 desktop."""
import argparse
from contextlib import ExitStack
import os
from pathlib import Path
import sys

from isolated_player import Desktop

ROOT = Path(__file__).resolve().parents[1]
EXE = ROOT / "tests/Dlss/bin/Release/net10.0-windows/Dlss.exe"


def check(module, height, output, upscale_only, vendors):
    size = f"{height*16//9}x{height}"
    print(f"Testing {size}", flush=True)
    with ExitStack() as stack:
        desktop = Desktop(stack, size)
        mode = "--pair-fallback" if upscale_only else "--pair-layers"
        args = [EXE, mode, module.resolve(), ROOT / "samples/line", height, output.resolve()]
        if vendors:
            args.extend(path.resolve() for path in vendors)
        proc, stream = stack.enter_context(desktop.process(list(map(str, args))))
        if not desktop.finished(proc, 150_000):
            raise TimeoutError(size)
        print(desktop.result(proc, stream), flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--module", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--expect-upscale-only", action="store_true")
    parser.add_argument("--vendors", type=Path, nargs=2, metavar=("DLSS", "XESS"))
    a = parser.parse_args()
    if a.vendors and not all(p.is_file() for p in a.vendors):
        parser.error("Provide the DLSS and XeSS modules")
    if sys.platform != "win32" or not EXE.exists() or not a.module.is_file():
        parser.error("Build tests/Dlss in Release and the FSR interpolation module on Windows first")
    os.environ["WGPU_BACKEND"] = "dx12"
    a.output.mkdir(parents=True, exist_ok=False)
    for h in (1080, 1440):
        check(a.module, h, a.output, a.expect_upscale_only, a.vendors)
