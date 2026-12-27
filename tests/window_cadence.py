"""Verify the optional presentation deadline on private D3D12 and Vulkan windows."""
from contextlib import ExitStack
import os
from pathlib import Path
import sys

from isolated_player import Desktop

ROOT = Path(__file__).resolve().parents[1]
EXE = ROOT / "tests/Dlss/bin/Release/net10.0-windows/Dlss.exe"


def check(backend, height):
    size = f"{height*16//9}x{height}"
    print(f"Testing {backend} {size}", flush=True)
    os.environ["WGPU_BACKEND"] = backend
    with ExitStack() as stack:
        desktop = Desktop(stack, size)
        args = [EXE, "--cadence", ROOT / "samples/line", height]
        proc, stream = stack.enter_context(desktop.process(list(map(str, args))))
        if not desktop.finished(proc, 90_000):
            raise TimeoutError(size)
        print(desktop.result(proc, stream), flush=True)


if __name__ == "__main__":
    if sys.platform != "win32" or not EXE.exists():
        raise SystemExit("Build tests/Dlss in Release on Windows first")
    for api in ("dx12", "vulkan"):
        for h in (1080, 1440):
            check(api, h)
