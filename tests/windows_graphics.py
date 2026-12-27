"""Build and run the Windows graphics player without SDL, on a private desktop."""
import argparse
import ctypes
import json
import os
from contextlib import ExitStack
from pathlib import Path
import shutil
import subprocess
import tempfile
import time

from isolated_player import Desktop, require
from window_player_test import ROOT, check_png, wait


def package(work, guided, modules, dxc):
    cli = ROOT / "out/cli/forge.exe"
    project = work / "canal"
    flags = ["--project", project, "--release", "--graphics-menu", "on"]

    def run(*args, reject=False):
        result = subprocess.run([cli, *args], cwd=work, capture_output=True, timeout=100)
        assert result.returncode == int(reject), (result.stdout[-600:], result.stderr[-300:])
        return json.loads(result.stdout)

    run("create", project, "--sample", "line")
    run("build", "windows", *flags, "--motion-samples", "9", reject=True)
    flags += ["--motion-samples", "3"]
    if guided:
        run("build", "windows", *flags, "--dlss-module", guided, reject=True)
        flags += ["--dlss-module", guided, "--app-id", "2585d5c9-cccb-4c8d-81ab-6e6871ad544a"]
    if modules:
        flags += ["--fsr-module", modules / "fsr/ForgeFsr.dll", "--xess-module", modules / "xess/ForgeXess.dll"]
    if dxc:
        flags += ["--dxc-dir", dxc]
    player = Path(run("build", "windows", *flags)["exe"]).parent.resolve(strict=True)
    assert player.is_relative_to(project.resolve() / "dist")
    info = json.loads((player / "build.json").read_bytes())
    assert not info["development"] and info["graphics"]["files"] is not None
    assert info["files"] == sum(f.is_file() for f in player.rglob("*"))
    assert not any((player / f).exists() for f in ["SDL2.dll", "SDL2_ttf.dll", "forge.exe", "code"])
    assert str(work) not in json.dumps(info)
    assert not any(f.suffix in {".obj", ".exp", ".lib", ".pdb"} for f in player.rglob("*"))
    # Use a private installation and its ordinary save directory. Never open a
    # developer's real user profile or run on the active desktop.
    folder = work / "install"
    version, profile = "A" * 64, "b" * 32
    dest = folder / "versions" / version / "player"
    dest.parent.mkdir(parents=True)
    player.rename(dest)
    (folder / "writer.lock").touch()
    (folder / "current.json").write_text(json.dumps(dict(current=version, previous=None,
                                            highest="0.4.0", profile=profile)))
    save = folder / "profiles" / profile
    save.mkdir(parents=True)
    return dest / "ForgePlayer.exe", save


def exercise(work, executable, save, size, stage, guided, modules):
    width, height = map(int, size.split("x"))
    settings = save / "graphics/forge-graphics.v1.json"
    screens = save / "graphics/screens"
    os.environ["FORGE_QA_RESOLUTION"] = size
    with ExitStack() as stack:
        desktop = Desktop(stack, size)
        proc, log = stack.enter_context(desktop.process([str(executable), "--diagnostics", str(work)]))

        def window():
            if desktop.finished(proc, 0):
                raise RuntimeError(desktop.result(proc, log))
            return desktop.window(proc)
        hwnd = wait(window, timeout=32)
        assert desktop.size(hwnd) == (width, height)

        def title():
            buf = ctypes.create_unicode_buffer(256)
            require(desktop.title(window(), buf, len(buf)))
            return buf.value

        def expect(text):
            try:
                wait(lambda: text in title(), timeout=32)
            except TimeoutError:
                raise AssertionError((stage, text, title())) from None
            print(stage, title(), flush=True)

        def key(vk, scan):
            assert window() == hwnd
            require(desktop.post(hwnd, 0x100, vk, 1 | (scan << 16)))
            require(desktop.post(hwnd, 0x101, vk, 0xc0000001 | (scan << 16)))
            time.sleep(.14)

        def click(x, y):
            xy = round(x * width / 1440) | (round(y * height / 810) << 16)
            assert window() == hwnd
            require(desktop.post(hwnd, 0x201, 1, xy))
            require(desktop.post(hwnd, 0x202, 0, xy))
            time.sleep(.12)

        def capture(tag):
            seen = set(screens.glob("*.json"))
            key(123, 88)
            path = wait(lambda: next(iter(set(screens.glob("*.json")) - seen), None), timeout=12)
            image = path.with_suffix(".png")
            check_png(image, width, height)
            for item in (path, image):
                shutil.copyfile(item, work / (stage + "-" + tag + item.suffix))
            result = json.loads(path.read_bytes())
            assert (result["width"], result["height"]) == (width, height)
            print(tag, result["device"], result["tick"], result["reconstruction"]["label"], flush=True)
            return result

        expect("/   F3")
        if stage == "first":
            before = capture("start")
            assert before["tick"] == 0 and not settings.exists()
            click(785, 34)
            expect("/   Graphics")
            key(68, 32)
            click(1140 if guided else 1320, 352 if guided else 292)
            click(1320, 118)
            if guided:
                for x, y in [(1350, 292), (1320, 355), (1320, 420), (1320, 490), (1320, 555)]:
                    click(x, y)
            capture("pending")
            assert not settings.exists()
            click(1320, 668)
            expect("DLSS Quality RR" if guided else "/   Off ")
            wait(settings.exists, timeout=10)
            selected = capture("confirmed")
            assert selected["tick"] == 0
            direct = selected["reconstruction"]
            assert direct["graphics"]["profile"]["writes"] == 1
            if guided:
                assert direct["guidedFrames"] and direct["reflectionsActive"] and direct["rayAmbientActive"]
                assert direct["rayIndirectActive"] and direct["rayShadowsActive"] == "Soft"
            key(27, 1)
            key(81, 16)
            key(69, 18)
            click(510, 365)
            changed = capture("clicked")
            assert changed["reconstruction"]["picks"] == changed["reconstruction"]["hits"] == 1
            key(113, 60)
            key(76, 38)
            switched = capture("switched")
            assert switched["locale"] != before["locale"] and switched["light"] != before["light"]
            key(68, 32)
            time.sleep(1.0)
            key(114, 61)
            expect("/   Graphics")
            paused = capture("paused")
            assert paused["tick"] > 0 and paused["boardReuses"] > 0
            assert paused["reconstruction"]["motionSamples"] == 3
            assert paused["reconstruction"]["betweenSteps"] > 0, paused["reconstruction"]["fractionalFrames"]
            time.sleep(.4)
            assert capture("still")["tick"] == paused["tick"]
            key(27, 1)
        elif stage == "missing":
            expect("/   TAA ")
            key(114, 61)
            expect("/   Graphics")
            d = capture("adjusted")["reconstruction"]
            assert d["actual"] == "Taa" and d["graphics"]["profile"]["adjustment"] == "Method"
            assert d["reflectionsActive"] and d["rayIndirectActive"]
        else:
            expect("DLSS Quality RR" if guided else "/   Off ")
            restored = capture("restored")
            d = restored["reconstruction"]
            assert restored["tick"] > 0 and d["graphics"]["profile"]["restored"]
            assert not d["graphics"]["profile"]["adjusted"] and d["graphics"]["profile"]["writes"] == 0
            if modules:
                key(114, 61)
                expect("/   Graphics")
                for x, name in [(1250, "FSR Quality"), (1360, "XeSS Quality")]:
                    click(x, 352)
                    click(1320, 668)
                    expect(name)
                    capture(name.split()[0])
        desktop.send(proc, hwnd)
        assert desktop.finished(proc, 20000)
        desktop.result(proc, log)
        assert (save / "play.json").exists()


def run(work, guided, modules, dxc):
    exe, save = package(work, guided, modules, dxc)
    exercise(work, exe, save, "1920x1080", "first", guided, modules)
    if guided:
        profile = save / "graphics/forge-graphics.v1.json"
        original = profile.read_bytes()
        plugin = exe.parent / "runtimes/graphics/dlss/ForgeDlss.dll"
        # Test only this disposable package. A changed module must be skipped.
        data = plugin.read_bytes()
        try:
            plugin.write_bytes(data + b"changed")
            exercise(work, exe, save, "2560x1440", "missing", guided, modules)
            assert profile.read_bytes() == original
        finally:
            plugin.write_bytes(data)
    exercise(work, exe, save, "2560x1440", "second", guided, modules)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--guided", type=Path)
    parser.add_argument("--modules", type=Path)
    parser.add_argument("--dxc-dir", type=Path)
    parser.add_argument("--output", type=Path)
    a = parser.parse_args()
    if a.modules and not a.guided:
        parser.error("--modules also needs --guided for the DLSS to FSR switch")
    if not __debug__ or os.name != "nt":
        raise RuntimeError("Enable assertions and run on Windows")
    ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    os.environ["FORGE_QA_SILENT"] = "1"
    if a.output:
        a.output.mkdir(parents=True, exist_ok=False)
    with tempfile.TemporaryDirectory(prefix="Forge Windows ") as temp:
        run(a.output.resolve() if a.output else Path(temp), a.guided.resolve() if a.guided else None,
            a.modules.resolve() if a.modules else None, a.dxc_dir.resolve() if a.dxc_dir else None)
