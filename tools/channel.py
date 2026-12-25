"""Local Forge bundle rehearsal. No download, game launch, publication or live profile."""
import argparse
from contextlib import contextmanager
import hashlib
import json
import os
from pathlib import Path, PureWindowsPath
import re
import secrets
import shutil
import stat
import sys
import time

ROOT = Path(__file__).resolve().parents[1]
CHANNELS = ROOT / ".work/channels"
VERSION = re.compile(r"(?:0|[1-9][0-9]{0,8})(?:\.(?:0|[1-9][0-9]{0,8})){2}")
SCHEMA = "forge.local-channel.v1"


def require(ok, message):
    if not ok:
        raise ValueError(message)


def token(value):
    require(isinstance(value, str) and re.fullmatch("[0-9a-f]{16}", value), "Invalid local ID")
    return value


def component(name):
    require(name and name not in (".", "..") and not name.endswith((" ", "."))
            and not re.search(r'[\\/:*?"<>|\x00-\x1f]', name)
            and not PureWindowsPath(name).is_reserved(), f"Unsafe path component: {name!r}")


def directory(path):
    info = path.lstat()
    require(not stat.S_ISLNK(info.st_mode) and not (getattr(info, "st_file_attributes", 0)
            & stat.FILE_ATTRIBUTE_REPARSE_POINT), f"Links are not accepted: {path}")
    if stat.S_ISDIR(info.st_mode):
        return True
    require(stat.S_ISREG(info.st_mode) and info.st_nlink == 1, f"Not a standalone file: {path}")
    return False


def safe_folder(path, create=False):
    """Check each ancestor before descending, including Windows junctions."""
    here = ROOT
    for part in path.relative_to(ROOT).parts:
        component(part)
        here /= part
        if create:
            here.mkdir(exist_ok=True)
        require(directory(here), f"Expected a directory: {here}")
    return path


def files(root):
    require(directory(root), f"Missing directory: {root}")

    def visit(folder):
        seen = set()
        for child in folder.iterdir():
            component(child.name)
            key = child.name.casefold()
            require(key not in seen, f"Case collision: {child}")
            seen.add(key)
            if directory(child):
                yield from visit(child)
            else:
                yield child.relative_to(root).as_posix()
    return sorted(visit(root))


def digest(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest()


def inventory(folder):
    return {name: {"size": (folder/name).stat().st_size, "sha256": digest(folder/name)}
            for name in files(folder)}


def verify(folder, expected):
    require(inventory(folder) == expected, f"File list or SHA-256 mismatch: {folder}")


def canonical(data):
    return json.dumps(data, ensure_ascii=False, sort_keys=True, separators=(",", ":"), allow_nan=False).encode()


def checksum(data):
    return hashlib.sha256(canonical(data)).hexdigest()


def write(path, data):
    with path.open("xb") as stream:
        stream.write(canonical(data))
        stream.flush()
        os.fsync(stream.fileno())


def read(path):
    return json.loads(path.read_bytes())


def fresh(folder):
    dest = folder/secrets.token_hex(8)
    dest.mkdir()
    return dest


def copy_files(source, dest, names):
    # Copy only names from freshly inspected directories. Never extract paths from a package.
    for name in names:
        for part in name.split("/"):
            component(part)
        target = dest/name
        target.parent.mkdir(parents=True, exist_ok=True)
        with (source/name).open("rb") as src, target.open("xb") as out:
            shutil.copyfileobj(src, out, length=1024 * 1024)


def bundle(raw):
    path = Path(raw).absolute()
    require(path.is_relative_to(ROOT/"out") or path.is_relative_to(ROOT/".work"),
            "Bundle must be under out or .work in this Forge checkout")
    require(not path.is_relative_to(CHANNELS), "A channel cannot be a source bundle")
    version = path.name.removeprefix("Forge-")
    require(path.name.startswith("Forge-") and VERSION.fullmatch(version), "Expected Forge-X.Y.Z")
    safe_folder(path)
    entries = inventory(path)
    require({"Studio/forge.exe", "Depot/ForgePlayer.exe"} <= entries.keys(), "Incomplete Forge bundle")
    return path, version, entries


def delta(old, new):
    return {"changed": {k: v for k, v in new.items() if k not in old or old[k] != v},
            "removed": sorted(old.keys() - new.keys()),
            "base": checksum(old), "target": checksum(new)}


def publish(root, version, profile, previous):
    state = {"channel": root.name, "version": version, "profile": profile.name, "previous": previous}
    pending = root/("pending-" + secrets.token_hex(8) + ".json")
    write(pending, {"state": state, "sha256": checksum(state)})
    # Sole commit point. Both trees and the session backup exist before this rename.
    os.replace(pending, root/"current.json")


def prepare(before, after):
    a, first, old = bundle(before)
    b, second, new = bundle(after)
    require(tuple(map(int, first.split("."))) < tuple(map(int, second.split("."))),
            "Expected an increasing release number")
    root = fresh(safe_folder(CHANNELS, create=True))
    for folder in ("catalog", "versions", "delta", "delta/files", "profiles", "backups"):
        (root/folder).mkdir()
    write(root/"lock", 0)
    plan = delta(old, new)
    for version, data in [(first, old), (second, new)]:
        write(root/f"catalog/{version}.json", data)
    write(root/"channel.json", {"schema": SCHEMA, "channel": root.name, "versions": [first, second],
                                "deltaSha256": checksum(plan)})
    write(root/"delta/index.json", plan)
    copy_files(b, root/"delta/files", plan["changed"])
    verify(root/"delta/files", plan["changed"])
    installed = root/"versions"/first
    installed.mkdir()
    copy_files(a, installed, old)
    verify(installed, old)
    profile = fresh(root/"profiles")
    (profile/"sessions").mkdir()
    seed = installed/"Studio/.forge/sessions"
    if seed.is_dir():
        sessions = inventory(seed)
        copy_files(seed, profile/"sessions", sessions)
        verify(profile/"sessions", sessions)
    publish(root, first, profile, None)
    return {"channel": root.name, "root": str(root), "from": first, "to": second,
            "files": len(new), "changed": len(plan["changed"]), "removed": len(plan["removed"]),
            "payloadBytes": sum(f["size"] for f in plan["changed"].values()),
            "targetBytes": sum(f["size"] for f in new.values())}


@contextmanager
def locked(channel):
    root = safe_folder(CHANNELS/token(channel))
    require(not directory(root/"lock"), "Missing channel lock")
    with (root/"lock").open("r+b") as lock:
        if os.name == "nt":
            import msvcrt
            msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
        else:
            import fcntl
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        files(root)  # Reject links anywhere in the sandbox before reading its metadata.
        yield root


def load(root):
    channel = read(root/"channel.json")
    require(channel["schema"] == SCHEMA and channel["channel"] == root.name, "Wrong sandbox")
    first, second = channel["versions"]
    require(VERSION.fullmatch(first) and VERSION.fullmatch(second) and first != second, "Invalid release")
    old, new = (read(root/f"catalog/{v}.json") for v in (first, second))
    plan = delta(old, new)
    require(checksum(plan) == channel["deltaSha256"], "Damaged file registry")
    pointer = read(root/"current.json")
    state = pointer["state"]
    require(pointer["sha256"] == checksum(state) and state["channel"] == root.name, "Damaged pointer")
    active = state["version"]
    require(active in (first, second), "Unknown active version")
    verify(root/"versions"/active, old if active == first else new)
    profile = root/"profiles"/token(state["profile"])/"sessions"
    files(profile)
    return state, profile, first, second, new, plan


def backup(root, profile, version):
    entries = inventory(profile)
    dest = fresh(root/"backups")
    (dest/"sessions").mkdir()
    copy_files(profile, dest/"sessions", entries)
    verify(dest/"sessions", entries)
    write(dest/"index.json", entries)
    return {"version": version, "backup": dest.name, "sha256": checksum(entries)}


def check_backup(root, record):
    src = root/"backups"/token(record["backup"])
    entries = read(src/"index.json")
    require(checksum(entries) == record["sha256"], "Damaged session registry")
    verify(src/"sessions", entries)
    return src, entries


def restore_profile(root, record):
    src, entries = check_backup(root, record)
    profile = fresh(root/"profiles")
    (profile/"sessions").mkdir()
    copy_files(src/"sessions", profile/"sessions", entries)
    verify(profile/"sessions", entries)
    return profile


def install_verified(staged, dest):
    # Windows readers may briefly keep a new directory open without delete sharing.
    # Only retry this rename. Never replace an existing version or advance the pointer on failure.
    for attempt in range(7):
        try:
            staged.rename(dest)
            return
        except PermissionError as error:
            if attempt == 6 or getattr(error, 'winerror', None) not in (5, 32, 33) or dest.exists():
                raise
            time.sleep(.025 * 2**attempt)


def operate(channel, action):
    with locked(channel) as root:
        state, profile, first, second, new, plan = load(root)
        if action == "status":
            if state["previous"] is not None:
                check_backup(root, state["previous"])
            return {**state, "verified": True, "sessions": str(profile),
                    "sessionFiles": len(files(profile)), "bundle": str(root/"versions"/state["version"])}
        if action == "apply":
            require(state["version"] == first, "Update already installed")
            require(read(root/"delta/index.json") == plan, "Damaged delta index")
            payload = root/"delta/files"
            verify(payload, plan["changed"])
            dest = root/"versions"/second
            if not dest.exists():
                staged = fresh(root/"versions")
                copy_files(root/"versions"/first, staged, new.keys() - plan["changed"].keys())
                copy_files(payload, staged, plan["changed"])
                verify(staged, new)
                install_verified(staged, dest)
                verify(dest, new)
            else:
                verify(dest, new)
            saved = backup(root, profile, first)
            publish(root, second, restore_profile(root, saved), saved)
        elif action == "rollback":
            previous = state["previous"]
            require(state["version"] == second and previous and previous["version"] == first,
                    "No previous release")
            verify(root/"versions"/first, read(root/f"catalog/{first}.json"))
            restored = restore_profile(root, previous)
            saved = backup(root, profile, second)
            publish(root, first, restored, saved)
        else:
            raise ValueError("Unknown operation")
        return {"channel": channel, "version": second if action == "apply" else first, "backup": saved}


def rehearse(before, after):
    result = prepare(before, after)
    for action, expected in (("apply", result["to"]), ("rollback", result["from"])):
        operate(result["channel"], action)
        status = operate(result["channel"], "status")
        require(status["version"] == expected, f"Unexpected pointer after {action}")
        result[action] = status
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    modes = parser.add_subparsers(dest="action", required=True)
    for action in ("prepare", "rehearse"):
        child = modes.add_parser(action)
        child.add_argument("before", type=Path)
        child.add_argument("after", type=Path)
    for action in ("apply", "status", "rollback"):
        modes.add_parser(action).add_argument("channel")
    args = parser.parse_args()
    try:
        if args.action in ("prepare", "rehearse"):
            run = prepare if args.action == "prepare" else rehearse
            result = run(args.before, args.after)
        else:
            result = operate(args.channel, args.action)
    except (OSError, ValueError, KeyError, TypeError, AttributeError) as error:
        parser.exit(1, f"channel: {error}\n")
    print(json.dumps(result, indent=2, ensure_ascii=False))


if __name__ == "__main__":
    main()
