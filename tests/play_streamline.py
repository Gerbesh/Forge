"""Exercise Streamline in a private Windows Runner session. Requires a DLSS-G capable device."""
import argparse
from contextlib import ExitStack
import ctypes
import json
import os
from pathlib import Path
import subprocess
import tempfile

from window_player_test import CLI, check_png, wait, windows


def run(work, size, module, guided, missing=False):
    os.environ["FORGE_QA_RESOLUTION"] = size
    w, h = map(int, size.split("x"))
    project = work / "canal"

    def cli(*args):
        return json.loads(subprocess.check_output([*CLI, *map(str, args)], cwd=work, timeout=120))

    if not project.exists():
        cli("create", project, "--sample", "line")
    name = ("missing" if missing else "stream") + str(h)
    selection = ["--project", str(project), "--session", name]
    library = work / "absent.dll" if missing else module
    args = [*CLI, "play", *selection, "--locale", "en", "--width", str(w), "--height", str(h),
            "--sound", "off", "--motion-samples", "3", "--method", "dlaa", "--vsync", "off",
            "--streamline-module", str(library), "--app-id", "2585d5c9-cccb-4c8d-81ab-6e6871ad544a",
            "--frame-generation", "on", "--generated-frames", "1"]
    if guided:
        args += ["--ray-reconstruction", "on", "--shading", "deferred", "--reflections", "on",
                 "--ray-gi", "on", "--gpu-budget-ms", "0.01"]
    if missing:
        from isolated_player import Desktop
        # Invalid options must fail validation before any window or plugin is opened.
        for extra in (["--background-dlss", "on"], ["--reflex", "on"],
                      ["--render-ahead", "adaptive"], ["--module", str(library)]):
            with ExitStack() as stack:
                desktop = Desktop(stack, size)
                proc, output = stack.enter_context(desktop.process([*args, *extra]))
                assert desktop.finished(proc, 10000)
                try:
                    desktop.result(proc, output)
                except RuntimeError as err:
                    assert "Streamline" in str(err), err
                else:
                    raise AssertionError(extra)
    with windows(args, size) as (send, title, finish):
        def expect(text):
            wait(lambda: text in title())
        expect(" TICK 0 ")
        print(size, title(), flush=True)
        if missing:
            assert "TAA (fallback)" in title() and "FG unavailable" in title()
            report = finish()
            stream = report["reconstruction"]["streamline"]
            assert not stream["attached"] and stream["reason"] and stream["sourceFrames"] == 0
            assert report["reconstruction"]["actual"] == "Taa"
            return
        assert "DLAA" in title() and "FG paused" in title()
        if guided:
            expect("DLAA RR")
            send("F4")
            expect("DLAA   /")
            assert "RT reflections" not in title()
            send("F4")
            expect("DLAA RR")
        send("F8")
        expect("FG off")
        send("F8")
        expect("FG paused")
        send("F7")
        expect("DLSS Quality RR" if guided else "DLSS Quality")
        send("F6")
        expect("/   TAA ")
        send("F6")
        expect("/   Off ")
        send("q")
        new = (2560, 1440) if h == 1080 else (1920, 1080)
        send(("size", *new))
        send("F6")
        expect("DLSS Quality RR" if guided else "DLSS Quality")
        send("F12")
        send("d")
        expect(" TICK 100 ")
        assert "FG paused" in title()
        report = finish()
    (work / f"{name}.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    direct = report["reconstruction"]
    stream = direct["streamline"]
    print(size, stream, flush=True)
    assert (report["width"], report["height"]) == new and len(report["screenshots"]) == 1
    check_png(Path(report["screenshots"][0]), *new)
    assert report["tick"] == 100 and report["commands"] == 1 and cli("replay", *selection)["matchesHead"]
    assert direct["actual"] == "Dlss" and direct["applied"] > 0 and not direct["fallback"]
    if guided:
        assert direct["rayReconstructionActive"] and direct["guidedFrames"] > 0
        assert direct["reflectionsActive"] and direct["rayIndirectActive"]
        assert direct["resolutionBudget"]["changes"] > 0 and direct["resolutionBudget"]["lowestPercent"] < 100
    assert direct["intermediates"] == 0 and direct["changes"] >= 5
    assert stream["requested"] and stream["attached"] and not stream["reason"] and not stream["statusFlags"]
    assert 0 < stream["enabledFrames"] < stream["sourceFrames"] == report["frames"]
    if not stream["additionalPresents"]:
        print("INCONCLUSIVE: no additional presents confirmed on this desktop", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--size", choices=["1920x1080", "2560x1440"])
    parser.add_argument("--module", type=Path, required=True)
    parser.add_argument("--output", type=Path)
    parser.add_argument("--ray-reconstruction", action="store_true")
    a = parser.parse_args()
    if not __debug__ or os.name != "nt":
        raise RuntimeError("Enable assertions and run on Windows")
    ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    if a.output:
        a.output.mkdir(parents=True, exist_ok=False)
    with tempfile.TemporaryDirectory(prefix="Forge Streamline ") as d:
        folder = a.output.resolve() if a.output else Path(d)
        sizes = [a.size] if a.size else ["1920x1080", "2560x1440"]
        run(folder, sizes[0], a.module.resolve(), a.ray_reconstruction, missing=True)
        for size in sizes:
            run(folder, size, a.module.resolve(), a.ray_reconstruction)
