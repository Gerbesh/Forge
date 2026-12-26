"""Run a real D3D12 swap chain with Reflex on an isolated Win32 desktop."""
import argparse
from contextlib import ExitStack
import json
import os
from pathlib import Path
import statistics
import sys

from isolated_player import Desktop

ROOT = Path(__file__).resolve().parents[1]
EXE = ROOT / "tests/Dlss/bin/Release/net10.0-windows/Dlss.exe"


def check(module, height, output):
    size = f"{height*16//9}x{height}"
    print(f"Testing {size}", flush=True)
    with ExitStack() as stack:
        desktop = Desktop(stack, size)
        args = [EXE, "--reflex-check", module.resolve(), ROOT / "samples/line", height]
        proc, stream = stack.enter_context(desktop.process(list(map(str, args))))
        if not desktop.finished(proc, 150_000):
            raise TimeoutError(size)
        report = json.loads(desktop.result(proc, stream).splitlines()[-1])
    path = output / f"{height}.json"
    path.write_text(json.dumps(report, indent=2), encoding="utf-8")
    print(report["device"], flush=True)
    for result in report["reports"]:
        times = result["stats"]["timings"]
        ms = [f["simulationToGpuMs"] for f in times if f["simulationToGpuMs"] is not None]
        latency = f"{statistics.median(ms):.3f} ms" if ms else "no GPU timestamp"
        print(size, result["pass"], result["mode"], len(times), latency, flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--module", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    a = parser.parse_args()
    if sys.platform != "win32" or not EXE.exists() or not a.module.is_file():
        parser.error("Build tests/Dlss in Release and the Reflex module on Windows first")
    os.environ["WGPU_BACKEND"] = "dx12"
    a.output.mkdir(parents=True, exist_ok=False)
    for h in (1080, 1440):
        check(a.module, h, a.output)
