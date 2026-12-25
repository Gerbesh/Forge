"""Offline Studio migration checks on disposable project replicas."""
import argparse
import json
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
sys.dont_write_bytecode = True
sys.path.insert(0, str(ROOT / "tools"))
import migrate


def run(*args, error=None, crash=False, diverge=False):
    executable = [sys.executable, "-B", str(ROOT / "tools/migrate.py")]
    if crash or diverge:
        # Inject failures only in this test process. Both engines still run real inputs.
        fault = """
submit = migrate.Studio.run
def changed(self, calls):
    if self.name == "imported":
        for operation, args in calls:
            if operation == "command" and args["action"] == "clear":
                args["action"] = "block"
    return submit(self, calls)
migrate.Studio.run = changed
""" if diverge else """
def interrupt(file, payload):
    with file.open("xb") as stream:
        stream.write(payload[:50])
        stream.flush()
        os.fsync(stream.fileno())
        os._exit(79)
migrate.write_new = interrupt
"""
        executable = [sys.executable, "-B", "-c", """
import os, sys
sys.path.insert(0, "tools")
import migrate
""" + fault + "sys.exit(migrate.main())"]
    result = subprocess.run([*executable, *args], cwd=ROOT, timeout=180, encoding="utf-8",
                            capture_output=True, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    if crash:
        assert result.returncode == 79, result.stderr
        return
    if error:
        assert result.returncode == 1 and error in json.loads(result.stderr)["error"], result.stderr
        return
    assert result.returncode == 0, result.stderr
    return json.loads(result.stdout)


def exercise(work, source, project, cli):
    original = migrate.slot(source, "comparison") / "session.json"
    raw = original.read_bytes()
    old_cli = source / "forge.exe"
    new = work / "destination"
    migrate.project_copy(project or source, new)
    if not project:
        # Exercise contract migration with just the old kit when a new one is unavailable.
        (new / "assets/fixture.txt").write_text("different project contract", encoding="utf-8")
        cli = old_cli

    def install(old=source, name="comparison", to="imported", **kwargs):
        return run("migrate", "--source", old, "--source-cli", old_cli, "--project", new,
                   "--cli", cli, "--session", name, "--to", to, **kwargs)

    dest = migrate.slot(new, "imported")
    install(crash=True)
    assert not dest.exists() and original.read_bytes() == raw
    partial, = (new / ".forge").glob("migration-*/ready/session.json")
    assert partial.stat().st_size == 50
    install(diverge=True, error="hash differs in B at tick 96")
    assert not dest.exists() and original.read_bytes() == raw
    report = install()
    assert report["oldContract"] != report["newContract"]
    assert {name: head["tick"] for name, head in report["branches"].items()} == {"A": 40, "B": 96}
    installed = (dest / "session.json").read_bytes()
    header, tracks = migrate.unpack(installed, "imported")
    assert header["branch"] == report["active"]
    assert any(p["name"] == "carrying" and p["tick"] == 23 for p in tracks["A"]["points"])
    assert migrate.Studio(cli, new, "imported").heads(tracks) == report["branches"]
    install(error="already exists")
    rollback = run("rollback", "--project", new, "--to", "imported")
    assert not dest.exists() and (Path(rollback["archived"]) / "session.json").read_bytes() == installed

    # Two distinct cursors at the same tick, an unconsumed action shared by both branches.
    old = work / "source"
    migrate.project_copy(source, old)
    s = migrate.Studio(old_cli, old, "queue")
    list(s.run([("command", dict(action="dispatch", id="dispatch")),
                ("simulate", dict(ticks=40)), ("snapshot", dict(name="before")),
                ("command", dict(action="clear", id="clear", at=60, expected=41)),
                ("snapshot", dict(name="after")), ("fork", dict(name="B", point="after"))]))
    queued = s.session.read_bytes()
    translated = install(old, "queue", "delayed")
    assert translated["active"] == "B" and translated["branches"]["B"]["revision"] == 42
    s = migrate.Studio(cli, new, "delayed")
    repeated, finished = s.run([("command", dict(action="clear", id="clear", at=60, expected=41)),
                                ("simulate", dict(ticks=76))])
    assert repeated["receipt"]["duplicate"] and repeated["result"]["revision"] == 42
    assert finished["world"]["delivered"] == 1 and finished["tick"] == 116 and finished["branch"] == "B"
    continued = s.session.read_bytes()
    run("rollback", "--project", new, "--to", "delayed", error="has changed")
    assert s.session.read_bytes() == continued
    assert (migrate.slot(old, "queue") / "session.json").read_bytes() == queued

    manifest = new / "game.toml"
    manifest.write_text(manifest.read_text(encoding="utf-8-sig").replace("seed = 42", "seed = 43"), encoding="utf-8")
    install(error="Incompatible game field: seed")
    assert not dest.exists() and original.read_bytes() == raw
    print(json.dumps(dict(ok=True, sourceEngine=report["sourceEngine"], targetEngine=report["targetEngine"],
                          fixtureOnly=not project, branches=report["branches"], delayedDelivery=finished["tick"],
                          crashRecovery=True, rollback=True, incompatibleRejected=True, divergenceRejected=True)))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", type=Path, default=ROOT / "out/Forge-0.3.0/Studio")
    parser.add_argument("--project", type=Path)
    parser.add_argument("--cli", type=Path)
    args = parser.parse_args()
    if bool(args.project) != bool(args.cli):
        parser.error("Pass both --project and --cli to test a specific target build")
    with tempfile.TemporaryDirectory(prefix="forge-migration-test-") as directory:
        exercise(Path(directory), args.source.resolve(), args.project and args.project.resolve(), args.cli and args.cli.resolve())
