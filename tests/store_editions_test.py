"""Exercise edition routing with real bundled players. No store process is started."""
import argparse
import json
import os
from pathlib import Path
import shutil
import sys
import tempfile
import tomllib
from unittest.mock import patch

from delivery_test import ROOT, inventory, run, smoke

sys.path.insert(0, str(ROOT / "tools"))
import editions as ed


def check(kit, work):
    assert kit.parent == ROOT / "out" and kit.name.startswith("Forge-")
    # Keep both the input kit and any existing local edition channels untouched.
    version = tomllib.loads((kit / "Depot/game.toml").read_text())["game"]["version"]
    source = work / ("Forge-" + version)
    for name in ("Depot", "Cleanup", "Line", "Orbit", "Studio/.forge/sessions/comparison"):
        shutil.copytree(kit / name, source / name)
    with patch.object(ed.ch, "CHANNELS", work / "channels"):
        root = Path(ed.prepare(source)["root"])
    catalog = ed.ch.read(root / "editions.json")
    host = [kit / "Studio/forge.exe"]
    checked = {}
    packages = {}
    for kind in ("Demo", "Full", "Playtest", "aurora"):
        meta = ed.verify_package(root, catalog, kind)
        for mount, info in meta["players"].items():
            channel, game = meta["channel"], info["project"]
            player = root / "packages" / kind / "players" / mount
            project = work / game
            config = project / "publishing/stores.json"
            if not config.exists():
                config.parent.mkdir(parents=True)
                shutil.copyfile(kit / game.capitalize() / "game.toml", project / "game.toml")
                config.write_text(json.dumps({"schema": 1, "game": game, "channels": {}}))
            routes = json.loads(config.read_text())
            assert channel not in routes["channels"]
            app = 1000 + 10 * len(packages)
            page = f"forge-local/{game}"
            routes["channels"][channel] = {
                "steam": {"appId": app, "depotId": app + 1},
                "itch": {"project": page, "channel": "windows-" + channel}}
            config.write_text(json.dumps(routes))
            packages[kind, mount] = project, channel, player, info, app, page
    assert len(packages) == 7
    for (kind, mount), (project, channel, player, info, app, page) in packages.items():
        expected = inventory(player)
        for store in ("steam", "itch"):
            opts = ("--store", store, "--channel", channel)
            data = run(host, "release", "prepare", *opts, "--package", player, cwd=project)
            assert data["contract"] == info["contract"] and data["game"] == info["project"]
            assert data["target"] == (f"{app}/{app+1}" if store == "steam" else f"{page}:windows-{channel}")
            content = Path(data["content"])
            actual = inventory(content)
            if store == "itch":
                assert actual.pop(".itch.toml")
            assert actual == expected
            checked[kind, mount, store] = data
            if kind == "aurora":
                smoke(content / "ForgePlayer.exe", work / f"profile-{store}")
    assert len({data["digest"] for data in checked.values()}) == 14
    # Identical demo and full executables still require separate approvals.
    for store in ("steam", "itch"):
        demo = checked["Demo", "Depot", store]
        full = checked["Full", "Depot", store]
        addon = checked["aurora", "DepotAurora", store]
        assert demo["contract"] == full["contract"] != addon["contract"]
        for wrong in (demo, addon):
            run(host, "release", "verify", "--channel", full["channel"], "--store", store,
                "--expect", wrong["digest"], cwd=work / "depot", fail="digest")
        assert run(host, "release", "verify", "--channel", full["channel"], "--store", store,
                   "--expect", full["digest"], cwd=work / "depot") == full
    return {"editionPlayers": len(packages), "storeCopies": len(checked),
            "rejectedCrossChannel": 4, "addonFrames": 2}


if __name__ == "__main__":
    if not __debug__ or os.name != "nt":
        raise RuntimeError("Run on Windows without -O")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("kit", type=Path, help="Trusted output directory of tools/bundle.py")
    args = parser.parse_args()
    (ROOT / ".work").mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT/".work", prefix="Store editions ") as tmp:
        print(json.dumps(check(args.kit.resolve(), Path(tmp))))
