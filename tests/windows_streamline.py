"""Exercise opt-in NVIDIA presentation in a packaged player on a private desktop."""
import argparse
import ctypes
import json
import os
from pathlib import Path
import tempfile
import time

from windows_graphics import package, exercise, wait


def check(stage, save, key, click, capture, expect):
    profile = save / "graphics/streamline/forge-graphics.v2.json"

    def snapshot(tag):
        result = capture(tag)["reconstruction"]
        sl = result.get("streamline")
        if stage == "fallback":
            assert not sl and result["actual"] == "Taa" and not result["generationRequested"]
            assert not result["graphics"]["profile"]["restored"]
            return result
        assert sl and sl["attached"] and not sl["reason"] and sl["sourceFrames"] > 0, sl
        assert not sl["statusFlags"] and sl["last"]["maximumGenerated"] >= 1, sl
        assert not result["graphics"]["reflex"]["supported"]
        assert not result["intermediates"] and not result["requestedPairs"]
        fg = result["graphics"]["frameGeneration"]
        assert fg["provider"] == "DLSS" and fg["enabled"] == sl["requested"]
        return result

    if stage == "fallback":
        snapshot("ordinary")
        return
    if stage == "first":
        assert not profile.exists()
        initial = snapshot("initial")
        assert initial["actual"] == "Taa"
        assert sum(o["state"] == "Ready" for o in initial["graphics"]["guided"]) == 5
        assert not initial["graphics"]["frameGeneration"]["supported"]
        key(114, 61)
        expect("/   Graphics")
        click(1140, 352)  # DLSS Quality
        click(1230, 575)  # opt in
        click(1320, 118)
        for x, y in [(1350, 292), (1320, 355), (1320, 420), (1320, 490), (1320, 555)]:
            click(x, y)
        snapshot("preview")
        assert not profile.exists()
        click(1320, 668)
        expect("DLSS Quality RR")
        wait(profile.exists, timeout=10)
        assert json.loads(profile.read_bytes())["FrameGeneration"]
        key(27, 1)
    else:
        expect("DLSS Quality RR")
        assert snapshot("restore")["graphics"]["profile"]["restored"]
    start = snapshot("ready")
    assert start["rayReconstructionActive"] and start["generationRequested"], start["label"]
    assert start["streamline"]["enabledFrames"] == 0
    # A saved train is already between stops and reopens paused.
    if stage == "first":
        key(68, 32)
    else:
        key(32, 57)
    time.sleep(.8)
    key(114, 61)
    expect("/   Graphics")
    active = snapshot("motion")
    sl = active["streamline"]
    assert sl["enabledFrames"] > 0 and active["animatedFrames"] > 0, sl
    # A non-focused desktop may return just one present. Never infer an
    # intermediate frame from the requested multiplier or render rate.
    assert active["graphics"]["frameGeneration"]["generated"] == sl["additionalPresents"]
    print("Streamline", sl, flush=True)
    if not sl["additionalPresents"]:
        print("INCONCLUSIVE: no additional presents confirmed on this desktop", flush=True)
    time.sleep(.35)
    assert snapshot("still")["streamline"]["enabledFrames"] == sl["enabledFrames"]
    if stage == "first":
        return
    for x, label in [(1140, "DLAA RR"), (1320, "DLSS Quality RR")]:
        click(x, 430)
        click(1320, 668)
        expect(label)
        assert snapshot(label.split()[0])["rayReconstructionActive"]
    click(1230, 575)
    click(1320, 668)
    wait(lambda: not json.loads(profile.read_bytes())["FrameGeneration"], timeout=10)
    key(27, 1)
    time.sleep(.5)
    off = snapshot("off")
    assert not off["generationRequested"] and off["streamline"]["enabledFrames"] == sl["enabledFrames"]
    assert off["animatedFrames"] > active["animatedFrames"]
    options = off["graphics"]["options"]
    if any(o["method"] == "Xess" and o["state"] == "Ready" for o in options):
        key(114, 61)
        expect("/   Graphics")
        # These providers prepare on a worker. The DLSS context must stay
        # on the presenting thread through retirement and reactivation.
        for x, method, label in [(1360, "Xess", "XeSS"), (1250, "Fsr", "FSR"), (1140, "Dlss", "DLSS")]:
            click(x, 352)
            click(1320, 668)
            expect(label + " Quality")
            state = snapshot("switch-" + method)
            assert state["actual"] == method and not state["generationRequested"]


def run(work, module, dxc, modules):
    exe, save = package(work, None, modules, dxc, None, streamline=module)
    root = exe.parent
    files = json.loads((root / "build.json").read_bytes())["graphics"]["files"]
    sl = root / "runtimes/graphics/streamline"
    assert len(list(sl.glob("*.dll"))) == 11
    for path in sl.glob("*.dll"):
        assert "streamline/" + path.name in files
        assert path.read_bytes() == (module.parent / path.name).read_bytes()
    os.environ.pop("WGPU_BACKEND", None)

    def test(size, stage):
        exercise(work, exe, save, size, stage, True, None, "Dx12", check)

    test("1920x1080", "first")
    profile = save / "graphics/streamline/forge-graphics.v2.json"
    original = profile.read_bytes()
    companion = sl / "sl.dlss_d.dll"
    contents = companion.read_bytes()
    try:
        companion.write_bytes(contents + b"changed")
        test("2560x1440", "fallback")
        assert profile.read_bytes() == original
    finally:
        companion.write_bytes(contents)
    test("2560x1440", "second")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--module", type=Path, required=True, help="Streamline module with Ray Reconstruction")
    parser.add_argument("--dxc-dir", type=Path, required=True)
    parser.add_argument("--modules", type=Path, help="Also test FSR and XeSS from fsr/ and xess/")
    parser.add_argument("--output", type=Path)
    args = parser.parse_args()
    if not __debug__ or os.name != "nt":
        raise RuntimeError("Enable assertions and run on Windows")
    ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    os.environ["FORGE_QA_SILENT"] = "1"
    if args.output:
        args.output.mkdir(parents=True, exist_ok=False)
    with tempfile.TemporaryDirectory(prefix="Forge Windows ") as temp:
        run(args.output.resolve() if args.output else Path(temp), args.module.resolve(), args.dxc_dir.resolve(),
            args.modules.resolve() if args.modules else None)
