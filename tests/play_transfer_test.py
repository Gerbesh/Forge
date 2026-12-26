"""Headless cross-version saves using real projects, two loaded game modules and private profiles."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

from window_player_test import CLI, ROOT


def execute(args, env, error=None):
    cmd = subprocess.run(args, cwd=ROOT, env=env, capture_output=True, timeout=100)
    if error:
        assert cmd.returncode == 1 and error in json.loads(cmd.stderr)["error"], (args, cmd.stderr[-500:])
        return
    assert cmd.returncode == 0, (args, cmd.stdout[-500:], cmd.stderr[-500:])
    return json.loads(cmd.stdout)


def exercise(work):
    env = dict(os.environ, FORGE_QA_SILENT="1", XDG_DATA_HOME=str(work/"data"),
               SDL_AUDIODRIVER="dummy", SDL_VIDEODRIVER="dummy")
    profiles = work/"data/Forge/games/depot"
    host = work/"host"
    subprocess.run(["dotnet", "publish", "managed/Forge.Play", "-c", "Release", "--no-self-contained",
                    "--nologo", "-v:q", "-o", host], env=env, cwd=ROOT, check=True, timeout=180)

    def cli(project, *words):
        return execute([*CLI, *words, "--project", project], env)

    def package(name, version, divergent_tick=None):
        root = work/name/"depot"
        execute([*CLI, "create", root, "--sample", "depot"], env)
        manifest = root/"game.toml"
        manifest.write_text(manifest.read_text().replace('version = "0.4.0"', f'version = "{version}"'))
        if divergent_tick is not None:
            code = root/"code/Warehouse.cs"
            before = "public string Hash()=>world.Hash();"
            text = code.read_text("utf-8")
            assert before in text
            # Only the abandoned branch or a named point on it changes, never the active world.
            code.write_text(text.replace(before, f'public string Hash()=>Tick == {divergent_tick} ? "different" : world.Hash();'),
                            encoding="utf-8")
        cli(root, "inspect", "world")
        record, = (root/".forge/runner").glob("*/main/session.json")
        contract = json.loads(record.read_bytes())["contract"]
        dll, = (root/".forge/modules").glob("*/Game.dll")
        install = work/(name+" player")
        shutil.copytree(host, install)
        shutil.copyfile(dll, install/"Game.dll")
        shutil.copyfile(manifest, install/"game.toml")
        for area in ("entities", "worlds", "materials", "assets", "shaders", "localization", "ui", "scenarios", "mods", "animations"):
            if (root/area).is_dir():
                shutil.copytree(root/area, install/area)
        (install/"build.json").write_text(json.dumps(dict(contract=contract, project="depot", development=False)))

        def run(*words, error=None):
            return execute(["dotnet", install/"ForgePlay.dll", *words], env, error)
        return root, record, contract, run

    root, original, old, prepare = package("original", "0.4.0")
    update, resumed, new, migrate = package("update", "0.4.1")
    _, _, wrong, reject = package("branch", "0.4.2", 40)
    _, _, drift, reject_point = package("snapshot", "0.4.3", 13)
    source, target = (profiles/c/"session.json" for c in (old, new))
    prepare("--slow-frames", "257", error="1..256")
    prepare("--prepare-save", error="No saved game")
    cli(root, "command", "dispatch")
    cli(root, "simulate", "--ticks", "13")
    cli(root, "snapshot", "carry")
    abandoned = cli(root, "simulate", "--ticks", "27")
    cli(root, "fork", "later", "--point", "origin")
    cli(root, "simulate", "--ticks", "22")
    cli(root, "command", "dispatch", "--at", "24", "--id", "future")
    data = original.read_bytes()
    source.write_bytes(data)
    for value in ("../depot", old.lower(), old[:-1]):
        migrate("--import-save", value, error="complete source contract")
    migrate("--import-save", new, error="already uses")
    migrate("--import-save", old, error="--prepare-save")
    result = prepare("--prepare-save")
    assert result["branches"] == 2 and result["tick"] == 22 and result["branch"] == "later"
    source.write_bytes(data+b"\n")
    migrate("--import-save", old, error="Stale transfer")
    source.write_bytes(data)
    reject("--import-save", old, error="Branch or snapshot diverged")
    reject_point("--import-save", old, error="Branch or snapshot diverged")
    assert not any((profiles/c/"session.json").exists() for c in (wrong, drift, new))
    assert not list(profiles.rglob("*.stage"))
    copied = migrate("--import-save", old)
    assert copied["proof"] == result["proof"] and copied["hash"] == result["hash"] and copied["contract"] == new
    migrated = target.read_bytes()
    assert json.loads(migrated) == dict(json.loads(data), contract=new)
    migrate("--import-save", old, error="already has")
    assert target.read_bytes() == migrated and source.read_bytes() == data
    # Ask the new game to replay the old branch and continue through the queued order.
    resumed.write_bytes(migrated)
    assert cli(update, "replay", "--branch", "A")["hash"] == abandoned["hash"]
    assert cli(update, "replay", "--branch", "A", "--point", "carry")["tick"] == 13
    next_state = cli(update, "simulate", "--ticks", "42")
    assert next_state["hash"] == cli(root, "simulate", "--ticks", "42")["hash"]
    assert cli(update, "replay")["matchesHead"]
    print("Transfer verified", result["branches"], "branches, named point, pending input, unchanged rollback, rejected drift",
          next_state["tick"], next_state["hash"])


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("Run with assertions enabled")
    with tempfile.TemporaryDirectory(prefix="Forge save ") as temp:
        exercise(Path(temp))
