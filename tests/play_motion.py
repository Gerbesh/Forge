"""Compare a recorded trip at two render rates on an isolated Win32 desktop."""
import argparse
import ctypes
import json
import os
from pathlib import Path
import subprocess
import tempfile
import time

from window_player_test import CLI, wait, windows


def run(work, size, module, require_motion):
    os.environ["FORGE_QA_RESOLUTION"] = size
    w, h = map(int, size.split("x"))
    project = work / "canal"

    def cli(*args):
        return json.loads(subprocess.check_output([*CLI, *map(str, args)], cwd=work, timeout=120))

    if not project.exists():
        cli("create", project, "--sample", "line")
    expected = None
    for samples in (1, 3):
        session = f"ride{h}s{samples}"
        selection = ["--project", str(project), "--session", session]
        args = [*CLI, "play", *selection, "--locale", "en", "--width", str(w),
                "--height", str(h), "--sound", "off", "--motion-samples", str(samples)]
        if module:
            args.extend(["--method", "fsr", "--frame-generation", "on", "--module", str(module.resolve())])
        else:
            args.extend(["--method", "off", "--vsync", "off"])
        with windows(args, size) as (send, title, finish):
            wait(lambda: " TICK 0 " in title())
            start = time.monotonic()
            send("d")
            wait(lambda: " TICK 100 " in title(), timeout=45)
            elapsed = time.monotonic() - start
            report = finish()
        (work/f"{session}.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
        d = report["reconstruction"]
        print(size, samples, "samples", report["frames"], "total frames", d["betweenSteps"],
              "same-tick moves", d["intermediates"], "extra presents", round(elapsed, 2), "s", flush=True)
        assert report["tick"] == 100 and report["commands"] == 1
        assert report["width"] == w and report["height"] == h
        assert cli("replay", *selection)["matchesHead"]
        assert d["motionSamples"] == samples
        assert 0 <= d["betweenSteps"] <= min(d["fractionalFrames"], d["animatedFrames"])
        if module:
            assert d["intermediates"] > 0 and not d["fallback"]
        if samples == 1:
            expected = report["hash"]
            assert d["betweenSteps"] == d["fractionalFrames"] == 0
        else:
            assert report["hash"] == expected
            if require_motion:
                assert d["betweenSteps"] > 0, "No spare frame time for intermediate poses"


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--size", choices=["1920x1080", "2560x1440"])
    parser.add_argument("--output", type=Path)
    parser.add_argument("--module", type=Path, help="FSR interpolation module")
    parser.add_argument("--require-motion", action="store_true")
    a = parser.parse_args()
    if not __debug__ or os.name != "nt":
        raise RuntimeError("Enable assertions and run on Windows")
    ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    if a.output:
        a.output.mkdir(parents=True, exist_ok=False)
    with tempfile.TemporaryDirectory(prefix="Forge motion ") as d:
        for size in ([a.size] if a.size else ["1920x1080", "2560x1440"]):
            run(a.output.resolve() if a.output else Path(d), size, a.module, a.require_motion)
