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


def verify(archive, work, stores=False, butler=None):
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
        staged = {}
        if stores:
            from store_test import destinations, verify_files
            destinations(project, game)
            original = inventory(player)
            for store in ("steam", "itch"):
                opts = ("--store", store, "--channel", "beta")
                data = run(host, "release", "prepare", *opts, "--package", player, cwd=project)
                assert data["digest"] != ready["digest"]
                assert run(host, "release", "verify", *opts, "--expect", data["digest"], cwd=project) == data
                verify_files(data, original)
                staged[store] = data["files"]
                if butler and store == "itch":
                    preview = run(host, "publish", *opts, "--expect", data["digest"], "--mode", "preview",
                                  "--tool", butler, cwd=project)
                    assert preview["receipt"] == {"mode": "preview", "validated": True, "dryRun": True, "buildId": 0}
                    staged["dryRun"] = True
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
        if staged:
            results[game]["stores"] = staged
    return {"archive": archive.name, "sha256": digest, "sdk": False, "games": results}


if __name__ == "__main__":
    if not __debug__ or os.name != "nt":
        raise RuntimeError("Run on Windows without -O")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("archive", type=Path, help="Trusted local output of tools/bundle.py")
    parser.add_argument("--stores", action="store_true", help="Stage and verify both store formats offline")
    parser.add_argument("--butler", type=Path, help="Also validate and dry-run using a trusted local butler executable")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory(dir=ROOT / ".work", prefix="Обновление ") as tmp:
        print(json.dumps(verify(args.archive.resolve(), Path(tmp), args.stores or args.butler is not None,
                                args.butler.resolve(strict=True) if args.butler else None)))
