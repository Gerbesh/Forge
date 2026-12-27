"""Restart the real player on a private Windows desktop with changing GPU capabilities."""
import argparse
import ctypes
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

from window_player_test import CLI, check_png, wait, windows


def run(work, guided, ordinary, modules):
    project = work / "canal"
    directory = work / "local settings"
    profile = directory / "forge-graphics.v1.json"

    def cli(*args):
        return json.loads(subprocess.check_output([*CLI, *map(str, args)], cwd=work, timeout=120))

    cli("create", project, "--sample", "line")
    platform = cli("doctor")["platform"]

    def play(name, size, module, label, action=None, budget=False, folder=directory):
        os.environ["FORGE_QA_RESOLUTION"] = size
        width, height = map(int, size.split("x"))
        selection = ["--project", str(project), "--session", name]
        args = [*CLI, "play", *selection, "--width", str(width), "--height", str(height),
                "--locale", "ru" if height == 1080 else "en", "--sound", "off", "--method", "taa",
                "--vsync", "off", "--graphics-profile", str(folder)]
        if module:
            args += ["--dlss-module", str(module), "--app-id", "2585d5c9-cccb-4c8d-81ab-6e6871ad544a"]
        if modules and name.startswith("cross"):
            args += ["--fsr-module", str(modules / "fsr/ForgeFsr.dll"),
                     "--xess-module", str(modules / "xess/ForgeXess.dll")]
        if budget:
            args += ["--gpu-budget-ms", "12"]
        screens = project / ".forge" / "runner" / platform / name / "screens"
        with windows(args, size) as (send, title, finish):
            def expect(fragment):
                try:
                    wait(lambda: fragment in title(), timeout=40)
                except TimeoutError:
                    raise AssertionError((name, fragment, title())) from None

            def click(x, y):
                send((round(x * width / 1440), round(y * height / 810)))

            expect("/   F2")
            expect(label)
            print(name, title(), flush=True)
            send("F2")
            expect("/   Graphics")
            if action == "save":
                click(1140, 352)
                click(1320, 118)
                for x, y in [(1350,292), (1320,355), (1320,420), (1320,490), (1320,555)]:
                    click(x, y)
                click(1320, 668)
                expect("DLSS Quality RR")
                wait(lambda: profile.exists())
                click(1150, 118)
                click(1160, 441)
                click(1320, 668)
                expect("DLAA RR")
                wait(lambda: json.loads(profile.read_text())["Preset"] == "Native")
            elif action in ("Fsr", "Xess"):
                click(1250 if action == "Fsr" else 1360, 352)
                click(1320, 668)
                expect("FSR Native" if action == "Fsr" else "XeSS Native")
                wait(lambda: json.loads((folder / profile.name).read_text())["Method"] == action)
            elif action == "fail":
                click(1320, 292)
                click(1320, 668)
                expect("/   Off ")
            elif action == "cancel":
                click(1320, 292)
                send("Escape")
                expect("/   F2")
                expect(label)
                send("F2")
                expect("/   Graphics")
            send("F12")

            def complete():
                for path in screens.glob("*.png"):
                    try:
                        if path.read_bytes().endswith(b"IEND\xaeB\x60\x82"):
                            return path
                    except PermissionError:
                        continue
            path = wait(complete)
            check_png(path, width, height)
            shutil.copyfile(path, work / (name + ".png"))
            send("Escape")
            expect("/   F2")
            if name == "recovered":
                send("F1")
                wait(lambda: " RTGI" not in title())
                send("F1")
                expect(" RTGI")
            report = finish()
        (work / (name + ".json")).write_text(json.dumps(report, indent=2), encoding="utf-8")
        assert report["width"] == width and report["height"] == height and report["commands"] == 0
        assert cli("replay", *selection)["matchesHead"]
        direct = report["reconstruction"]
        slot = direct["graphics"]["profile"]
        assert not direct["preparing"] and not slot["pending"] and not direct["fallback"], direct["label"]
        print(name, slot, flush=True)
        return direct, slot

    fhd, qhd = "1920x1080", "2560x1440"
    direct, slot = play("createprofile", fhd, guided, "/   TAA ", "save")
    assert slot["load"] == "Missing" and slot["writes"] == 2 and not slot["failed"]
    assert direct["rayReconstructionActive"] and direct["guidedFrames"] > 0
    data = profile.read_bytes()
    assert json.loads(data) == dict(Method="Dlss", Preset="Native", RayReconstruction=True,
                                    Shadows="Soft", Ambient=True, Indirect=True, Reflections=True)
    for name, size, module, label, adjusted in [
        ("otherresolution", qhd, guided, "DLAA RR", False),
        ("ordinary", fhd, ordinary, "DLAA   /", True),
        ("dynamic", qhd, guided, "DLAA   /", True),
        ("missing", fhd, work / "absent.dll", "/   TAA ", True),
        ("recovered", qhd, guided, "DLAA RR", False),
    ]:
        direct, slot = play(name, size, module, label, "cancel", name == "dynamic")
        assert slot["load"] == "Loaded" and slot["restored"] and slot["adjusted"] == adjusted
        assert slot.get("adjustment") == ("Method" if name == "missing" else "RayReconstruction" if adjusted else None)
        assert slot["writes"] == 0 and not slot["failed"] and not slot["skipped"]
        assert direct["actual"] == ("Taa" if name == "missing" else "Dlss")
        assert direct["rayReconstructionActive"] == (not adjusted)
        assert direct["reflectionsActive"] and direct["rayShadowsActive"] == "Soft"
        assert direct["rayAmbientActive"] and direct["rayIndirectActive"]
        assert profile.read_bytes() == data

    if modules:
        cross = work / "cross"
        cross.mkdir()
        (cross / profile.name).write_bytes(data)
        for name, size, label, action, method in [
            ("crossfsr", fhd, "DLAA RR", "Fsr", "Fsr"),
            ("crossxess", qhd, "FSR Native", "Xess", "Xess"),
            ("crossrestore", fhd, "XeSS Native", None, "Xess"),
        ]:
            direct, slot = play(name, size, guided, label, action, folder=cross)
            assert slot["restored"] and not slot["adjusted"] and slot["writes"] == int(action is not None)
            assert slot["method"] == direct["actual"] == method and not slot["guided"]
            assert direct["applied"] and direct["reflectionsActive"] and direct["rayIndirectActive"]
        assert profile.read_bytes() == data

    invalid = work / "invalid"
    invalid.mkdir()
    bad = invalid / profile.name
    bad.write_text('{"Method":"Dlss","Library":"untrusted.dll"}')
    direct, slot = play("invalid", qhd, None, "/   TAA ", folder=invalid)
    assert slot["load"] == "Invalid" and not slot["writes"] and "untrusted.dll" in bad.read_text()
    direct, slot = play("blocked", fhd, None, "/   TAA ", "fail", folder=bad)
    assert slot["failed"] and direct["actual"] == "Off" and "untrusted.dll" in bad.read_text()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--guided", type=Path, required=True)
    parser.add_argument("--ordinary", type=Path, required=True)
    parser.add_argument("--modules", type=Path, help="Also test FSR and XeSS switches across restarts")
    parser.add_argument("--output", type=Path)
    a = parser.parse_args()
    if not __debug__ or os.name != "nt":
        raise RuntimeError("Enable assertions and run on Windows")
    ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    if a.output:
        a.output.mkdir(parents=True, exist_ok=False)
    with tempfile.TemporaryDirectory(prefix="Forge profiles ") as temp:
        run(a.output.resolve() if a.output else Path(temp), a.guided.resolve(), a.ordinary.resolve(),
            a.modules.resolve() if a.modules else None)
