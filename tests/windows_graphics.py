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


def package(work, guided, modules, dxc, vulkan, reflex=None, vulkan_xess=None, streamline=None):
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
    app_id = "2585d5c9-cccb-4c8d-81ab-6e6871ad544a"
    if vulkan:
        run("build", "windows", *flags, "--vulkan-dlss-module", vulkan, reject=True)
        run("build", "windows", *flags, "--dlss-module", vulkan, "--app-id", app_id, reject=True)
    if guided:
        run("build", "windows", *flags, "--dlss-module", guided, reject=True)
        flags += ["--dlss-module", guided]
    if vulkan:
        flags += ["--vulkan-dlss-module", vulkan]
    if streamline:
        run("build", "windows", *flags, "--streamline-module", streamline, reject=True)
        run("build", "windows", *flags, "--streamline-module", streamline.parent / "sl.common.dll",
            "--app-id", app_id, reject=True)
        flags += ["--streamline-module", streamline]
    if guided or vulkan or streamline:
        flags += ["--app-id", app_id]
    if modules:
        flags += ["--fsr-module", modules / "fsr/ForgeFsr.dll", "--xess-module", modules / "xess/ForgeXess.dll"]
    if reflex:
        run("build", "windows", "--project", project, "--release", "--reflex-module", reflex, reject=True)
        run("build", "windows", *flags, "--reflex-module", guided, reject=True)
        flags += ["--reflex-module", reflex]
    if vulkan_xess:
        run("build", "windows", "--project", project, "--release", "--vulkan-xess-module", vulkan_xess, reject=True)
        run("build", "windows", *flags, "--xess-module", vulkan_xess, reject=True)
        flags += ["--vulkan-xess-module", vulkan_xess]
    if dxc:
        flags += ["--dxc-dir", dxc]
    player = Path(run("build", "windows", *flags)["exe"]).parent.resolve(strict=True)
    assert player.is_relative_to(project.resolve() / "dist")
    info = json.loads((player / "build.json").read_bytes())
    assert not info["development"] and info["graphics"]["files"] is not None
    files = info["graphics"]["files"]
    for dll in ("nvngx_dlss.dll", "nvngx_dlssd.dll"):
        assert (dll in files) == bool(guided)
        assert ("vulkan-dlss/" + dll in files) == bool(vulkan)
    for name in ("ForgeXessVulkan.dll", "libxess.dll", "XeSS-LICENSE.txt"):
        assert ("vulkan-xess/" + name in files) == bool(vulkan_xess)
    for name in ("ForgeReflex.dll", "NVAPI-License.txt"):
        assert (name in files) == bool(reflex)
        if reflex:
            assert (player / "runtimes/graphics/reflex" / name).read_bytes() == (reflex.parent / name).read_bytes()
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


def check_latency(stage, save, key, click, capture, expect):
    profile = save / "graphics/forge-graphics.v3.json"

    def saved(mode, pairs=False):
        if not profile.exists():
            return False
        d = json.loads(profile.read_bytes())
        return d["Reflex"] == mode and d["FrameGeneration"] == pairs

    def active(mode, tag):
        expect("Reflex " + mode)
        wait(lambda: saved(mode), timeout=10)
        data = capture(tag)
        stats = data["reflex"]
        driver = stats["driver"]
        assert stats["active"] == stats["requested"] == mode and stats["current"]["confirmed"]
        assert driver["driverEnabled"] and driver["gameSleep"] and not driver["error"]
        assert driver["frames"] > 0 and driver["markers"] == 6 * driver["frames"] == 6 * driver["sleeps"]
        r = data["reconstruction"]
        state = r["graphics"]["reflex"]
        assert not r["generationRequested"] and state["supported"] and state["selected"] == mode
        assert state["confirmed"] and not state["failed"]
        if tag != "run":
            assert state["gameLatency"]["samples"] == 0
        return data

    if stage in ("latency-damaged", "latency-vulkan"):
        key(114, 61)
        expect("/   Graphics")
        data = capture("fallback")
        g = data["reconstruction"]["graphics"]
        assert not data.get("reflex") and not g["reflex"]["supported"]
        assert g["profile"]["adjustment"] == "Reflex" and not g["profile"]["writes"]
        return
    if stage == "latency":
        key(114, 61)
        expect("/   Graphics")
        click(1350, 118)
        data = capture("initial")
        assert data["reconstruction"]["graphics"]["reflex"]["supported"] and not data.get("reflex")
        assert not profile.exists()
        click(1240, 290)
        click(1320, 668)
        assert active("On", "low")["reflex"]["current"]["simulationToGpu"]["samples"] == 0
        key(27, 1)
        key(68, 32)
        # Get past the driver's first history window before opening the menu.
        time.sleep(1.6)
        key(114, 61)
        expect("/   Graphics")
        data = active("On", "run")
        assert data["tick"] > 0 and data["reflex"]["current"]["simulationToGpu"]["samples"] > 0
        # Reports may arrive late. The menu must catch up while paused and
        # presenting more menu frames must not change the gameplay percentiles.
        click(1350, 118)
        time.sleep(.7)
        timing = capture("timing")
        snapshot = timing["reconstruction"]["graphics"]["reflex"]["gameLatency"]
        assert snapshot["p95Ms"] >= snapshot["medianMs"] > 0
        assert snapshot["samples"] == timing["reflex"]["current"]["simulationToGpu"]["samples"]
        assert capture("still")["reconstruction"]["graphics"]["reflex"]["gameLatency"] == snapshot
        click(1350, 290)
        click(1320, 668)
        assert active("Boost", "boost")["reflex"]["previous"][-1]["mode"] == "On"
        return
    data = active("Boost", "restored")
    assert data["reconstruction"]["graphics"]["profile"]["restored"]
    key(113, 60)
    key(114, 61)
    expect("/   Graphics")
    click(1140, 352)
    click(1230, 575)
    capture("preview")
    click(1320, 668)
    expect("DLSS Quality")
    expect("FG 0")
    wait(lambda: saved("Off", True), timeout=10)
    key(27, 1)
    key(32, 57)
    time.sleep(.5)
    key(114, 61)
    expect("/   Graphics")
    paired = capture("paired")
    assert not paired.get("reflex") and paired["reconstruction"]["intermediates"] > 0
    click(1350, 118)
    click(1240, 290)
    assert capture("switch")["locale"] == "en"
    click(1320, 668)
    single = active("On", "exclusive")
    assert single["reconstruction"]["actual"] == "Dlss"
    assert single["reconstruction"]["intermediates"] == paired["reconstruction"]["intermediates"]
    click(1140, 290)
    click(1320, 668)
    wait(lambda: saved("Off"), timeout=10)
    data = capture("off")
    assert not data.get("reflex") and not data["reconstruction"]["generationRequested"]
    assert data["reconstruction"]["graphics"]["reflex"]["selected"] == "Off"


def exercise(work, executable, save, size, stage, guided, modules, backend, custom=None):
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
            def saved():
                assert window() == hwnd
                return next(iter(set(screens.glob("*.json")) - seen), None)

            path = wait(saved, timeout=32)
            image = path.with_suffix(".png")
            check_png(image, width, height)
            for item in (path, image):
                shutil.copyfile(item, work / (stage + "-" + tag + item.suffix))
            result = json.loads(path.read_bytes())
            assert (result["width"], result["height"]) == (width, height)
            menu = result["reconstruction"]["graphics"]
            if backend:
                assert menu["backend"] == backend and f" / {backend} / " in result["device"], result["device"]
            if menu["backend"] == "Vulkan" and menu["options"]:
                absent = ("Fsr",) if stage in ("xe-first", "xe-restore") else ("Fsr", "Xess")
                assert all(o["state"] == "NotConfigured" for o in menu["options"] if o["method"] in absent)
            print(tag, result["device"], result["tick"], result["reconstruction"]["label"], flush=True)
            return result

        expect("/   F3")
        if custom:
            custom(stage, save, key, click, capture, expect)
        elif stage.startswith("xe-"):
            if stage == "xe-first":
                key(114, 61)
                expect("/   Graphics")
                click(1360, 352)
                click(1320, 668)
                wait(settings.exists, timeout=10)
            broken = stage == "xe-damaged"
            expect("/   TAA " if broken else "XeSS Quality")
            current = capture("selected")["reconstruction"]
            assert current["actual"] == ("Taa" if broken else "Xess")
            if broken:
                assert current["graphics"]["profile"]["adjustment"] == "Method"
            else:
                assert current["applied"] > 0 and not current["fallback"]
                if stage == "xe-restore":
                    assert current["graphics"]["profile"]["restored"]
        elif stage.startswith("latency"):
            check_latency(stage, save, key, click, capture, expect)
        elif stage == "first":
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
        elif stage in ("generate", "restore-fg", "fallback-fg", "vulkan-fg"):
            expect("DLSS Quality RR")
            key(114, 61)
            expect("/   Graphics")
            current = capture("image")["reconstruction"]
            status = current["graphics"]["frameGeneration"]
            v2 = save / "graphics/forge-graphics.v2.json"

            def measure(method, previous):
                # Resume from the menu, let the train move, then pause via F3.
                key(27, 1)
                if previous == 0:
                    key(32, 57)
                # Change mode well before the stop at tick 100. The last leg
                # verifies that turning generation off leaves motion running.
                time.sleep(.42)
                key(114, 61)
                expect("/   Graphics")
                active = capture(method)["reconstruction"]
                count = active["intermediates"]
                assert active["requestedPairs"] >= count > previous and active["actual"] == method and active["generator"], (
                    method, previous, count, active["requestedPairs"], active["animatedFrames"], active["generationReason"])
                assert active["pairIntervals"]["count"] == count and active["pairIntervals"]["minimumUs"] > 0
                assert active["graphics"]["frameGeneration"]["generated"] == count
                time.sleep(.25)
                assert capture(method + "-paused")["reconstruction"]["intermediates"] == count
                return count

            if stage in ("fallback-fg", "vulkan-fg"):
                assert not status["supported"] and not status["enabled"] and not current["intermediates"]
                assert current["graphics"]["profile"]["adjustment"] == "FrameGeneration"
                assert current["graphics"]["profile"]["writes"] == 0
            elif stage == "generate":
                assert status["supported"] and not status["enabled"] and not v2.exists(), current
                click(1230, 575)
                click(1320, 668)
                expect("FG 0")
                wait(v2.exists, timeout=10)
                assert json.loads(v2.read_bytes())["FrameGeneration"]
                assert capture("ready")["reconstruction"]["intermediates"] == 0
                measure("Dlss", 0)
            else:
                expect("FG 0")
                assert current["graphics"]["profile"]["restored"] and status["enabled"]
                count = measure("Dlss", 0)
                for x, method, name in [(1250, "Fsr", "FSR Quality"), (1360, "Xess", "XeSS Quality")]:
                    click(x, 352)
                    click(1320, 668)
                    expect(name)
                    expect("FG " + str(count))
                    count = measure(method, count)
                before = capture("before-disable")
                click(1230, 575)
                click(1320, 668)
                wait(lambda: not json.loads(v2.read_bytes())["FrameGeneration"], timeout=10)
                key(27, 1)
                time.sleep(.6)
                after = capture("disabled")
                off = after["reconstruction"]
                assert after["tick"] > before["tick"] and off["animatedFrames"] > before["reconstruction"]["animatedFrames"]
                assert off["requestedPairs"] == before["reconstruction"]["requestedPairs"]
                assert not off["generationRequested"] and off["intermediates"] == count
                assert off["actual"] == "Xess" and not off["generator"]
        elif stage.startswith("missing"):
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
            if backend == "Vulkan":
                assert d["guidedFrames"] > 0
                key(114, 61)
                expect("/   Graphics")
                capture("image")
                for x, name in [(1140, "DLAA RR"), (1320, "DLSS Quality RR")]:
                    click(x, 430)
                    click(1320, 668)
                    expect(name)
                    assert capture(name.split()[0])["reconstruction"]["guidedFrames"] > 0
            elif modules:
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


def run(work, guided, modules, dxc, vulkan, generation, reflex, vulkan_xess=None):
    exe, save = package(work, guided, modules, dxc, vulkan, reflex, vulkan_xess)
    if vulkan_xess:
        os.environ.pop("WGPU_BACKEND", None)
        exercise(work, exe, save, "1920x1080", "xe-first", False, None, "Vulkan")
        profile = save / "graphics/forge-graphics.v1.json"
        original = profile.read_bytes()
        plugin = exe.parent / "runtimes/graphics/vulkan-xess/libxess.dll"
        data = plugin.read_bytes()
        try:
            plugin.write_bytes(data + b"changed")
            os.environ["WGPU_BACKEND"] = "vulkan"
            exercise(work, exe, save, "2560x1440", "xe-damaged", False, None, "Vulkan")
            assert profile.read_bytes() == original
        finally:
            plugin.write_bytes(data)
        exercise(work, exe, save, "2560x1440", "xe-restore", False, None, "Vulkan")
        assert profile.read_bytes() == original
        return
    if reflex:
        os.environ["WGPU_BACKEND"] = "dx12"
        exercise(work, exe, save, "1920x1080", "latency", guided, modules, "Dx12")
        file = save / "graphics/forge-graphics.v3.json"
        original = file.read_bytes()
        os.environ["WGPU_BACKEND"] = "vulkan"
        exercise(work, exe, save, "2560x1440", "latency-vulkan", guided, modules, "Vulkan")
        assert file.read_bytes() == original
        os.environ["WGPU_BACKEND"] = "dx12"
        plugin = exe.parent / "runtimes/graphics/reflex/ForgeReflex.dll"
        data = plugin.read_bytes()
        try:
            plugin.write_bytes(data + b"changed")
            exercise(work, exe, save, "1920x1080", "latency-damaged", guided, modules, "Dx12")
            assert file.read_bytes() == original
        finally:
            plugin.write_bytes(data)
        exercise(work, exe, save, "2560x1440", "latency-restore", guided, modules, "Dx12")
        return
    if guided or vulkan:
        os.environ.pop("WGPU_BACKEND", None)
    backend = "Dx12" if guided else "Vulkan" if vulkan else None
    exercise(work, exe, save, "1920x1080", "first", guided or vulkan, modules, backend)
    if generation:
        old = save / "graphics/forge-graphics.v1.json"
        original = old.read_bytes()
        exercise(work, exe, save, "1920x1080", "generate", True, modules, "Dx12")
        profile = save / "graphics/forge-graphics.v2.json"
        preferred = profile.read_bytes()
        if vulkan:
            os.environ["WGPU_BACKEND"] = "vulkan"
            exercise(work, exe, save, "2560x1440", "vulkan-fg", True, modules, "Vulkan")
            assert profile.read_bytes() == preferred
        os.environ["WGPU_BACKEND"] = "dx12"
        plugin = exe.parent / "runtimes/graphics/fsr/ForgeFsr.dll"
        data = plugin.read_bytes()
        try:
            plugin.write_bytes(data + b"changed")
            exercise(work, exe, save, "1920x1080", "fallback-fg", True, modules, "Dx12")
            assert profile.read_bytes() == preferred
        finally:
            plugin.write_bytes(data)
        exercise(work, exe, save, "2560x1440", "restore-fg", True, modules, "Dx12")
        assert old.read_bytes() == original
        return
    for api, provider in [("Dx12", "dlss"), ("Vulkan", "vulkan-dlss")]:
        if not (guided if api == "Dx12" else vulkan):
            continue
        os.environ["WGPU_BACKEND"] = api.lower()
        profile = save / "graphics/forge-graphics.v1.json"
        original = profile.read_bytes()
        # The two companions share a filename. Only the damaged group must fail.
        plugin = exe.parent / "runtimes/graphics" / provider / "nvngx_dlssd.dll"
        data = plugin.read_bytes()
        try:
            plugin.write_bytes(data + b"changed")
            exercise(work, exe, save, "2560x1440", "missing-" + provider, True, None, api)
            assert profile.read_bytes() == original
            if guided and vulkan and api == "Dx12":
                os.environ["WGPU_BACKEND"] = "vulkan"
                exercise(work, exe, save, "2560x1440", "vulkan", True, None, "Vulkan")
        finally:
            plugin.write_bytes(data)
    if backend:
        os.environ["WGPU_BACKEND"] = backend.lower()
    exercise(work, exe, save, "2560x1440", "second", guided or vulkan, modules, backend)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--guided", type=Path)
    parser.add_argument("--vulkan-guided", type=Path)
    parser.add_argument("--vulkan-xess", type=Path, help="Standalone Vulkan XeSS package without NVIDIA project ID")
    parser.add_argument("--modules", type=Path)
    extra = parser.add_mutually_exclusive_group()
    extra.add_argument("--generation", action="store_true")
    extra.add_argument("--reflex", type=Path, help="Reflex module with device discovery")
    parser.add_argument("--dxc-dir", type=Path)
    parser.add_argument("--output", type=Path)
    a = parser.parse_args()
    if a.vulkan_xess and (a.guided or a.vulkan_guided or a.modules):
        parser.error("--vulkan-xess exercises a Vulkan-only, XeSS-only installation")
    if a.reflex and not a.modules:
        parser.error("--reflex requires --modules with FSR interpolation")
    if a.generation and not a.modules:
        parser.error("--generation requires --modules with FSR interpolation")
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
            a.modules.resolve() if a.modules else None, a.dxc_dir.resolve() if a.dxc_dir else None,
            a.vulkan_guided.resolve() if a.vulkan_guided else None, a.generation, a.reflex.resolve() if a.reflex else None,
            a.vulkan_xess.resolve() if a.vulkan_xess else None)
