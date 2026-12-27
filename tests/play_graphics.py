"""Exercise the graphics card with real vendor DLLs on a private Windows desktop."""
import argparse
import ctypes
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

from window_player_test import CLI, check_png, wait, windows


def run(root, work, size, locale, missing=False):
    os.environ["FORGE_QA_RESOLUTION"] = size
    width, height = map(int, size.split("x"))
    project = work / "canal"

    def cli(*args):
        return json.loads(subprocess.check_output([*CLI, *map(str, args)], cwd=work, timeout=120))

    if not project.exists():
        cli("create", project, "--sample", "line")
    name = f"graphics{locale}{height}" + ("missing" if missing else "")
    selection = ["--project", str(project), "--session", name]
    screens = project / ".forge" / "runner" / cli("doctor")["platform"] / name / "screens"
    args = [*CLI, "play", *selection, "--width", str(width), "--height", str(height),
            "--locale", locale, "--sound", "off", "--method", "taa", "--vsync", "off",
            "--dlss-module", str(root / "dlss/ForgeDlss.dll") if not missing else str(work / "absent.dll"),
            "--app-id", "2585d5c9-cccb-4c8d-81ab-6e6871ad544a"]
    if not missing:
        args += ["--fsr-module", str(root / "fsr/ForgeFsr.dll"), "--xess-module", str(root / "xess/ForgeXess.dll")]

    with windows(args, size) as (send, title, finish):
        def expect(text):
            wait(lambda: text in title())
            print(name, title(), flush=True)

        def click(x, y):
            send((round(x * width / 1440), round(y * height / 810)))

        def capture(tag, w=width, h=height):
            previous = set(screens.glob("*.png"))
            send("F12")

            def completed():
                title()
                for path in set(screens.glob("*.png")) - previous:
                    try:
                        if path.read_bytes().endswith(b"IEND\xaeB" + b"\x60\x82"):
                            return path
                    except PermissionError:
                        continue
            path = wait(completed)
            check_png(path, w, h)
            shutil.copyfile(path, work / f"{name}-{tag}.png")

        expect(" 0   /  Forge")
        send("F2")
        expect("/   Graphics")
        # No gameplay commands may leak into the session through the open menu.
        send("d")
        send("Tab")
        send("Return")
        capture("keyboard")
        click(1140, 352)
        if missing:
            capture("missing")
            send("Escape")
            expect("/   F2")
        else:
            capture("dlss")
            click(1320, 668)
            expect("DLSS Quality")
            click(1160, 441)
            click(1320, 668)
            expect("/   DLAA ")
            capture("dlaa")
            click(1250, 352)
            click(1320, 668)
            expect("FSR Native")
            click(1360, 352)
            click(1320, 668)
            expect("XeSS Native")
            capture("xess")
            other = (2560, 1440) if height == 1080 else (1920, 1080)
            send(("size", *other))
            capture("resized", *other)
            send(("size", width, height))
            capture("restored")
            click(890, 42)
            expect("/   F2")
            send("F7")
            expect("XeSS Quality")
            send("F6")
            expect("/   Off ")
            send("F6")
            expect("/   TAA ")
            send("d")
            wait(lambda: " 0   /  Forge" not in title())
            send("F2")
            expect("/   Graphics")
            current = title()
            capture("paused")
            assert current == title()
            send("Escape")
            expect(" 100   /  Forge")
        report = finish()
    (work / f"{name}.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    direct = report["reconstruction"]
    menu = direct["graphics"]
    assert report["width"] == width and report["height"] == height
    assert report["commands"] == (0 if missing else 1)
    assert cli("replay", *selection)["matchesHead"]
    assert direct["actual"] == "Taa" and direct["fallback"] == 0
    assert not menu["checking"] and menu["checks"] == 1
    assert menu["edits"] == (0 if missing else 4)
    assert len(menu["options"]) == 19
    assert sum(o["state"] == "Ready" for o in menu["options"]) == (0 if missing else 17)
    assert sum(o["state"] == "Missing" for o in menu["options"]) == (5 if missing else 0)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--modules", type=Path, required=True)
    parser.add_argument("--size", choices=["1920x1080", "2560x1440"])
    parser.add_argument("--locale", choices=["ru", "en"])
    parser.add_argument("--output", type=Path)
    a = parser.parse_args()
    if not __debug__ or os.name != "nt":
        raise RuntimeError("Enable assertions and run on Windows")
    ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    if a.output:
        a.output.mkdir(parents=True, exist_ok=False)
    with tempfile.TemporaryDirectory(prefix="Forge graphics ") as temp:
        dest = a.output.resolve() if a.output else Path(temp)
        for size in ([a.size] if a.size else ["1920x1080", "2560x1440"]):
            for locale in ([a.locale] if a.locale else ["ru", "en"]):
                run(a.modules.resolve(), dest, size, locale)
        run(a.modules.resolve(), dest, size, locale, missing=True)
