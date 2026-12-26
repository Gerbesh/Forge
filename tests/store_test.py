"""Windows store adapters. No vendor tools, credentials or external services required."""
import argparse
import copy
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import tomllib

from delivery_test import CLI, ROOT, RUNNER, inventory, run, smoke

TARGETS = {"steam": {"appId": 1000, "depotId": 1001},
           "itch": {"project": "forge-local/demo-check", "channel": "windows-beta"}}


def destinations(project, game):
    path = project / "publishing/stores.json"
    path.parent.mkdir(exist_ok=True)
    path.write_text(json.dumps({"schema": 1, "game": game, "channels": {"beta": TARGETS}}))
    return path


def verify_files(ready, original):
    content = Path(ready["content"])
    actual = inventory(content)
    assert ready["verified"] and ready["receipt"] is None
    assert ready["files"] == len(actual) and ready["bytes"] == sum((content / s).stat().st_size for s in actual)
    if ready["store"] == "itch":
        assert ready["target"] == "forge-local/demo-check:windows-beta" and ready["scripts"] == []
        assert actual.pop(".itch.toml")
        assert tomllib.loads((content / ".itch.toml").read_text()) == {
            "actions": [{"name": "launch", "path": "ForgePlayer.exe"}]}
    else:
        assert ready["target"] == "1000/1001" and len(ready["scripts"]) == 2
        for kind in ("preview", "build"):
            path = content.parent / "scripts" / f"app_{kind}_1000.vdf"
            assert str(path) in ready["scripts"]
            script = path.read_text()
            for field in ('"AppID" "1000"', '"1001"', '"ContentRoot" "../content"', '"BuildOutput" "../output"',
                          '"LocalPath" "*"', '"DepotPath" "."', '"Recursive" "1"', f'"Preview" "{int(kind == "preview")}"'):
                assert field in script
            assert "setlive" not in script.lower() and "login" not in script.lower()
    assert actual == original
    return content


def check(work, render):
    project, tools = work / "depot", work / "local tools"
    run(CLI, "create", project, "--3d")
    config = destinations(project, "depot")
    text = config.read_text()
    common = ("--project", project, "--channel", "beta")
    package = Path(run(CLI, "build", "windows", "--release", "--project", project)["exe"]).parent
    original = inventory(package)
    dev = Path(run(CLI, "build", "windows", "--dev", "--project", project)["exe"]).parent
    # Compile a local double and pass its absolute path for every process test.
    subprocess.run(["dotnet", "build", ROOT / "tests/StoreTool", "-c", "Release", "-o", tools, "-v:q"],
                   cwd=ROOT, timeout=120, check=True, creationflags=subprocess.CREATE_NO_WINDOW)
    os.environ.update(FORGE_STEAM_BUILD_USER="local_fixture", BUTLER_API_KEY="fixture-value")
    log = tools / "invocations.jsonl"
    website = run(CLI, "release", "prepare", *common, "--package", package)
    digests = {website["digest"]}
    for store in ("steam", "itch"):
        opts = (*common, "--store", store)
        tool = tools / ("steamcmd.exe" if store == "steam" else "butler.exe")
        shutil.copyfile(tools / "StoreTool.exe", tool)

        def prepare(folder=package, **kw):
            return run(CLI, "release", "prepare", *opts, "--package", folder, **kw)

        def verify(*extra, **kw):
            return run(RUNNER, "release", "verify", *opts, *extra, **kw)

        def publish(mode, *extra, fixture="preview", fail=None, expected=None):
            os.environ["FORGE_STORE_TEST"] = fixture
            result = run(CLI, "publish", *opts, "--expect", expected or digest, "--mode", mode, "--tool", tool,
                         *extra, signing="must-not-leak", fail=fail)
            assert all(secret not in json.dumps(result) for secret in
                       ("private-tool-output", "fixture-value", "local_fixture", "must-not-leak"))
            return result.get("receipt")

        prepare(dev, fail="complete release")
        ready = prepare()
        digest = ready["digest"]
        assert digest not in digests and verify("--expect", digest) == ready and prepare() == ready
        digests.add(digest)
        content = verify_files(ready, original)
        if render:
            smoke(content / "ForgePlayer.exe", work / f"profile-{store}")
        previous = log.read_bytes() if log.exists() else b""
        publish("preview", expected="0" * 64, fail="digest")
        publish("preview", "--live", fail="Unexpected")
        publish("upload", fail="--confirm")
        publish("upload", "--confirm", "another-target", fail="--confirm")
        publish("preview", "--confirm", ready["target"], fail="--confirm")
        publish("live", fail="--mode")
        (content / ".hidden").write_text("extra")
        publish("preview", fail="staged content")
        (content / ".hidden").unlink()
        changed = Path(ready["scripts"][0]) if store == "steam" else content / ".itch.toml"
        pristine = changed.read_bytes()
        changed.write_bytes(pristine + b" ")
        publish("preview", fail="staged")
        changed.write_bytes(pristine)
        # One byte of a runtime DLL (outside the gameplay contract) must change the digest.
        path = package / "System.Runtime.dll"
        data = path.read_bytes()
        path.write_bytes(data[:-1] + bytes([data[-1] ^ 1]))
        verify(fail="source package changed")
        path.write_bytes(data)

        config.write_text(text.replace("1001", "2001").replace("windows-beta", "windows-other"))
        publish("preview", fail="settings")
        config.write_text(text.replace('"game":', '"game":"depot","game":'))
        verify(fail="duplicate")
        config.write_text(text.replace('"schema":', '"token":"private","schema":'))
        verify(fail="mapped")
        invalid = copy.deepcopy(json.loads(text))
        invalid["channels"]["beta"][store] = ({"appId": 1000, "depotId": 1000} if store == "steam" else
            {"project": "bad/slug:channel", "channel": "windows-beta"})
        config.write_text(json.dumps(invalid))
        verify(fail="Invalid")
        config.write_text(text)
        assert (log.read_bytes() if log.exists() else b"") == previous

        publish("preview", fixture="exit", fail="failed (11)")
        if store == "itch":
            publish("preview", fixture="omit", fail="every release file")
            publish("preview", fixture="malformed", fail="unexpected butler")
        else:
            publish("preview", fixture="failure", fail="build logs")
            publish("preview", fixture="noop", fail="did not generate")
            publish("upload", "--confirm", ready["target"], fixture="unconfirmed", fail="BuildID")
        assert publish("preview")["mode"] == "preview"
        receipt = publish("upload", "--confirm", ready["target"], fixture="approved")
        assert int(receipt["buildId"]) == (41 if store == "steam" else 42)
        assert verify() == ready
    assert inventory(package) == original
    assert run(CLI, "release", "prepare", *common, "--package", package) == website
    return {"stores": 2, "playerFiles": len(original), "offline": True, "smoke": 2 if render else 0}


if __name__ == "__main__":
    if not __debug__ or os.name != "nt":
        raise RuntimeError("Run on Windows without -O after building both hosts and the player")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--smoke", action="store_true", help="Render one offscreen frame from each staging area")
    args = parser.parse_args()
    (ROOT / ".work").mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT/".work", prefix="Store тест ") as scratch:
        print(json.dumps(check(Path(scratch), args.smoke)))
