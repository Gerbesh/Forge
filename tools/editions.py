"""Assemble local Forge player editions and test profile transitions. No publishing."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import struct
import subprocess
import sys
import tempfile
import tomllib

if __package__:
    from . import channel as ch, distribution_notices
else:
    import channel as ch, distribution_notices

ROOT = ch.ROOT
CONFIG = ROOT/"samples/editions"
PLATFORM = "windows-x64"
MODULES = {"player": "ForgePlayer.exe", "dotnet": "coreclr.dll",
           "core": "forge_core.dll", "wgpu": "forge_renderer.dll"}
AREAS = ("entities", "worlds", "materials", "assets", "shaders", "localization", "ui", "scenarios", "mods", "animations")
SCHEMA = "forge.editions.v1"
require = ch.require


def configuration(platform, modules):
    ch.safe_folder(CONFIG)
    ch.files(CONFIG)
    product = ch.read(CONFIG/"product.json")
    addon = ch.read(CONFIG/"aurora.json")
    require(product["schema"] == addon["schema"] == 1, "Unsupported edition schema")
    require(platform == product["platform"] == PLATFORM, f"Unsupported platform {platform}, expected {PLATFORM}")
    for name in [*product["modules"], *modules]:
        require(name in MODULES or name == "modules", f"Unsupported module {name} on {platform}")
    require(product["optionalModules"] == ["modules"], "Unknown optional module")
    require(set(product["modules"]) == MODULES.keys(), "Incomplete player module set")
    require(product["dlc"] == [addon["id"]] == ["aurora"] and addon["edition"] == "Full"
            and addon["game"] == "Depot" and addon["mount"] == "DepotAurora"
            and ch.VERSION.fullmatch(addon["version"]), "Unsupported DLC mapping")
    require(len(addon["light"]) == 8 and all(type(x) in (float, int) and 0 <= x <= 16 for x in addon["light"])
            and re.fullmatch("#[0-9a-fA-F]{6}", addon["accent"]), "Invalid DLC lighting or accent")
    for language in ("ru", "en"):
        labels = addon["labels"][language]
        require(labels.keys() == {"title", "aurora"} and all(isinstance(s, str) and s.strip()
                for s in labels.values()), f"Invalid {language} labels")
    editions = product["editions"]
    require(editions.keys() == {"Demo", "Full", "Playtest"} and
            product["upgrade"] == ["Demo", "Full", "Full+aurora"], "Invalid edition policy")
    for name, spec in editions.items():
        games = spec["games"] + spec["optional"]
        require(spec["games"] and len(set(games)) == len(games) and set(games) <= {"Depot", "Cleanup", "Orbit", "Line"},
                f"Invalid player list for {name}")
    require(editions["Demo"]["games"] == ["Depot"] and not editions["Demo"]["optional"]
            and {"Depot", "Cleanup"} <= set(editions["Full"]["games"]), "Invalid demo or full content")
    return product, addon


def pe64(path):
    with path.open("rb") as stream:
        require(stream.read(2) == b"MZ", f"Missing Windows binary {path.name}")
        stream.seek(60)
        offset, = struct.unpack("<I", stream.read(4))
        stream.seek(offset)
        require(stream.read(6) == b"PE\x00\x00\x64\x86", f"Expected x64 module {path.name}")


def contract(folder, entries):
    """Match Project.cs on Windows, including ordinal file order and backslashes."""
    text = (folder/"game.toml").read_bytes().decode("utf-8-sig")
    libraries = ["Game.dll", "Forge.SDK.dll", "forge_core.dll", "forge_renderer.dll"]
    if "forge_modules.dll" in entries:
        libraries.append("forge_modules.dll")
    for name in libraries:
        text += entries[name]["sha256"].upper()
    for area in AREAS:
        names = [name for name in entries if name.startswith(area + "/")]
        for name in sorted(names, key=lambda n: n.replace("/", "\\").encode("utf-16-be")):
            text += name.replace("/", "\\") + entries[name]["sha256"].upper()
    return hashlib.sha256(text.encode()).hexdigest().upper()


def inspect_game(folder, project):
    entries = ch.inventory(folder)
    for name in entries:
        low = name.lower()
        require(not set(low.split("/")) & {"studio", ".forge", "templates", "code", "replays"}
                and not low.endswith((".cmd", ".ps1", ".bat", ".pdb", ".cs", ".csproj", ".py",
                                      ".dmp", ".dmp.part", ".crash.json"))
                and not (".crash.json." in low and low.endswith(".tmp"))
                and Path(low).name not in {"forge.dll", "forge.deps.json", "forge.runtimeconfig.json"}
                and (not low.endswith(".exe") or name in {"ForgePlayer.exe", "createdump.exe"}),
                f"Development or unexpected executable in player: {name}")
    for module, name in MODULES.items():
        require(name in entries, f"Missing {module} on {PLATFORM}")
        pe64(folder/name)
    if "forge_modules.dll" in entries:
        pe64(folder/"forge_modules.dll")
    deps = ch.read(folder/"ForgePlayer.deps.json")
    require(deps["runtimeTarget"]["name"].endswith("/win-x64") and "ForgePlayer.dll" in entries
            and "ForgePlayer.runtimeconfig.json" in entries, "Invalid managed player runtime")
    meta = ch.read(folder/"build.json")
    game = tomllib.loads((folder/"game.toml").read_text("utf-8-sig"))["game"]
    require(meta["development"] is False and meta["exe"] == "ForgePlayer.exe" and
            meta["project"] == game["id"] == project and meta["files"] == len(entries),
            f"Development build or incomplete package: {folder.name}")
    require(meta["contract"] == contract(folder, entries), f"Invalid content contract for {project}")
    require(ch.VERSION.fullmatch(game["version"]) and ch.VERSION.fullmatch(game["engine"]), "Invalid game version")
    licenses = sorted(p for p in entries if p.startswith("notices/"))
    distribution_notices.verify_package(folder, "ForgePlayer.exe")
    return {"project": project, "gameVersion": game["version"], "engine": game["engine"],
            "contract": meta["contract"], "licenses": licenses, "files": entries}


def preflight(source, platform=PLATFORM, modules=()):
    product, addon = configuration(platform, modules)
    source = Path(source).absolute()
    require(source.is_relative_to(ROOT/"out") or source.is_relative_to(ROOT/".work"), "Expected local bundle")
    require(not source.is_relative_to(ch.CHANNELS), "A staging area cannot be a source bundle")
    version = source.name.removeprefix("Forge-")
    require(source.name.startswith("Forge-") and ch.VERSION.fullmatch(version), "Expected Forge-X.Y.Z")
    ch.safe_folder(source)
    sets = {key: spec["games"] + [g for g in spec["optional"] if os.path.lexists(source/g)]
            for key, spec in product["editions"].items()}
    games = {name: inspect_game(source/name, name.lower()) for name in sorted(set(sum(sets.values(), [])))}
    optional = ["forge_modules.dll" in game["files"] for game in games.values()]
    if any(optional) or "modules" in modules or tuple(map(int, version.split("."))) >= (0, 3, 0):
        require(all(optional), "Missing modules runtime for Windows x64")
        product["modules"].append("modules")
    result = {"source": str(source), "version": version, "platform": platform, "modules": product["modules"],
              "editions": sets, "dlc": addon["id"], "development": False}
    return result, product, addon, games


def install_dlc(src, payload, addon, base):
    mount = payload/addon["mount"]
    mount.mkdir()
    overlay = ["ui/order.json", "materials/lighting.json", "localization/en.json", "localization/ru.json"]
    ch.copy_files(src, mount, base["files"].keys() - set(overlay) - {"build.json"})
    for name in overlay:
        data = ch.read(src/name)
        if name.startswith("ui/"):
            data.update(light=addon["id"], accent=addon["accent"])
        elif name.startswith("materials/"):
            require(addon["id"] not in data, "DLC light already present")
            data[addon["id"]] = addon["light"]
        else:
            data.update(addon["labels"][Path(name).stem])
        (mount/name).parent.mkdir(exist_ok=True)
        ch.write(mount/name, data)
    meta = ch.read(src/"build.json")
    meta["contract"] = contract(mount, ch.inventory(mount))
    ch.write(mount/"build.json", meta)
    return inspect_game(mount, base["project"])


def validate_record(path, expected):
    recording = ch.read(path)
    require(recording["contract"] == expected and recording["name"] == path.parent.name
            and hashlib.sha256(recording["data"].encode()).hexdigest().upper() == recording["hash"],
            f"Damaged or incompatible recording: {path.name}")
    json.loads(recording["data"])


def prepare(source, platform=PLATFORM, modules=()):
    info, product, addon, games = preflight(source, platform, modules)
    source = Path(info["source"])
    root = ch.fresh(ch.safe_folder(ch.CHANNELS, create=True))
    for directory in ("packages", "profiles", "backups"):
        (root/directory).mkdir()
    ch.write(root/"lock", 0)
    manifests = {}
    for kind, members in {**info["editions"], addon["id"]: []}.items():
        package = root/"packages"/kind
        payload = package/"players"
        payload.mkdir(parents=True)
        if members:
            built = {name: games[name] for name in members}
            for name, game in built.items():
                ch.copy_files(source/name, payload/name, game["files"])
                ch.verify(payload/name, game["files"])
            channel = product["editions"][kind]["channel"]
        else:
            base = addon["game"]
            built = {addon["mount"]: install_dlc(source/base, payload, addon, games[base])}
            channel = "dlc"
        manifest = {"schema": SCHEMA, "product": product["id"], "version": info["version"],
                    "platform": platform, "modules": product["modules"], "kind": kind, "channel": channel,
                    "development": False, "players": built}
        if not members:
            manifest.update(requires=addon["edition"], dlcVersion=addon["version"],
                            baseContract=games[addon["game"]]["contract"])
        ch.write(package/"manifest.json", manifest)
        manifests[kind] = ch.digest(package/"manifest.json")
    catalog = {"schema": SCHEMA, "channel": root.name, "version": info["version"],
               "manifests": manifests, "upgrade": product["upgrade"]}
    ch.write(root/"editions.json", catalog)
    profile = ch.fresh(root/"profiles")
    sessions = profile/"sessions"
    sessions.mkdir()
    # Only the bundled, synthetic comparison. No Studio files go into a player package.
    example = source/"Studio/.forge/sessions/comparison"
    ch.safe_folder(example)
    require("session.json" in ch.files(example), "Missing example recording")
    ch.copy_files(example, sessions/"Depot/comparison", ["session.json"])
    validate_record(sessions/"Depot/comparison/session.json", games["Depot"]["contract"])
    ch.publish(root, "Demo", profile, {"catalog": ch.checksum(catalog), "stack": [], "retired": []})
    return {**info, "channel": root.name, "root": str(root), "manifests": manifests}


def verify_package(root, catalog, kind):
    require(kind in ("Demo", "Full", "Playtest", "aurora"), "Unknown package")
    folder = root/"packages"/kind
    require(ch.digest(folder/"manifest.json") == catalog["manifests"][kind], f"Damaged manifest: {kind}")
    meta = ch.read(folder/"manifest.json")
    require(meta["schema"] == SCHEMA and meta["kind"] == kind and meta["version"] == catalog["version"]
            and meta["development"] is False, "Unexpected package identity")
    expected = {"manifest.json"}
    for mount, game in meta["players"].items():
        ch.component(mount)
        expected.update(f"players/{mount}/{f}" for f in game["files"])
        ch.verify(folder/"players"/mount, game["files"])
    require(set(ch.files(folder)) == expected, f"Unexpected content in {kind}")
    return meta


def check_state(root, catalog, variant, profile):
    require(variant in catalog["upgrade"], "Unknown upgrade step")
    base, *addons = variant.split("+")
    edition = verify_package(root, catalog, base)
    depot = edition["players"]["Depot"]["contract"]
    for key in addons:
        addon = verify_package(root, catalog, key)
        require(addon["requires"] == base and addon["baseContract"] == depot, "DLC does not match Full")
    names = ch.files(profile)
    require("Depot/comparison/session.json" in names, "Missing comparison recording")
    for name in names:
        if name.startswith("Depot/") and name.endswith("/session.json"):
            validate_record(profile/name, depot)


def operate(channel, action="status"):
    with ch.locked(channel) as root:
        catalog = ch.read(root/"editions.json")
        pointer = ch.read(root/"current.json")
        state = pointer["state"]
        history = state["previous"]
        require(ch.checksum(state) == pointer["sha256"]
                and catalog["schema"] == SCHEMA and state["channel"] == catalog["channel"] == channel
                and history["catalog"] == ch.checksum(catalog), "Damaged edition pointer or registry")
        variant = state["version"]
        current = root/"profiles"/ch.token(state["profile"])/"sessions"
        check_state(root, catalog, variant, current)
        if action == "status":
            return {"channel": channel, "version": catalog["version"], "edition": variant,
                    "sessions": str(current), "records": ch.inventory(current), "verified": True,
                    "rollbackDepth": len(history["stack"]), "retired": history["retired"]}
        order = catalog["upgrade"]
        if action == "rollback":
            require(history["stack"], "No previous edition")
            saved = history["stack"].pop()
            target = saved["version"]
            require(order.index(target) + 1 == order.index(variant), "Unexpected rollback target")
            replacement = ch.restore_profile(root, saved)
            check_state(root, catalog, target, replacement/"sessions")
            history["retired"].append(ch.backup(root, current, variant))
        else:
            require(action in order and order.index(action) == order.index(variant) + 1, "Invalid upgrade")
            target = action
            saved = ch.backup(root, current, variant)
            replacement = ch.restore_profile(root, saved)
            check_state(root, catalog, target, replacement/"sessions")
            history["stack"].append(saved)
        ch.publish(root, target, replacement, history)
        return {"channel": channel, "edition": target, "previous": variant, "verified": True}


def run_offscreen(root, command):
    require(os.name == "nt", "Player smoke requires Windows")
    profile = ch.fresh(root/"profiles")
    env = {k: v for k, v in os.environ.items() if not k.startswith(("FORGE_", "DOTNET_", "CORECLR_"))}
    for key in ("APPDATA", "LOCALAPPDATA", "USERPROFILE", "HOME", "TEMP", "TMP"):
        (profile/key).mkdir()
        env[key] = str(profile/key)
    env.update(FORGE_QA_SILENT="1", FORGE_QA_RESOLUTION="1920x1080",
               DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_MULTILEVEL_LOOKUP="0",
               PATH=str(Path(env["SYSTEMROOT"])/"System32"))
    proc = subprocess.run(command, cwd=profile, env=env,
                          capture_output=True, timeout=90, creationflags=subprocess.CREATE_NO_WINDOW)
    require(proc.returncode == 0, f"Offline check failed: {proc.stderr[-400:]!r}")
    return proc.stdout


def replay(source, root, status):
    # Keep the verification CLI out of all packages and away from the original profile.
    with tempfile.TemporaryDirectory(dir=root, prefix="replay-") as temp:
        cli, project = Path(temp)/"sdk", Path(temp)/"player"
        studio = source/"Studio"
        runtime = [p for p in ch.files(studio) if "/" not in p and
                   (p.endswith(".dll") or p in ("forge.exe", "forge.deps.json", "forge.runtimeconfig.json"))]
        ch.copy_files(studio, cli, runtime)
        edition = status["edition"].split("+")[0]
        player = root/"packages"/edition/"players/Depot"
        files = [p for p in ch.files(player) if p in ("Game.dll", "game.toml") or p.split("/")[0] in AREAS]
        ch.copy_files(player, project, files)
        session = Path(status["sessions"])/"Depot/comparison"
        ch.copy_files(session, project/".forge/sessions/comparison", ["session.json"])
        response = run_offscreen(root, [cli/"forge.exe", "replay", "--project", project,
                                        "--session", "comparison"])
        data = json.loads(response)
        require(data["matchesHead"] and data["hash"] == ch.read(session/"session.json")["world"],
                "Restored Depot world diverged from the recording")
        return data["hash"]


def rehearse(source, platform=PLATFORM, modules=(), smoke=False):
    if smoke:
        require(Path(source).absolute().parent == ROOT/"out", "Use a trusted local out bundle for --smoke")
    info = prepare(source, platform, modules)
    channel = info["channel"]
    info["smoke"] = []
    with ch.locked(channel) as root:
        catalog = ch.read(root/"editions.json")
        for kind in catalog["manifests"]:
            meta = verify_package(root, catalog, kind)
            if smoke:
                for mount in meta["players"]:
                    run_offscreen(root, [root/"packages"/kind/"players"/mount/"ForgePlayer.exe", "--smoke"])
                    info["smoke"].append(f"{kind}/{mount}")
                verify_package(root, catalog, kind)
    first = operate(channel)
    if smoke:
        info["sessionReplay"] = replay(Path(info["source"]), root, first)
    info["sequence"] = [first["edition"]]
    for action in ("Full", "Full+aurora", "rollback", "rollback"):
        operate(channel, action)
        status = operate(channel)
        info["sequence"].append(status["edition"])
        require(first["records"] == status["records"], "A recording changed during transition")
        if smoke:
            require(replay(Path(info["source"]), root, status) == info["sessionReplay"], "Session mismatch")
    info["recordings"] = first["records"]
    info["rollbackVerified"] = status["edition"] == "Demo" and not status["rollbackDepth"]
    require(info["rollbackVerified"], "Incomplete rollback")
    return info


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    modes = parser.add_subparsers(dest="action", required=True)
    for action in ("preflight", "prepare", "rehearse"):
        p = modes.add_parser(action)
        p.add_argument("source", type=Path)
        p.add_argument("--platform", default=PLATFORM)
        p.add_argument("--module", action="append", default=[])
        if action == "rehearse":
            p.add_argument("--smoke", action="store_true")
    for action in ("status", "upgrade", "rollback"):
        p = modes.add_parser(action)
        p.add_argument("channel")
        if action == "upgrade":
            p.add_argument("target", choices=("Full", "Full+aurora"))
    args = parser.parse_args()
    try:
        if args.action == "preflight":
            result = preflight(args.source, args.platform, args.module)[0]
        elif args.action == "prepare":
            result = prepare(args.source, args.platform, args.module)
        elif args.action == "rehearse":
            result = rehearse(args.source, args.platform, args.module, args.smoke)
        else:
            result = operate(args.channel, getattr(args, "target", args.action))
    except (OSError, ValueError, KeyError, TypeError, AttributeError, struct.error,
            subprocess.SubprocessError) as error:
        parser.exit(1, f"editions: {error}\n")
    print(json.dumps(result, indent=2, ensure_ascii=False))


if __name__ == "__main__":
    main()
