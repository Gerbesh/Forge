"""Verify the runtime resources of Forge's four public samples. No game code runs."""
import argparse
import hashlib
import json
from pathlib import Path
import sys
import tomllib

import asset_review
import channel as ch
import editions
import make_line

GAMES = ("Depot", "Cleanup", "Line", "Orbit")
INDEX = "RESOURCE-SOURCES.json"


def tree(folder, *, source=False):
    ch.require(ch.directory(folder), f"Invalid project folder {folder.name}")
    result = {}
    for area in editions.AREAS:
        parent = folder / area
        if parent.exists() or parent.is_symlink():
            for rel in ch.files(parent):
                if source and editions.is_local_report(rel):
                    continue
                result[f"{area}/{rel}"] = ch.digest(parent / rel)
    return result


def compare(expected, folder):
    actual = tree(folder)
    changed = [key for key in sorted(expected.keys() | actual.keys()) if expected.get(key) != actual.get(key)]
    ch.require(not changed, f"Sample content mismatch in {folder.name}: {changed[:5]}")


def game_sources(root, name):
    ch.require(name in GAMES, "Unknown public sample")
    project = name.lower()
    source = ch.ROOT / "samples" / project
    player, studio = root / name, root / "Studio"
    resources = tree(source, source=True)
    compare(resources, player)
    compare(resources, studio if name == "Depot" else studio / project)
    compare(resources, studio / "templates" / project)
    game = tomllib.loads((source / "game.toml").read_text("utf-8-sig"))["game"]
    build = ch.read(player / "build.json")
    ch.require(build["project"] == game["id"] == project and not build["development"]
               and (source / "game.toml").read_bytes() == (player / "game.toml").read_bytes(),
               f"Wrong project: {name}")
    entries = {path: {"sha256": sha} for path, sha in resources.items()}
    for binary in ("Game.dll", "Forge.SDK.dll", "forge_core.dll", "forge_renderer.dll", "forge_modules.dll"):
        entries[binary] = {"sha256": ch.digest(player / binary)}
    ch.require(editions.contract(player, entries) == build["contract"], f"Wrong game contract: {name}")
    generated = {}
    if name == "Depot":
        proof, manifest = asset_review.model_inputs(source, player)
        for rel in asset_review.FILES[:2]:
            ch.require(ch.digest(studio / "templates/depot" / rel) == proof[rel], f"Stale model input: {rel}")
        generated["rack"] = {
            "inputs": {f"samples/depot/{rel}": proof[rel] for rel in asset_review.FILES[:2]},
            "tools": {rel: ch.digest(ch.ROOT / rel) for rel in ("tools/make_rack.py", "tools/assets.py")},
            "outputs": list(asset_review.FILES[2:]), "importer": manifest["version"],
            "reviewStatus": manifest["review_status"],
        }
    if name == "Line":
        path = "worlds/coast.fpg"
        ch.require(hashlib.sha256(make_line.bake()).hexdigest() == resources[path], "Stale coast pages")
        generated["coast"] = {"tools": {"tools/make_line.py": ch.digest(ch.ROOT / "tools/make_line.py")},
                              "outputs": [path]}
    return {"project": project, "version": game["version"], "contract": build["contract"],
            "sourceRoot": f"samples/{project}", "resources": resources, "generated": generated}


def registry(root):
    ch.require(ch.directory(root) and ch.directory(root / "Studio") and ch.directory(root / "Studio/templates"),
               "Expected a sample kit")
    digest = ch.digest(ch.ROOT / "LICENSE")
    for folder in (*GAMES, "Studio"):
        ch.require(ch.digest(root / folder / "notices/Forge-LICENSE.txt") == digest, f"License mismatch: {folder}")
    return {"schema": "forge.sample-sources.v1", "repositoryLicense": {"path": "LICENSE", "sha256": digest},
            "games": {name: game_sources(root, name) for name in GAMES}}


def check(root, create=False):
    ch.safe_folder(root)
    data = registry(root)
    path = root / INDEX
    if create:
        with path.open("x", encoding="utf-8", newline="\n") as out:
            json.dump(data, out, sort_keys=True, indent=2)
            out.write("\n")
    ch.require(not ch.directory(path) and ch.read(path) == data, "Stale sample resource index")
    return {key: len(game["resources"]) for key, game in data["games"].items()}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("kit", type=Path)
    parser.add_argument("--create", action="store_true", help="Write a new index. Never replace an existing one.")
    args = parser.parse_args()
    try:
        folder = args.kit.absolute()
        ch.require(folder.parent in (ch.ROOT / "out", ch.ROOT / ".work")
                   or folder.is_relative_to(ch.ROOT / ".work"), "Expected a local kit under out or .work")
        print(json.dumps(check(folder, args.create)))
    except (OSError, ValueError, KeyError, TypeError) as error:
        sys.exit(f"sample sources: {error}")
