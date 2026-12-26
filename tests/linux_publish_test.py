"""Package public templates, then play the extracted Linux builds offline under Xvfb."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import stat
import subprocess
import sys
import tarfile
import tempfile

from window_player_test import CLI, await_audio_tail, check_effects, linux, wait

DEPOT = "87a685d9d440737d75b1e1042e9a891d840285f6ec1a686c0f8a3adfbdca2bcc"
ORBIT = "ED98A085537F8C623008A64D3F4FF9B445792BFE8699DFF14264F55394F26EBF"


def sha(file):
    with file.open('rb') as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def call(*args):
    result = subprocess.run([*CLI, *args], capture_output=True, timeout=180)
    assert result.returncode == 0, (result.stdout[-1200:], result.stderr[-400:])
    return json.loads(result.stdout)


def verify(game, project):
    app = game/"ForgePlay"
    assert os.access(app, os.X_OK)
    files = [p for p in game.rglob('*') if p.is_file()]
    build = json.loads((game/"build.json").read_bytes())
    assert build["files"] == len(files) and not build["development"] and build["project"] == project
    assert all(not f.is_symlink() and f.suffix not in (".cs", ".csproj", ".pdb", ".dmp") and
               ".forge" not in f.parts and "private-test" not in f.name for f in files)
    for name in ("Forge.Runner.dll", "Forge.Telemetry.dll", "templates", "code", "obj", ".git"):
        assert not (game/name).exists(), name
    for name in ("libcoreclr.so", "libhostfxr.so", "ForgePlay.dll", "Game.dll", "libforge_renderer.so"):
        assert (game/name).is_file()
    notices = game/"notices"
    assert sha(notices/"components.json").upper() == build["noticesSha256"]
    index = json.loads((notices/"components.json").read_bytes())
    assert index["target"] == "x86_64-unknown-linux-gnu"
    assert sha(game/"ForgePlay.deps.json") == index["depsSha256"]
    assert len(index["files"]) == 5
    for name, digest in index["files"].items():
        assert Path(name).name == name and sha(notices/name) == digest
    rust = json.loads((notices/"rust-dependencies.json").read_bytes())
    assert rust["notices_sha256"] == sha(notices/"RUST-NOTICES.txt")
    assert rust["target"] == index["target"]
    assert all(any(text["kind"] in ("upstream", "license", "reference") for text in p["notices"])
               for p in rust["packages"])
    assert {crate for p in rust["packages"] for crate in p["used_by"]} == {"forge-core", "forge-renderer", "forge-modules"}
    return build["contract"]


def upgrade(root, game, state, size, env, cmd, project, expected):
    import fcntl

    before = state.read_bytes()
    source = state.parent.name
    manifest = root/"game.toml"
    content = manifest.read_text("utf-8")
    assert 'version = "0.4.0"' in content
    manifest.write_text(content.replace('version = "0.4.0"', 'version = "0.4.1"'), encoding="utf-8")
    updated = Path(call("build", "linux", "--release", "--project", root)["exe"]).parent
    destination = verify(updated, project)
    assert source != destination
    target = state.parent.parent/destination/state.name

    def transfer(*args, fail=False):
        result = subprocess.run(args, cwd=state.parent, env={**os.environ, **env}, timeout=30, capture_output=True)
        if fail:
            assert result.returncode == 1 and not json.loads(result.stderr)["ok"], result.stderr
        else:
            assert result.returncode == 0, (args, result.stderr)
            return json.loads(result.stdout)

    prepare = [game/"ForgePlay", "--prepare-save"]
    accept = [updated/"ForgePlay", "--import-save", source]
    proof = transfer(*prepare)
    assert proof["prepared"] and proof["hash"] == expected
    # The source and destination must both be closed. Reject links and never
    # replace a pre-existing game, including a dangling session symlink.
    with (state.parent/"writer.lock").open("rb") as gate:
        fcntl.flock(gate, fcntl.LOCK_EX | fcntl.LOCK_NB)
        transfer(*accept, fail=True)
    assert not target.exists()
    target.symlink_to(target.parent/"missing")
    transfer(*accept, fail=True)
    assert target.is_symlink()
    target.unlink()
    with (target.parent/"writer.lock").open("rb") as gate:
        fcntl.flock(gate, fcntl.LOCK_EX | fcntl.LOCK_NB)
        transfer(*accept, fail=True)
    result = transfer(*accept)
    assert result["imported"] and result["proof"] == proof["proof"] and result["hash"] == expected
    transfer(*accept, fail=True)
    assert json.loads(target.read_bytes()) == dict(json.loads(before), contract=destination)
    for app in (updated/"ForgePlay", game/"ForgePlay"):
        with linux([app, *cmd[1:]], size, env) as (_, title, finish):
            wait(lambda: f' {proof["tick"]}   /  Forge' in title())
            resumed = finish()
            assert resumed["commands"] == 0 and resumed["hash"] == expected
    assert state.read_bytes() == before and not list(target.parent.glob("*.stage"))
    print(project, "upgrade and rollback", source, destination, result["proof"], flush=True)


def exercise(work, output, project, size):
    width, height = size.split("x")
    os.environ["FORGE_QA_RESOLUTION"] = size
    root = work/project
    call("create", root, "--sample", project)
    (root/"assets").mkdir(exist_ok=True)
    (root/"assets/private-test.crash.json").write_text("private")
    (root/"assets/private-test.telemetry.json").write_text("private")
    report = call("build", "linux", "--release", "--project", root)
    src = Path(report["exe"]).parent
    assert src.parent == root/"dist/linux-x64"
    assert verify(src, project) == report["contract"]
    name = "Forge-" + project + "-linux-x64"
    archive = work/(name + ".tar.gz")
    with tarfile.open(archive, "w:gz", compresslevel=4) as tar:
        tar.add(src, arcname=name)
    # No access to the build tree is needed after packaging.
    install = work/"Fresh profile"
    with tarfile.open(archive) as tar:
        tar.extractall(install, filter='data')
    game = install/name
    contract = verify(game, project)
    app = game/"ForgePlay"
    home = work/"home"
    home.mkdir(exist_ok=True)
    env = {"HOME": str(home), "XDG_DATA_HOME": str(home/"data"), "PATH": str(home/"no-tools"),
           "DOTNET_ROOT": str(home/"no-runtime"), "DOTNET_MULTILEVEL_LOOKUP": "0", "DOTNET_ROLL_FORWARD": "Disable"}
    for forbidden in (["mcp"], ["--project", str(root)], ["--session","debug"], ["--dev"], ["--branch","B"]):
        cli = subprocess.run([app, *forbidden], capture_output=True, timeout=10, cwd=home, env={**os.environ, **env})
        assert cli.returncode == 1 and b"Unexpected arguments" in cli.stderr, cli.stderr
    state = home/"data/Forge/games"/project/contract/"session.json"
    assert not state.exists()
    tick, expected = (96, DEPOT) if project == "depot" else (74, ORBIT)
    cmd = [app, "--width", width, "--height", height, "--locale", "ru" if project == "depot" else "en"]
    dirs = [game] + [path for path in game.rglob('*') if path.is_dir()]
    for path in [p for p in game.rglob('*') if p.is_file()] + dirs:
        path.chmod(stat.S_IMODE(path.stat().st_mode) & ~0o222)
    try:
        for first in (True, False):
            raw = work/f"{project}-{first}.raw"
            with linux(cmd, size, env, audio_file=raw) as (send, title, finish):
                if first:
                    if project == "depot":
                        send('d')
                        wait(lambda: ' 40   /  Forge' in title())
                        send('c')
                    else:
                        send('z')
                wait(lambda: f' {tick}   /  Forge' in title())
                if first:
                    await_audio_tail(raw)
                result = finish()
                assert result['hash'] == expected and result['tick'] == tick, result
                assert result['commands'] == ((2 if project == "depot" else 1) if first else 0)
                assert [result['width'], result['height']] == [int(width), int(height)]
            audio = result["audio"]
            assert audio["driver"] == "disk" and audio["enabled"] and not audio["dropped"], audio
            if first:
                check_effects(raw, result, project)
            else:
                assert audio["cues"] == 0 and not any(raw.read_bytes()), "Old cues replayed on resume"
            print(project, "start" if first else "resume", audio, flush=True)
            save = json.loads(state.read_bytes())
            assert save['world'] == expected and save['contract'] == contract
        assert verify(game, project) == contract
        upgrade(root, game, state, size, env, cmd, project, expected)
    finally:
        for path in dirs:
            path.chmod(0o755)
    print(project, size, tick, "resumed", expected, sha(archive), flush=True)
    if output:
        shutil.copyfile(archive, output/archive.name)
        (output/(archive.name+".sha256")).write_text(sha(archive)+"  "+archive.name+"\n", encoding="ascii")


if __name__ == "__main__":
    if not __debug__ or sys.platform != "linux":
        raise RuntimeError("Run on Linux x64 with assertions enabled")
    parser = argparse.ArgumentParser()
    parser.add_argument("--output", type=Path)
    opt = parser.parse_args()
    if opt.output:
        opt.output.mkdir(parents=True, exist_ok=False)
    os.environ.update(FORGE_QA_SILENT="1", SDL_AUDIODRIVER="dummy", SDL_RENDER_DRIVER="software")
    with tempfile.TemporaryDirectory(prefix="Forge Linux ") as path:
        for sample, size in (("depot","1920x1080"), ("orbit","2560x1440")):
            exercise(Path(path), opt.output, sample, size)
