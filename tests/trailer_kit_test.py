"""Export localized footage from the bundled recording with no developer SDK on PATH."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import zipfile

from trailer_test import ROOT, check_movie, check_pixels


def verify(archive, work, destination, effects=False):
    assert archive.parent == ROOT / "out" and archive.name.startswith("Forge-") and archive.suffix == ".zip"
    with archive.open("rb") as stream:
        assert archive.with_suffix(".zip.sha256").read_text().split() == [
            hashlib.file_digest(stream, "sha256").hexdigest(), archive.name]
    studio = work / archive.stem / "Studio"
    with zipfile.ZipFile(archive) as source:
        for member in source.infolist():
            if member.filename.startswith(archive.stem + "/Studio/"):
                assert (work / member.filename).resolve().is_relative_to(studio)
                source.extract(member, work)
    env = dict(os.environ, FORGE_QA_SILENT="1", DOTNET_MULTILEVEL_LOOKUP="0", FORGE_QA_RESOLUTION="1920x1080",
               DOTNET_ROOT=str(work / "absent"))
    for name in ("APPDATA", "HOME", "USERPROFILE", "LOCALAPPDATA", "TMP", "TEMP"):
        (work / name).mkdir()
        env[name] = str(work / name)
    encoder = Path(shutil.which("ffmpeg.exe")).parent
    env["PATH"] = os.pathsep.join([str(encoder), str(Path(os.environ["SystemRoot"]) / "System32")])
    movie_dir = work / "movies"
    movie_dir.mkdir()

    def run(*options):
        child = subprocess.run([studio / "forge.exe", *options], cwd=studio, env=env, capture_output=True,
                               creationflags=subprocess.CREATE_NO_WINDOW, timeout=180)
        assert not child.returncode, (child.stdout[-300:], child.stderr[-300:])
        return json.loads(child.stdout)

    assert not run("doctor")["sdk"]
    control = studio / ".forge/sessions/comparison/session.json"
    baseline = control.read_bytes()
    reports = {}
    for language in ("ru", "en", "clean"):
        args = ["trailers/depot.json", "--project", ".", "--session", "comparison",
                "--locale", "en" if language == "en" else "ru", "--captions", "vtt" if language == "clean" else "burn"]
        if effects:
            args.extend(["--sound", "effects"])
        story = run("trailer", "preview", *args)
        print(language, story["fingerprint"], flush=True)
        other = run("trailer", "preview", *args)
        assert story["stills"] == other["stills"], [(a["id"], a["worldHash"] == b["worldHash"],
            a["camera"] == b["camera"]) for a, b in zip(story["stills"], other["stills"]) if a != b]
        assert story["fingerprint"] == other["fingerprint"]
        result = run("trailer", "render", *args, "--expect", story["fingerprint"])
        assert result["fingerprint"] == story["fingerprint"] and result["frames"] == 228
        assert result["stills"] == story["stills"] and control.read_bytes() == baseline
        assert bool(result.get("audio")) == effects
        if effects:
            assert story["track"] == result["track"]
        error = check_movie(result)
        path = Path(result["folder"])
        for shot in result["stills"]:
            still = path / shot["image"]
            assert still.read_bytes() == (Path(story["folder"]) / shot["image"]).read_bytes()
            check_pixels(still, 1920, 1080)
        shutil.copytree(path, movie_dir / language)
        reports[language] = dict(fingerprint=result["fingerprint"], error=error, videoHash=result["videoHash"])
    assert len({r["videoHash"] for r in reports.values()}) == 3
    assert len(list((movie_dir / "clean").glob("*.vtt"))) == 2
    if effects:
        assert len({(movie_dir/lang/"effects.wav").read_bytes() for lang in reports}) == 1
    if destination:
        shutil.copytree(movie_dir, destination)
    print(json.dumps(dict(sdk=False, variants=reports)))


if __name__ == "__main__":
    if not __debug__ or os.name != "nt":
        raise RuntimeError("Run on Windows without -O")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archive", type=Path, help="Trusted local output of tools/bundle.py")
    parser.add_argument("--output", type=Path, help="Copy all three variants to a new directory")
    parser.add_argument("--effects", action="store_true", help="Render and verify stereo effects")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(dir=ROOT / ".work", prefix="Studio film ") as tmp:
        verify(args.archive.resolve(), Path(tmp), args.output, args.effects)
