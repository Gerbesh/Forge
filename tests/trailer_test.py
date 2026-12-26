"""Replay both decisions in the depot and compare the approved stills with decoded trailer frames."""
import argparse
import copy
import hashlib
import json
import os
from pathlib import Path
import struct
import subprocess
import tempfile

from delivery_test import CLI, ROOT, RUNNER

PLAN = ROOT / "samples/trailers/depot.json"


def call(cmd, *args, fail=False, path=None):
    env = dict(os.environ, FORGE_QA_SILENT="1", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    if path is not None:
        env["PATH"] = str(path)
    p = subprocess.run([*cmd, *args], env=env, cwd=ROOT, timeout=180, capture_output=True,
                       creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    data = json.loads(p.stdout)
    assert bool(p.returncode) == fail, (args, data, p.stderr[-300:])
    if fail:
        assert data["ok"] is False
    return data


def prepare(host, work):
    project = work / "depot"
    call(host, "create", project, "--3d")
    args = ["--project", project, "--session", "comparison"]

    def game(*commands):
        return call(host, *commands, *args)

    game("command", "dispatch", "--id", "not-for-marketing")
    game("simulate", "--ticks", "23")
    game("snapshot", "carrying")
    stalled = game("simulate", "--ticks", "17")
    assert stalled["world"]["blockedBy"] == 18
    game("fork", "B", "--point", "carrying")
    game("command", "clear")
    delivered = game("simulate", "--ticks", "73")
    assert game("replay")["matchesHead"]
    save, = (project / ".forge").rglob("comparison/session.json")
    return args, save, stalled["hash"], delivered["hash"]


def check_pixels(path, width, height):
    with path.open("rb") as f:
        assert f.read(8) == b"\x89PNG\r\n\x1a\n"
        f.seek(16)
        assert struct.unpack(">II", f.read(8)) == (width, height)


def check_movie(result):
    video = Path(result["file"])
    assert hashlib.sha256(video.read_bytes()).hexdigest().upper() == result["videoHash"]
    probe = subprocess.check_output(["ffprobe", "-v", "error", "-of", "json", "-show_entries",
                                     "stream=codec_type,width,height,nb_frames,avg_frame_rate", video], timeout=30)
    stream, = json.loads(probe)["streams"]
    assert stream["codec_type"] == "video" and int(stream["nb_frames"]) == result["frames"]
    assert (stream["width"], stream["height"]) == (result["width"], result["height"])
    assert stream["avg_frame_rate"] == str(result["fps"]) + "/1"

    def decode(file, frame=0):
        return subprocess.check_output(["ffmpeg", "-v", "error", "-nostdin", "-i", file, "-vf",
                                        f"select=eq(n\\,{frame})", "-frames:v", "1",
                                        "-pix_fmt", "rgb24", "-f", "rawvideo", "pipe:1"], timeout=45)

    errors = []
    for key in result["stills"]:
        image = decode(video.parent / key["image"])
        observed = decode(video, key["stillFrame"])
        assert len(observed) == len(image) == result["width"] * result["height"] * 3
        error = sum(abs(a - b) for a, b in zip(image[::97], observed[::97])) / len(image[::97])
        assert error < 5, (key["id"], error)
        errors.append(error)
    return round(max(errors), 3)


def flat(host, work, preview):
    project, plan = work / "orbit", work / "orbit.json"
    call(host, "create", project, "--2d")
    args = ["--project", project, "--session", "orbit"]
    call(host, "command", "center", *args)
    call(host, "simulate", "--ticks", "8", *args)
    angle = dict(x=0, y=0, z=0, angle=0, zoom=100)
    shot = dict(id="flat", branch="A", start=angle, end=dict(angle, x=1, y=2, zoom=140),
                frames=3, still=1, **{"from": 2, "to": 8})
    def write():
        plan.write_text(json.dumps(dict(schema=1, game="orbit", fps=24, shots=[shot])))
    write()
    assert call(host, "trailer", "check", plan, *args)["shots"][0]["tick"] == 5
    if preview:
        result = call(host, "trailer", "preview", plan, *args)
        assert result["stills"][0]["camera"] == dict(angle, x=.5, y=1, zoom=120)
        check_pixels(Path(result["folder"]) / "shot-flat.png", 1920, 1080)
    for invalid in [dict(z=1), dict(angle=90)]:
        shot["end"] = dict(angle, **invalid)
        write()
        assert "flat" in call(host, "trailer", "check", plan, *args, fail=True)["error"]


def check(host, work, preview, video):
    flat(host, work, preview)
    args, save, stopped, delivered = prepare(host, work)
    data = save.read_bytes()
    exports = save.parent / "exports"
    plan = json.loads(PLAN.read_bytes())
    for shot in plan["shots"]:
        shot.setdefault("caption", None)
        shot.setdefault("smooth", True)
    scratch = work / "edit.json"

    def trailer(operation, *flags, source=PLAN, **kw):
        report = call(host, "trailer", operation, source, *args, *flags, **kw)
        assert save.read_bytes() == data
        return report

    checked = trailer("check")
    assert checked["frames"] == 228 and checked["fps"] == 20
    shots = checked["shots"]
    assert (shots[3]["tick"], shots[3]["branch"], shots[3]["hash"]) == (40, "A", stopped)
    assert (shots[-1]["tick"], shots[-1]["branch"], shots[-1]["hash"]) == (96, "B", delivered)

    for patch in [dict(branch="missing"), dict(to=41), {"from": -1}, dict(still=40), dict(frames=0),
                  dict(id="OBSTACLE"), dict(extra="unexpected"), dict(id="../outside"),
                  dict(caption={"ru": "No English"}), dict(start=dict(plan["shots"][0]["start"], zoom=0))]:
        changed = copy.deepcopy(plan)
        changed["shots"][0].update(patch)
        scratch.write_text(json.dumps(changed))
        trailer("check", source=scratch, fail=True)
    trailer("check", "--width", "1921", fail=True)
    trailer("check", "--unexpected", "1", fail=True)
    trailer("preview", "--expect", "no", fail=True)
    trailer("check", "--live", fail=True)
    call(host, "trailer", "check", PLAN, "--project", args[1], "--session", "absent", fail=True)
    assert not list(args[1].rglob("absent")) and not exports.exists()
    if not preview:
        return {"validated": True}

    results = {}
    for w, h in ((1920, 1080), (2560, 1440)):
        dims = ["--width", str(w), "--height", str(h)]
        story = trailer("preview", *dims)
        folder = Path(story["folder"])
        assert not story["rendered"] and story["file"] is None
        assert not list(folder.glob("*.mp4")) and len(list(folder.glob("*.png"))) == len(shots)
        manifest = (folder / "trailer.json").read_bytes()
        assert b"not-for-marketing" not in manifest and str(work).encode() not in manifest
        assert json.loads(manifest)["proof"]["plan"] == plan
        if story["captions"] == "vtt":
            for locale, line in [("en", "A crate blocks the aisle"), ("ru", "Ящик перекрыл проход")]:
                cues = (folder / f"trailer.{locale}.vtt").read_text("utf8")
                assert cues.startswith("WEBVTT\n\n") and cues.count(line) == 1
                assert "00:00:03.500 --> 00:00:05.400\n" + line in cues
                assert "00:00:11.400" in cues
        else:
            assert not list(folder.glob("*.vtt"))
        first = 0
        for key, shot in zip(story["stills"], plan["shots"], strict=True):
            check_pixels(folder / key["image"], w, h)
            assert key["firstFrame"] == first and key["stillFrame"] == first + shot["still"]
            first += shot["frames"]
        assert first == checked["frames"]
        results[str(w)] = story["fingerprint"]
    assert results["1920"] != results["2560"]
    before = set(exports.iterdir())
    changed = copy.deepcopy(plan)
    changed["shots"][2]["end"]["x"] += 1
    scratch.write_text(json.dumps(changed))
    confirm = ["--expect", results["1920"]]
    mismatch = trailer("render", *confirm, source=scratch, fail=True)
    assert "storyboard" in mismatch["error"]
    if host == CLI:
        assert "ffmpeg" in trailer("render", *confirm, path=work, fail=True)["error"]
    assert set(exports.iterdir()) == before
    if video:
        movie = trailer("render", *confirm)
        assert movie["fingerprint"] == results["1920"] and movie["rendered"]
        results["maxChannelError"] = check_movie(movie)
        if host == CLI:
            original = call(host, "video", "--ui", "--from", "21", "--to", "23", *args)
            assert original["frames"] == 3 and original["ui"] and save.read_bytes() == data
    return results


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--preview", action="store_true", help="Render stills with wgpu")
    parser.add_argument("--video", action="store_true", help="Also encode and compare using FFmpeg and ffprobe")
    opts = parser.parse_args()
    if not __debug__:
        parser.error("Assertions required")
    (ROOT / ".work").mkdir(exist_ok=True)
    for command in ([RUNNER, CLI] if os.name == "nt" else [RUNNER]):
        with tempfile.TemporaryDirectory(dir=ROOT / ".work", prefix="shots ") as directory:
            print(json.dumps(check(command, Path(directory), opts.preview or opts.video, opts.video)), flush=True)
