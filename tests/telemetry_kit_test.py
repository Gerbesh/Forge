"""Replay old sample saves with two trusted portable kits and check isolated telemetry on Windows."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import tempfile
import uuid

from delivery_test import ROOT, run
from telemetry_test import invoke


def check_game(work, previous, current, name, action):
    work.mkdir()
    source, target = "A" * 64, "B" * 64
    old = work / "versions" / source / "player"
    new = work / "versions" / target / "player"
    shutil.copytree(previous / name, old)
    shutil.copytree(current / name, new)
    contracts = [json.loads((d / "build.json").read_bytes())["contract"] for d in (old, new)]
    metrics = work / "metrics"
    metrics.mkdir()
    slot = uuid.uuid4().hex
    scratch = work / "profiles" / slot
    scratch.mkdir(parents=True)
    pointer = work / "current.json"
    pointer.write_text(json.dumps(dict(current=source, highest="0.4.0")))
    (work / "writer.lock").touch()

    def play(*args):
        return run([previous / "Studio/forge.exe"], *args, "--project", old, "--session", "play", cwd=work)

    play("command", action)
    play("simulate", "--ticks", "8")
    play("snapshot", "earlier")
    play("simulate", "--ticks", "15")
    play("fork", "B", "--point", "earlier")
    play("simulate", "--ticks", "5")
    assert play("replay")["matchesHead"]
    original = (old / ".forge/sessions/play/session.json").read_bytes()
    assert json.loads(original)["contract"] == contracts[0]
    save = scratch / "play.json"
    save.write_bytes(original)
    for player in (old, new):
        invoke([player / "ForgePlayer.exe"], work, "--check-transfer", slot, contracts[0])
        assert save.read_bytes() == original
    proof = (scratch / "before.json").read_bytes()
    assert proof == (scratch / "after.json").read_bytes()
    branches = json.loads(proof)["branches"]
    assert sorted(b["tick"] for b in branches) == [13, 23]
    assert any(p["name"] == "earlier" for b in branches for p in b["points"])
    migrated = (scratch / "migrated.json").read_bytes()
    assert json.loads(migrated)["contract"] == contracts[1]
    assert json.loads(migrated)["world"] == json.loads(original)["world"]
    save.write_bytes(migrated)
    pointer.write_text(json.dumps(dict(current=target, highest="0.4.0", profile=slot)))
    player = [new / "ForgePlayer.exe", "--smoke"]
    invoke(player, work, "--headless")
    assert not list(work.rglob("*.telemetry.json"))
    invoke(player, work, "--telemetry", metrics, "--metrics", "performance")
    assert save.read_bytes() == migrated
    raw, = metrics.iterdir()
    assert raw.name.endswith(".run.telemetry.json")
    host = [current / "Studio/forge.exe"]
    review = run(host, "telemetry", "review", metrics, "--metrics", "performance", cwd=work)
    data = review["preview"]
    assert data["game"] == name.lower() and data["gameplay"] is None
    assert all(sum(data["performance"][group].values()) == 1 for group in ("step", "render"))
    output = metrics / "confirmed.telemetry.json"
    result = run(host, "telemetry", "export", metrics, "--metrics", "performance", "--confirm",
                 review["fingerprint"], "--output", output, cwd=work)
    assert result["saved"] and not result["sent"]
    assert hashlib.sha256(output.read_bytes()).hexdigest().upper() == review["fingerprint"]
    assert raw.read_bytes() == output.read_bytes()
    return dict(branches=len(branches), contractChanged=contracts[0] != contracts[1], steps=1, renders=1)


def check(work, previous, current):
    for key in ("APPDATA", "LOCALAPPDATA", "USERPROFILE", "HOME", "TEMP", "TMP"):
        (work / key).mkdir()
        os.environ[key] = str(work / key)
    os.environ.update(PATH=str(Path(os.environ["SystemRoot"]) / "System32"),
                      DOTNET_ROOT=str(work / "missing"), DOTNET_MULTILEVEL_LOOKUP="0")
    for folder in (previous, current):
        assert not run([folder / "Studio/forge.exe"], "doctor", cwd=work)["sdk"]
    actions = dict(Depot="dispatch", Line="depart", Orbit="center", Cleanup="call")
    return {name: check_game(work / name, previous, current, name, action) for name, action in actions.items()}


if __name__ == "__main__":
    if not __debug__ or os.name != "nt":
        raise RuntimeError("Run on Windows without -O")
    args = argparse.ArgumentParser(description=__doc__)
    args.add_argument("previous", type=Path, help="Trusted earlier portable kit with player save transfer")
    args.add_argument("current", type=Path, help="Trusted portable kit with local metrics")
    options = args.parse_args()
    with tempfile.TemporaryDirectory(dir=ROOT/".work", prefix="transfer metrics ") as tmp:
        print(json.dumps(check(Path(tmp), options.previous.resolve(), options.current.resolve())))
