"""Rebuild a Forge Studio session from inputs with a different engine contract."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile
import tomllib
import uuid


ROOT = Path(__file__).resolve().parents[1]
AREAS = ("entities", "worlds", "materials", "assets", "shaders", "localization", "ui", "scenarios", "mods", "animations")


def check(ok, message):
    if not ok:
        raise ValueError(message)


def token(value):
    check(isinstance(value, str) and re.fullmatch(r"[a-zA-Z0-9_][a-zA-Z0-9_-]{0,95}", value),
          "Unsupported session, branch, request or point name")
    return value


def digest(data):
    return hashlib.sha256(data).hexdigest().upper()


def unique(values):
    fields = dict(values)
    check(len(fields) == len(values), "Duplicate JSON property")
    return fields


def unpack(raw, name):
    header = json.loads(raw, object_pairs_hook=unique)
    check(header["name"] == name and digest(header["data"].encode()) == header["hash"], "Invalid session or digest")
    tracks = json.loads(header["data"], object_pairs_hook=unique)["tracks"]
    check("A" in tracks and header["branch"] in tracks, "Missing root or active branch")
    for branch in tracks:
        token(branch)
    return header, tracks


def project_copy(source, destination):
    # Never ask either Studio executable to open the original session or write build products there.
    destination.mkdir()
    files = ("game.toml", "Game.csproj") if (source / "Game.csproj").is_file() else ("game.toml", "Game.dll")
    for filename in files:
        shutil.copyfile(source / filename, destination / filename)
    for area in (*AREAS, "code", "models"):
        if (source / area).is_dir():
            shutil.copytree(source / area, destination / area)
    return tomllib.loads((destination / "game.toml").read_text(encoding="utf-8-sig"))["game"]


def executable(project, given):
    if given:
        return given.resolve(strict=True)
    for path in (project / "forge.exe", project.parent / "forge.exe", ROOT / "out/cli/forge.exe"):
        if path.is_file():
            return path.resolve()
    raise ValueError("Supply the matching Forge Studio executable explicitly")


class Studio:
    def __init__(self, exe, project, name, navigation=None):
        self.exe, self.project, self.name = exe, project, name
        self.navigation=navigation
        self.session = project / ".forge/sessions" / name / "session.json"

    def invoke(self, op, text=""):
        options=["--navigation",self.navigation] if self.navigation else []
        result = subprocess.run([self.exe, op, "--project", self.project, "--session", self.name,*options],
                                cwd=self.project, input=text, capture_output=True, timeout=120,
                                text=True, encoding="utf-8", creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
                                env=dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1"))
        check(result.returncode == 0, f"{op} failed: {(result.stderr or result.stdout)[-500:]}")
        return result.stdout

    def run(self, calls):
        # Bound each batch of full world reports. Studio saves on every command.
        for offset in range(0, len(calls), 96):
            batch = calls[offset:offset + 96]
            messages = [
                dict(jsonrpc="2.0", id=0, method="initialize", params=dict(
                    protocolVersion="2025-11-25", capabilities={}, clientInfo=dict(name="forge-migrate", version="1"))),
                dict(jsonrpc="2.0", method="notifications/initialized", params={}),
            ]
            for index, (operation, args) in enumerate(batch, 1):
                messages.append(dict(jsonrpc="2.0", id=index, method="tools/call",
                                     params=dict(name="forge_" + operation, arguments=args)))
            text = self.invoke("mcp", "".join(json.dumps(message) + "\n" for message in messages))
            replies = [json.loads(line) for line in text.splitlines()]
            check(len(replies) == len(batch) + 1 and "result" in replies[0], "Incomplete Studio responses")
            for index, reply in enumerate(replies[1:], 1):
                operation = batch[index - 1][0]
                check(reply["id"] == index and "result" in reply and not reply["result"].get("isError"),
                      f"Studio rejected {operation} at operation {offset + index}")
                yield reply["result"]["structuredContent"]

    def heads(self, tracks):
        calls = [(op, {"branch": branch}) for branch in tracks for op in ("inspect_world", "replay")]
        replies = self.run(calls)
        heads = {}
        for branch, track in tracks.items():
            live, cold = next(replies), next(replies)
            check(cold["matchesHead"] and live["branch"] == cold["branch"] == branch
                  and live["tick"] == cold["tick"] == track["tick"] and live["hash"] == cold["hash"],
                  f"Cold and restored state differ in {branch}")
            heads[branch] = {key: live[key] for key in ("tick", "hash", "revision", "rejection")}
        return heads

    def rebuild(self, tracks, active):
        takes_cell = {action["id"]: action["takesCell"] for action in json.loads(self.invoke("actions"))}
        # All forks start at the clean origin. Each track in the old journal contains
        # its entire prefix, including inputs issued before the original fork.
        calls = [("fork", dict(name=name, branch="A", point="origin")) for name in tracks if name != "A"]
        for name, track in tracks.items():
            calls.append(("switch", {"name": name}))
            events = []
            for i, row in enumerate(track["log"]):
                value = row["input"]
                action = value["action"]
                check(action in takes_cell and value.get("data") is None, f"Unsupported input in {name}")
                args = dict(action=action, id=token(row["key"]), at=row["at"], expected=row["issued"] + i)
                if takes_cell[action]:
                    args.update(x=value["x"], z=value["z"])
                events.append((row["issued"], i, 1, "command", args))
            for point in track["points"]:
                if point["name"] == "origin" or point["name"].startswith("_checkpoint_"):
                    continue
                events.append((point["tick"], point["cursor"], 0, "snapshot", dict(name=token(point["name"]))))
            tick = 0
            for at, _, _, op, args in sorted(events, key=lambda event: event[:3]):
                check(tick <= at <= track["tick"], f"Invalid event time in {name}")
                if at > tick:
                    calls.append(("simulate", dict(ticks=at - tick)))
                calls.append((op, args))
                tick = at
            if track["tick"] > tick:
                calls.append(("simulate", dict(ticks=track["tick"] - tick)))
        calls.append(("switch", dict(name=active)))
        for _ in self.run(calls):
            pass


def verified(old, new, raw):
    header, tracks = unpack(raw, old.name)
    old.session.parent.mkdir(parents=True)
    old.session.write_bytes(raw)
    before = old.heads(tracks)
    new.rebuild(tracks, header["branch"])
    migrated = new.session.read_bytes()
    result, output = unpack(migrated, new.name)
    check(result["branch"] == header["branch"] and output.keys() == tracks.keys(), "Branch list changed")
    check(header["contract"] != result["contract"], "Both projects already use the same contract")
    after = new.heads(output)
    for name, track in tracks.items():
        for field in ("tick", "hash", "revision", "rejection"):
            check(before[name][field] == after[name][field],
                  f"{field} differs in {name} at tick {track['tick']}: "
                  f"{before[name][field]} != {after[name][field]}")
        check(track["log"] == output[name]["log"], f"Input journal changed in {name}")
        # Automatic checkpoints are cache entries. User bookmarks must retain the
        # exact position in the input stream, even between actions on the same tick.
        def bookmarks(item):
            return [point for point in item["points"] if not point["name"].startswith("_checkpoint_")]
        check(bookmarks(track) == bookmarks(output[name]), f"Named snapshot changed in {name}")
    check(result["world"] == header["world"], "Active world changed")
    return migrated, dict(oldContract=header["contract"], newContract=result["contract"],
                          active=result["branch"], branches=after)


def slot(project, name):
    path = project / ".forge/sessions" / token(name)
    check(path.resolve() == path, "Session folders must not redirect to another location")
    return path


def read_session(folder):
    lock = folder / "writer.lock"
    if lock.exists():
        # Studio keeps this file open with FileShare.None while a writer is running.
        with lock.open("rb"):
            pass
    file = folder / "session.json"
    check(file.resolve() == file and file.is_file(), "Missing or redirected session file")
    return file.read_bytes()


def write_new(file, payload):
    with file.open("xb") as stream:
        stream.write(payload)
        stream.flush()
        os.fsync(stream.fileno())


def migrate(args):
    source, project = args.source.resolve(strict=True), args.project.resolve(strict=True)
    check(source != project and source not in project.parents and project not in source.parents,
          "Use a separate destination project")
    old_folder, final = slot(source, args.session), slot(project, args.to)
    check(not final.exists(), "Destination session already exists. Choose a new --to name")
    raw = read_session(old_folder)
    with tempfile.TemporaryDirectory(prefix="forge-migrate-") as directory:
        work = Path(directory)
        old = Studio(executable(source, args.source_cli), work / "old", args.session)
        new = Studio(executable(project, args.cli), work / "new", args.to)
        before, after = project_copy(source, old.project), project_copy(project, new.project)
        for field in ("entry", "schema", "ticks_per_second", "seed"):
            check(before[field] == after[field], f"Incompatible game field: {field}")
        migrated, evidence = verified(old, new, raw)
        record = dict(format="forge-migration-v1", sourceSession=args.session, destination=args.to,
                      sourceEngine=before["engine"], targetEngine=after["engine"],
                      originalDigest=digest(raw), installedDigest=digest(migrated), **evidence)

    check(read_session(old_folder) == raw, "Source session changed during migration")
    final.parent.mkdir(parents=True, exist_ok=True)
    # Stage beside the sessions directory on the same volume. A crash can leave an
    # unreferenced staging folder but never a partially installed session.
    with tempfile.TemporaryDirectory(dir=final.parent.parent, prefix="migration-") as directory:
        stage = Path(directory) / "ready"
        stage.mkdir()
        write_new(stage / "session.json", migrated)
        write_new(stage / "migration.json", json.dumps(record, indent=2).encode())
        check(not final.exists(), "Destination appeared during migration")
        stage.rename(final)
    return dict(ok=True, installed=str(final), **record)


def rollback(args):
    project = args.project.resolve(strict=True)
    folder = slot(project, args.to)
    marker = json.loads((folder / "migration.json").read_bytes(), object_pairs_hook=unique)
    check(marker["format"] == "forge-migration-v1" and marker["destination"] == args.to,
          "Not a migration created by this tool")
    check(digest(read_session(folder)) == marker["installedDigest"], "Destination has changed. Keeping it intact")
    archive = folder.parent.parent / ("rolled-back-" + uuid.uuid4().hex)
    folder.rename(archive)
    return dict(ok=True, archived=str(archive), destination=args.to)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="operation", required=True)
    install = commands.add_parser("migrate")
    install.add_argument("--source", type=Path, required=True, help="Old project with its original session")
    install.add_argument("--source-cli", type=Path, help="Old Studio forge.exe, if outside its package")
    install.add_argument("--cli", type=Path, help="New Studio forge.exe, if outside its package")
    install.add_argument("--session", default="main")
    for command in (install, commands.add_parser("rollback")):
        command.add_argument("--project", type=Path, required=True)
        command.add_argument("--to", required=True, help="Destination session name")
    args = parser.parse_args(argv)
    try:
        print(json.dumps((migrate if args.operation == "migrate" else rollback)(args)))
    except (ValueError, KeyError, TypeError, AttributeError, OSError, subprocess.SubprocessError) as error:
        print(json.dumps(dict(ok=False, error=str(error))), file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
