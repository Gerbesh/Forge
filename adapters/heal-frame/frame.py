"""Capture the starter clinic on the Heal it QA desktop, or inspect a recorded pick."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
import sys
import tempfile

HERE = Path(__file__).resolve().parent
WORK = HERE.parents[1] / ".work" / "heal-frame"
PROJECT = WORK / "project"
SIZES = ("1920x1080", "2560x1440")


def require(ok, message):
    if not ok:
        raise ValueError(message)


def inspect(path, pixel=None):
    data = json.loads(path.read_text(encoding="utf-8"))
    require(data["schema"] == "forge.heal-frame.v1" and data["coverage"] == "single-pick",
            "unsupported frame context")
    require(data["pixel_frame"] == "hover.png" and data["game_version"] and data["godot"],
            "missing frame or game version")
    x, y = data["pixel"]
    width, height = data["resolution"]
    require(f"{width}x{height}" in SIZES and data["resolution"] == data["window"],
            "unexpected window or frame size")
    require(type(x) is int and type(y) is int and 0 <= x < width and 0 <= y < height,
            "invalid pixel")
    require(pixel is None or list(pixel) == [x, y], "no pick recorded for this pixel")
    entity = data["entity"]
    require(entity["kind"] == "Staff" and re.fullmatch(r"[1-9][0-9]*", entity["id"]),
            "invalid staff identity")
    stamp = data["hover"]["stamp"]
    require(stamp == data["selected"]["stamp"] and type(stamp["speed"]) is int and stamp["speed"] == 0
            and re.fullmatch("[0-9a-fA-F]{64}", stamp["world_sha256"])
            and all(type(stamp[k]) is int and stamp[k] >= 0 for k in ("revision", "sim_second")),
            "invalid or changing world")
    for name, state in (("hover", "Hovered"), ("selected", "Selected")):
        png = path.with_name(name + ".png").read_bytes()
        require(data[name]["outline"] == state and
                hashlib.sha256(png).hexdigest() == data[name]["sha256"], f"invalid {name} capture")
        require(png[:16] == b"\x89PNG\r\n\x1a\n\0\0\0\rIHDR" and
                struct.unpack(">II", png[16:24]) == (width, height), f"invalid {name} dimensions")
    require(data["hover"]["sha256"] != data["selected"]["sha256"], "identical frames")
    return data


def capture(size, check_only):
    require(os.name == "nt", "capture requires the Windows QA desktop")
    require(PROJECT.resolve() == PROJECT and (PROJECT / ".forge-copy").is_file(),
            "run prepare.ps1 first, using a fresh local copy")
    profile = Path(tempfile.mkdtemp(prefix=size + "-", dir=WORK))
    toolchain = Path(os.environ["LOCALAPPDATA"]) / "Heal it" / "toolchain"
    godot = os.environ.get("HEALIT_GODOT") or next(
        (str(p) for p in toolchain.glob("godot-4.7*-mono/*/Godot_v4.7*.exe")
         if not p.name.endswith("_console.exe")), None)
    require(godot and Path(godot).is_file(), "set HEALIT_GODOT to the Godot .NET executable")
    env = {k: v for k, v in os.environ.items() if not k.startswith("HEALIT_")}
    for key in ("APPDATA", "LOCALAPPDATA", "USERPROFILE", "TEMP", "TMP", "DOTNET_CLI_HOME"):
        (profile / key).mkdir()
        env[key] = str(profile / key)
    dotnet = shutil.which("dotnet")
    require(dotnet, "dotnet not found on PATH")
    env.update(HEALIT_GODOT=godot, HEALIT_SKIP_TITLE="1", HEALIT_QA_RESOLUTION=size,
               HEALIT_QA_DIR=str(profile), HEALIT_PROFILE_PATH=str(profile / "profile.cfg"),
               HEALIT_SETTINGS_PATH=str(profile / "settings.cfg"),
               HEALIT_SAVE_ROOT=str(profile / "saves"), HEALIT_MOD_ROOT=str(profile / "mods"),
               DOTNET_ROOT=str(Path(dotnet).parent), DOTNET_CLI_TELEMETRY_OPTOUT="1")
    shutil.copyfile(HERE / "capture.gd", PROJECT / "game/tests/forge_frame.gd")
    args = [sys.executable, "-B", "game/tests/run_godot.py", "--render", "--script",
            "res://game/tests/forge_frame.gd", "--log-file", str(profile / "godot.log"),
            "--quit-after", "600"]
    if check_only:
        args.append("--check-only")
    print(profile, file=sys.stderr, flush=True)
    with (profile / "runner.log").open("wb") as log:
        proc = subprocess.run(args, cwd=PROJECT, env=env, stdin=subprocess.DEVNULL,
                              stdout=log, stderr=subprocess.STDOUT)
    output = (profile / "runner.log").read_text(encoding="utf-8", errors="replace")
    require(proc.returncode == 0 and "ERROR:" not in output, "Godot failed, see runner.log")
    if check_only:
        return {"checked": True}
    data = inspect(profile / "frame.json")
    require("x".join(map(str, data["window"])) == size, "wrong requested QA resolution")
    return data


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    modes = parser.add_subparsers(dest="mode", required=True)
    read = modes.add_parser("inspect")
    read.add_argument("path", type=Path)
    read.add_argument("--pixel", nargs=2, type=int)
    run = modes.add_parser("capture")
    run.add_argument("size", choices=SIZES)
    run.add_argument("--check-only", action="store_true")
    args = parser.parse_args()
    try:
        if args.mode == "capture":
            data = capture(args.size, args.check_only)
        else:
            data = inspect(args.path, args.pixel)
    except (OSError, ValueError, TypeError, KeyError) as exc:
        parser.exit(1, f"frame: {exc}\n")
    print(json.dumps(data, ensure_ascii=False))


if __name__ == "__main__":
    main()
