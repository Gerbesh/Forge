"""Two real Windows players, signed delivery over loopback, interruption and recovery."""
import argparse
import base64
import collections
import functools
import hashlib
import http.server
import json
import os
from pathlib import Path
import subprocess
import tempfile
import threading

ROOT = Path(__file__).resolve().parents[1]
CLI = [ROOT / "out/cli/forge.exe"]
RUNNER = ["dotnet", ROOT / "out/runner/Forge.Runner.dll"]


def run(host, *args, signing=None, fail=None, cwd=ROOT):
    env = dict(os.environ, FORGE_QA_SILENT="1", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    env.pop("FORGE_SIGNING_KEY_FILE", None)
    if signing:
        env["FORGE_SIGNING_KEY_FILE"] = str(signing)
    result = subprocess.run([*host, *args], cwd=cwd, env=env, capture_output=True, timeout=120,
                            creationflags=subprocess.CREATE_NO_WINDOW)
    try:
        data = json.loads(result.stdout)
    except ValueError:
        raise AssertionError((args, result.stderr[:300], result.stdout[:300]))
    if fail is None:
        assert result.returncode == 0, (args, data)
    else:
        assert result.returncode != 0 and not data["ok"] and fail.lower() in data["error"].lower(), (args, data)
    return data


def inventory(folder):
    return {f.relative_to(folder).as_posix(): hashlib.sha256(f.read_bytes()).hexdigest().upper()
            for f in folder.rglob("*") if f.is_file()}


class Feed(http.server.SimpleHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_GET(self):
        self.server.requests.append(self.path)
        if self.path == self.server.fault_path:
            path = Path(self.directory) / self.path[1:]
            raw = path.read_bytes()
            if self.server.fault == "redirect":
                self.send_response(302)
                self.send_header("Location", "/unexpected")
                self.end_headers()
                return
            self.send_response(200)
            self.send_header("Content-Length", str(len(raw)))
            self.end_headers()
            if self.server.fault == "short":
                self.wfile.write(raw[:len(raw)//2])
            else:
                self.wfile.write(bytes([raw[0] ^ 1]) + raw[1:])
            return
        super().do_GET()


def smoke(path, profile):
    env = dict(os.environ, FORGE_QA_SILENT="1", FORGE_QA_RESOLUTION="1920x1080",
               PATH=str(Path(os.environ["SystemRoot"]) / "System32"), DOTNET_MULTILEVEL_LOOKUP="0")
    for key in ("HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP"):
        (profile / key).mkdir(parents=True, exist_ok=True)
        env[key] = str(profile / key)
    subprocess.run([path, "--smoke"], cwd=profile, env=env, capture_output=True, check=True, timeout=90,
                   creationflags=subprocess.CREATE_NO_WINDOW)


def play_window(info, size, action, locked):
    from contextlib import ExitStack
    from isolated_player import Desktop, require
    with ExitStack() as stack:
        desktop = Desktop(stack, size)
        with desktop.process([info["exe"]]) as (player, log):
            for _ in range(300):
                if desktop.finished(player, 100):
                    raise RuntimeError(desktop.result(player, log))
                window = desktop.window(player)
                if window:
                    break
            assert window and desktop.size(window) == tuple(map(int, size.split("x")))
            locked()
            if action == "dispatch":
                desktop.send(player, window, "D")
            elif action == "advance":
                require(desktop.post(window, 0x100, 32, 1))
                require(desktop.post(window, 0x101, 32, 0xc0000001))
            assert not desktop.finished(player, 1100)
            desktop.send(player, window)
            assert desktop.finished(player, 30000)
            desktop.result(player, log)


def check(work, render, desktop):
    project, install = work / "depot", work / "install"
    run(CLI, "create", project, "--3d")
    args = ("--project", project, "--channel", "beta")
    run(CLI, "release", "keygen", "--output", project / "keys", fail="outside")
    keys = run(RUNNER, "release", "keygen", "--output", work / "keys")
    wrong = run(CLI, "release", "keygen", "--output", work / "other")
    run(CLI, "release", "keygen", "--output", work / "keys", fail="new")
    secret = keys["privateKeyFile"]
    def build(mode="--release"):
        return Path(run(CLI, "build", "windows", mode, "--project", project)["exe"]).parent
    def prepare(folder, **kw):
        return run(RUNNER, "release", "prepare", "--package", folder, *args, **kw)
    def publish(**kw):
        return run(CLI, "publish", *args, signing=secret, **kw)
    def client(action, *extra, key=keys["publicKey"], game="depot", channel="beta", host=RUNNER, **kw):
        return run(host, "update", action, "--destination", install, "--game", game,
                   "--channel", channel, "--key", key, *extra, **kw)
    def verify(info, package):
        assert info["verified"] and inventory(Path(info["exe"]).parent) == inventory(package)
        if render:
            smoke(info["exe"], work / "profile")
    old = build()
    prepare(build("--dev"), fail="release")
    ready = prepare(old)
    assert not ready["published"] and not (project / ".forge/delivery/beta/site").exists()
    run(CLI, "publish", *args, fail="FORGE_SIGNING_KEY_FILE")
    run(CLI, "publish", *args, "--expect", "0"*64, signing=secret, fail="changed")
    run(CLI, "publish", *args, "--live", signing=secret, fail="Unexpected")
    run(CLI, "publish", "--channel", "beta", "--expect", ready["digest"], signing=secret, cwd=project)
    v1 = publish()
    assert not v1["uploaded"] and v1["addedObjects"] == 0 and v1["keyId"] == keys["keyId"]
    site = Path(v1["site"])
    index = site / "release.json"
    first = index.read_bytes()
    assert {p.name for p in site.iterdir()} == {"objects", "release.json"}
    assert all(f.name == hashlib.sha256(f.read_bytes()).hexdigest().upper() for f in (site / "objects").iterdir())
    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), functools.partial(Feed, directory=str(site)))
    server.requests, server.fault_path, server.fault = [], None, None
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    try:
        url = f"http://127.0.0.1:{server.server_port}/"
        def fetch(migrate=False, **kw):
            migration = ["--migrate-saves", "player"] if migrate else []
            return client("install", "--source", url, *migration, **kw)
        client("install", "--source", "http://example.invalid/", fail="HTTPS")
        fetch(key=wrong["publicKey"], fail="signature")
        fetch(game="other", fail="mismatch")
        fetch(channel="stable", fail="mismatch")
        assert not (install / "identity.json").exists() and not (install / "current.json").exists()
        assert all(path == "/release.json" for path in server.requests)
        installed = fetch()
        verify(installed, old)
        assert installed["digest"] == v1["digest"] and fetch(host=CLI)["downloadedBytes"] == 0
        pointer = install / "current.json"
        original = pointer.read_bytes()
        client("status", key=wrong["publicKey"], fail="identity")
        client("rollback", fail="previous")
        if desktop:
            play_window(installed, "1920x1080", "dispatch", lambda: client("status", fail=""))
            recorded = json.loads(Path(installed["session"]).read_bytes())
            assert "dispatch" in recorded["data"] and recorded["contract"] == installed["contract"]
            play_window(installed, "1920x1080", "reopen", lambda: client("status", fail=""))
            assert json.loads(Path(installed["session"]).read_bytes()) == recorded
        # Import a real compatible play recording. The courier is carrying a
        # parcel on one branch and has a future command on the other.
        def play(*commands):
            return run(CLI, *commands, "--project", project, "--session", "play")
        play("command", "dispatch", "--id", "opening")
        play("simulate", "--ticks", "23")
        play("snapshot", "carrying")
        play("simulate", "--ticks", "17")
        play("fork", "B", "--point", "carrying")
        play("command", "clear", "--at", "32", "--id", "scheduled")
        play("simulate", "--ticks", "3")
        old_session = Path(installed["session"])
        recording = (project / ".forge/sessions/play/session.json").read_bytes()
        assert json.loads(recording)["contract"] == installed["contract"]
        old_session.write_bytes(recording)
        assert client("status")["hasSession"]
        # A same-version repack, an altered package after preparation, and a
        # publisher key change must never displace a published channel head.
        msg = project / "localization/en.json"
        msg.write_bytes(msg.read_bytes().replace(b"Depot 07", b"Depot Beta"))
        prepare(build())
        publish(fail="replace")
        manifest = project / "game.toml"
        manifest.write_bytes(manifest.read_bytes().replace(b'version = "0.4.0"', b'version = "0.4.1"'))
        new = build()
        ready = prepare(new)
        module = new / "ForgePlayer.dll"
        saved = module.read_bytes()
        module.write_bytes(saved + b"changed")
        publish(fail="changed")
        module.write_bytes(saved)
        run(CLI, "publish", *args, signing=wrong["privateKeyFile"], fail="signature")
        assert index.read_bytes() == first
        v2 = publish()
        second = index.read_bytes()
        assert v2["version"] == "0.4.1" and v2["digest"] == ready["digest"] and first != second
        sig = json.loads(second)
        sig["signature"] = base64.b64encode(bytes(64)).decode()
        index.write_text(json.dumps(sig), encoding="utf-8")
        fetch(fail="signature")
        index.write_bytes(second)
        previous = set(inventory(old).values())
        expected = {p["sha256"]: p["size"] for p in json.loads(base64.b64decode(sig["manifest"]))["files"]
                    if p["sha256"] not in previous}
        assert v2["addedBytes"] == sum(expected.values()) and len(expected) >= 3
        server.requests.clear()
        server.fault_path = "/objects/" + list(expected)[-1]
        for mode, error in (("short", ""), ("corrupt", "checksum"), ("redirect", "302")):
            server.fault = mode
            fetch(fail=error)
            assert pointer.read_bytes() == original and client("status")["version"] == "0.4.0"
            assert not list(install.rglob("*.part")) and "/unexpected" not in server.requests
        server.fault_path = None
        fetch(fail="--migrate-saves")
        assert pointer.read_bytes() == original and old_session.read_bytes() == recording
        old_session.write_bytes(b"corrupt")
        fetch(migrate=True, fail="current player rejected")
        assert pointer.read_bytes() == original
        old_session.write_bytes(recording)
        updated = fetch(host=CLI, migrate=True)
        assert updated["fetchedObjects"] == 0 and updated["previous"] == v1["digest"]
        assert Path(updated["session"]) != old_session and old_session.read_bytes() == recording
        migrated = json.loads(Path(updated["session"]).read_bytes())
        assert migrated["contract"] == updated["contract"] != installed["contract"]
        for field in ("data", "world", "branch", "name", "settings"):
            assert migrated[field] == json.loads(recording)[field], field
        verify(updated, new)
        counts = collections.Counter(p.removeprefix("/objects/") for p in server.requests if p.startswith("/objects/"))
        assert set(counts) == set(expected) and list(counts.values()) == [1]*(len(expected)-1) + [4], counts
        if desktop:
            play_window(updated, "2560x1440", "advance", lambda: client("rollback", fail=""))
            played = json.loads(Path(updated["session"]).read_bytes())
            assert played["world"] != migrated["world"] and old_session.read_bytes() == recording
            play_window(updated, "2560x1440", "reopen", lambda: client("status", fail=""))
            assert json.loads(Path(updated["session"]).read_bytes()) == played
        frozen = pointer.read_bytes()
        # The next release is intentionally incompatible with the play recording.
        # It must never become active, even though its signature and files match.
        manifest.write_bytes(manifest.read_bytes().replace(b'0.4.1', b'0.4.2').replace(b'seed = 42', b'seed = 43'))
        prepare(build())
        publish()
        fetch(migrate=True, fail="new player rejected")
        assert pointer.read_bytes() == frozen and old_session.read_bytes() == recording
        index.write_bytes(first)
        fetch(fail="older")
        assert client("status")["digest"] == v2["digest"]
        # A bad backup cannot be activated. A broken active copy can still roll back.
        old_session.write_bytes(b"damaged")
        client("rollback", fail="backup session")
        assert pointer.read_bytes() == frozen
        old_session.write_bytes(recording)
        oldfile = Path(installed["exe"]).parent / "game.toml"
        saved = oldfile.read_bytes()
        oldfile.write_bytes(b"damaged")
        client("rollback", fail="")
        assert client("status")["digest"] == v2["digest"]
        oldfile.write_bytes(saved)
        (Path(updated["exe"]).parent / "game.toml").write_bytes(b"damaged")
        client("status", fail="")
        restored = client("rollback", host=CLI)
        verify(restored, old)
        assert restored["digest"] == installed["digest"] and restored["previous"] is None
        assert Path(restored["session"]) == old_session and old_session.read_bytes() == recording
        fetch(fail="older")
        return {"old": v1["version"], "new": v2["version"], "restored": restored["version"],
                "files": installed["files"], "fullBytes": updated["installedBytes"],
                "deltaBytes": sum(expected.values()), "deltaObjects": len(expected),
                "resumedObjects": sum(count > 1 for count in counts.values()), "smoke": 3 if render else 0,
                "restoredSession": hashlib.sha256(recording).hexdigest(), "incompatibleRejected": True,
                "isolatedLaunches": 4 if desktop else 0}
    finally:
        server.shutdown()
        thread.join()
        server.server_close()


if __name__ == "__main__":
    if not __debug__ or os.name != "nt":
        raise RuntimeError("Run on Windows without -O after building both hosts and the player")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--smoke", action="store_true", help="Render one offscreen frame from each installed version")
    parser.add_argument("--desktop", action="store_true", help="Test saving and reopening on private Windows desktops")
    options = parser.parse_args()
    (ROOT / ".work").mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT/".work", prefix="Beta тест ") as scratch:
        print(json.dumps(check(Path(scratch), options.smoke, options.desktop)))
