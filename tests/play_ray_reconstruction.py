"""Real NGX guided/unguided captures and a live F4 change on a private Win32 desktop."""
import argparse
import ctypes
import json
import os
from pathlib import Path
import subprocess
import tempfile

from window_player_test import CLI, check_png, region, wait, windows


def run(root, module, size):
    def cli(*args, invalid=False):
        result = subprocess.run([*CLI, *map(str, args)], cwd=root, capture_output=True, timeout=120)
        if invalid:
            assert result.returncode and b"reflection" in result.stdout + result.stderr
            return
        assert result.returncode == 0, (result.stdout[-300:], result.stderr[-300:])
        return json.loads(result.stdout)

    os.environ["FORGE_QA_RESOLUTION"] = size
    w, h = map(int, size.split("x"))
    project = root / "canal"
    cli("create", project, "--sample", "line")
    common = ["--project", str(project), "--width", str(w), "--height", str(h),
              "--shading", "deferred", "--ray-shadows", "soft", "--method", "dlaa",
              "--app-id", "2585d5c9-cccb-4c8d-81ab-6e6871ad544a"]
    cli("reconstruct", *common, "--ray-reconstruction", "on", invalid=True)
    common += ["--reflections", "on"]
    missing = cli("reconstruct", *common, "--module", root/"missing.dll",
                  "--ray-reconstruction", "on", "--frames", 1)
    assert missing["rayReconstructionRequested"] and not missing["rayReconstructionActive"]
    assert missing["actual"] == "Taa" and missing["fallbackFrames"] == 1
    common += ["--module", str(module)]
    water = []
    for mode in ("on", "off"):
        path = root / (mode + ".png")
        captured = cli("reconstruct", *common, "--ray-reconstruction", mode, "--output", path)
        assert captured["reflectionsActive"] and captured["rayReconstructionActive"] == (mode == "on")
        assert captured["actual"] == "Dlaa" and captured["fallbackFrames"] == 0, captured
        check_png(path, w, h)
        water.append(region(path, w, (40, 715, 1850, 1040)))
    assert sum(abs(x-y) > 2 for x, y in zip(*water)) > 1000

    args = [*CLI, "play", *common, "--sound", "off", "--session", "guided", "--locale", "en",
            "--ray-reconstruction", "on", "--background-dlss", "on", "--motion-samples", "3",
            "--gpu-budget-ms", "0.01"]  # Force reductions using actual GPU samples.
    with windows(args, size) as (send, title, finish):
        def expect(text):
            try:
                wait(lambda: text in title())
            except TimeoutError:
                raise AssertionError((text, title())) from None

        expect("DLAA RR")
        send("F4")
        expect("DLAA   /")
        assert "reflections" not in title()
        send("F4")
        expect("DLAA RR")
        send("F7")
        expect("DLSS Quality RR")
        send("q")
        send("F12")
        send("d")
        expect(" TICK 100 ")
        report = finish()
    r = report["reconstruction"]
    assert r["rayReconstructionActive"] and r["rayReconstructionRequested"]
    assert r["reflectionsActive"] and r["rayShadowsActive"] == "Soft"
    assert 20 < r["guidedFrames"] < r["applied"] and r["actual"] == "Dlss", r
    budget = r["resolutionBudget"]
    assert budget["active"] and budget["samples"] > 0 and budget["changes"] > 0, budget
    assert budget["lowestPercent"] < 100 and r["sourceWidth"] < budget["limits"]["optimalWidth"], r
    assert report["commands"] == 1 and report["tick"] == 100
    assert len(report["screenshots"]) == 1
    check_png(Path(report["screenshots"][0]), w, h)
    assert cli("replay", "--project", project, "--session", "guided")["matchesHead"]
    (root/"result.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    print(size, r["guidedFrames"], "guided displays,", r["fallback"], "fallback", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--module", type=Path, required=True)
    parser.add_argument("--size", choices=["1920x1080", "2560x1440"], required=True)
    parser.add_argument("--output", type=Path)
    options = parser.parse_args()
    if not __debug__ or os.name != "nt":
        raise RuntimeError("Requires assertions and Windows")
    ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    if options.output:
        options.output.mkdir(parents=True, exist_ok=False)
    with tempfile.TemporaryDirectory(prefix="Forge guided ") as tmp:
        run(options.output.resolve() if options.output else Path(tmp), options.module.resolve(), options.size)
