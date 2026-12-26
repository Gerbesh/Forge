"""Use only the portable CLI to sign, serve and verify all four Windows sample games."""
import argparse
import functools
import hashlib
import http.server
import json
import os
from pathlib import Path
import sys
import tempfile
import threading
import zipfile

from delivery_test import Feed, ROOT, inventory, run, smoke

sys.path.insert(0, str(ROOT / "tools"))
import distribution_notices as dn
import sample_sources


def verify(archive, work):
    assert archive.parent == ROOT / "out" and archive.name.startswith("Forge-") and archive.suffix == ".zip"
    with archive.open("rb") as f:
        digest = hashlib.file_digest(f, "sha256").hexdigest()
    assert archive.with_suffix(".zip.sha256").read_text("ascii").split() == [digest, archive.name]
    kit = work / archive.stem
    with zipfile.ZipFile(archive) as z:
        names = z.namelist()
        assert len(set(s.casefold() for s in names)) == len(names)
        for name in names:
            assert name.startswith(archive.stem + "/") and (work / name).resolve().is_relative_to(kit)
        z.extractall(work)
    counts = sample_sources.check(kit)
    host = [kit / "Studio/forge.exe"]
    dn.verify_package(host[0].parent, "forge.exe")
    for key in ("APPDATA", "LOCALAPPDATA", "USERPROFILE", "HOME", "TEMP", "TMP"):
        (work / key).mkdir()
        os.environ[key] = str(work / key)
    os.environ.update(PATH=str(Path(os.environ["SYSTEMROOT"]) / "System32"),
                      DOTNET_ROOT=str(work / "no-sdk"), DOTNET_MULTILEVEL_LOOKUP="0")
    assert run(host, "doctor", cwd=work)["sdk"] is False
    keys = run(host, "release", "keygen", "--output", work / "one-time-keys", cwd=work)
    results = {}
    for name in sample_sources.GAMES:
        game = name.lower()
        player = kit / name
        project = kit / "Studio" if name == "Depot" else kit / "Studio" / game
        dn.verify_package(player, "ForgePlayer.exe")
        ready = run(host, "release", "prepare", "--channel", "beta", "--package", player, cwd=project)
        live = run(host, "publish", "--channel", "beta", cwd=project, signing=keys["privateKeyFile"])
        assert ready["digest"] == live["digest"] and live["game"] == game and not live["uploaded"]
        server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), functools.partial(Feed, directory=live["site"]))
        server.requests, server.fault_path = [], None
        thread = threading.Thread(target=server.serve_forever, daemon=True)
        thread.start()
        receiver = ("--game", game, "--channel", "beta", "--key", keys["publicKey"],
                    "--destination", work / "receiver" / game)
        try:
            url = f"http://127.0.0.1:{server.server_port}/"
            installed = run(host, "update", "install", *receiver, "--source", url, cwd=work)
            cached = run(host, "update", "install", *receiver, "--source", url, cwd=work)
            assert cached["fetchedObjects"] == cached["downloadedBytes"] == 0
            assert len(server.requests) == installed["fetchedObjects"] + 2
        finally:
            server.shutdown()
            thread.join()
            server.server_close()
        status = run(host, "update", "status", *receiver, cwd=work)
        assert status["verified"] and status["digest"] == ready["digest"]
        assert inventory(player) == inventory(Path(status["exe"]).parent)
        smoke(status["exe"], work / f"profile-{game}")
        results[game] = {"files": status["files"], "bytes": installed["downloadedBytes"],
                         "resources": counts[name], "smoke": True}
    return {"archive": archive.name, "sha256": digest, "sdk": False, "games": results}


if __name__ == "__main__":
    if not __debug__ or os.name != "nt":
        raise RuntimeError("Run on Windows without -O")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archive", type=Path, help="Trusted local output of tools/bundle.py")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(dir=ROOT / ".work", prefix="Обновление ") as tmp:
        print(json.dumps(verify(args.archive.resolve(), Path(tmp))))
