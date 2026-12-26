"""Exercise shipped Studio and players in a clean local profile with no SDK or game sources."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

from delivery_test import ROOT, inventory, run


def check(kit, work):
    assert kit.parent == ROOT / "out" and kit.name.startswith("Forge-")
    for key in ("APPDATA", "LOCALAPPDATA", "USERPROFILE", "HOME", "TEMP", "TMP"):
        (work / key).mkdir()
        os.environ[key] = str(work / key)
    os.environ.update(PATH=str(Path(os.environ["SystemRoot"]) / "System32"), FORGE_QA_SILENT="1",
                      DOTNET_ROOT=str(work / "no-sdk"), DOTNET_MULTILEVEL_LOOKUP="0")
    host = [kit / "Studio/forge.exe"]
    assert run(host, "doctor", cwd=work)["sdk"] is False
    reports = work / "private"
    reports.mkdir()
    flags = ["--smoke", "--headless", "--diagnostics", reports, "--inputs"]

    def player(directory, code, *extra):
        result = subprocess.run([directory / "ForgePlayer.exe", *flags, *extra], cwd=work, capture_output=True,
                                creationflags=subprocess.CREATE_NO_WINDOW, timeout=60)
        assert result.returncode == code

    def support(*args, **kwargs):
        return run(host, "support", "crash", *args, cwd=work, **kwargs)

    for name in ("Depot", "Orbit", "Line", "Cleanup"):
        original = inventory(kit / name)
        player(kit / name, 0)
        assert not list(reports.iterdir()) and inventory(kit / name) == original

    # An incomplete local copy fails before session construction. No world or
    # input data can be trusted yet, and repeated launches must not overwrite it.
    incomplete = work / "local-copy-private-name"
    shutil.copytree(kit / "Depot", incomplete, ignore=shutil.ignore_patterns("Game.dll"))
    player(incomplete, 1)
    first, = reports.iterdir()
    initial = first.read_bytes()
    player(incomplete, 1)
    assert first.read_bytes() == initial and len(list(reports.iterdir())) == 2
    for report in reports.iterdir():
        assert report.name.endswith(".crash.json")
        data = support("review", report)
        item = data["preview"]
        assert item["phase"] == "startup" and item["recording"] is None and not data["sent"]
        assert incomplete.name not in json.dumps(item) and work.name not in json.dumps(item)
        support("review", report, "--inputs", fail="No input journal")
        support("replay", report, "--project", kit / "Depot", fail="simulation step")

    for phase in ("step", "command"):
        case = ROOT / f"tests/cases/depot-crash-{phase}.json"
        out = work / (phase + ".json")
        preview = support("review", case, "--inputs")
        support("export", case, "--inputs", "--confirm", preview["fingerprint"], "--output", out)
        assert out.read_bytes() == case.read_bytes()
        result = support("replay", out, "--project", kit / "Depot")
        assert result["status"] == "completed" and not result["sameBuild"] and not result["sent"]
        assert result["attemptedTick"] == result["afterTick"] == (7 if phase == "step" else 0)
        support("replay", out, "--project", kit / "Orbit", fail="matching game")
    return {"kit": kit.name, "sdk": False, "clean": 4, "startupReports": 2, "repairs": 2, "sent": False}


if __name__ == "__main__":
    if not __debug__ or os.name != "nt":
        raise RuntimeError("Run on Windows without -O")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("kit", type=Path, help="Trusted output directory of tools/bundle.py")
    args = parser.parse_args()
    (ROOT / ".work").mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT/".work", prefix="Crash kit ") as scratch:
        print(json.dumps(check(args.kit.resolve(), Path(scratch))))
