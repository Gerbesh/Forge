"""Exercise opt-in reports with an intentionally broken, disposable Windows game."""
import argparse
from contextlib import ExitStack
import hashlib
import json
import os
from pathlib import Path
import struct
import subprocess
import tempfile
import time

from crash_replay import SECRET, inject
from delivery_test import CLI, ROOT, RUNNER, run


def fail_once(exe, work, *flags, render=False, code=1):
    env = {k: os.environ[k] for k in ("SystemRoot", "windir", "SystemDrive", "ComSpec")}
    env.update(FORGE_QA_SILENT="1", FORGE_QA_RESOLUTION="1920x1080",
               PATH=env["SystemRoot"] + "/System32", TEMP=str(work), TMP=str(work),
               LOCALAPPDATA=str(work), USERPROFILE=str(work), APPDATA=str(work), HOME=str(work))
    cmd = [exe, "--smoke", *([] if render else ["--headless"]), *flags]
    result = subprocess.run(cmd, cwd=work, env=env, creationflags=subprocess.CREATE_NO_WINDOW,
                            capture_output=True, timeout=90)
    assert result.returncode == code and not (work / "forge-player-error.log").exists()


def dump_check(dump):
    # Check only the directory and stream sizes. Never read or print memory contents.
    with dump.open("rb") as f:
        magic, _, count, offset = struct.unpack("<4sIII", f.read(16))
        assert magic == b"MDMP" and 0 < count <= 64
        f.seek(offset)
        sizes = {}
        for _ in range(count):
            kind, length, start = struct.unpack("<III", f.read(12))
            assert start + length <= dump.stat().st_size
            sizes[kind] = length
    assert sizes[3] > 4 and sizes[4] > 4 and sizes[7] > 0 and 9 not in sizes


def live(exe, folder, size, key):
    from isolated_player import Desktop
    folder.mkdir()
    with ExitStack() as stack:
        desktop = Desktop(stack, size)
        with desktop.process([exe, "--diagnostics", folder, "--inputs"]) as (player, log):
            deadline = time.monotonic() + 50
            while not desktop.finished(player, 100):
                if hwnd := desktop.window(player):
                    break
                assert time.monotonic() < deadline
            else:
                raise RuntimeError(desktop.result(player, log))
            assert desktop.size(hwnd) == tuple(map(int, size.split("x")))
            desktop.send(player, hwnd, key)
            while not list(folder.glob("*.crash.json")):
                assert not desktop.finished(player, 100) and time.monotonic() < deadline
            desktop.send(player, hwnd)
            assert desktop.finished(player, 30000)
            desktop.result(player, log)
    path, = folder.iterdir()
    return path


def check(work, desktop, references):
    project, reports = work / "depot", work / "reports"
    reports.mkdir()
    run(CLI, "create", project, "--3d")
    code = project / "code/Warehouse.cs"
    clean = code.read_text("utf-8-sig")
    broken = inject(clean)
    code.write_text(broken, "utf-8")
    exe = Path(run(CLI, "build", "windows", "--release", "--project", project)["exe"])
    host = ("support", "crash")

    def replay(file, **kwargs):
        return run(RUNNER, *host, "replay", file, "--project", project, **kwargs)

    def verify(file, tick, action=None):
        data = json.loads(file.read_bytes())
        assert data["recording"]["tick"] == tick
        assert data["phase"] == ("command" if action else "step")
        if action:
            assert data["attempt"]["action"] == action and not data["recording"]["inputs"]
        elif tick:
            assert [e["action"] for e in data["recording"]["inputs"]] == ["dispatch"]
        result = replay(file)
        assert result["status"] == "same-failure" and result["sameBuild"] and not result["sent"]
        assert result["expected"]["gameMethod"] and result["expected"]["site"] == result["observed"]["site"]
        assert result["after"] == result["before"] and result["afterTick"] == tick

    fail_once(exe, work)
    fail_once(exe, work, "--minidump")
    assert not list(reports.iterdir())
    fail_once(exe, work, "--diagnostics", reports)
    basic, = reports.iterdir()
    assert json.loads(basic.read_bytes())["recording"]["inputs"] is None
    run(CLI, *host, "review", basic, "--inputs", fail="No input journal")
    replay(basic, fail="Missing input")
    basic.unlink()

    fail_once(exe, work, "--diagnostics", reports, "--inputs", "--minidump")
    raw, = reports.glob("*.crash.json")
    dump, = reports.glob("*.dmp")
    dump_check(dump)
    run(CLI, *host, "review", dump, fail="JSON report")
    dump.unlink()
    assert not list(reports.glob("*.part"))
    report = raw.read_text()
    assert SECRET not in report and work.name not in report and "Warehouse" not in report and ".dmp" not in report
    verify(raw, 0)
    # No game is needed for review. The preview and exported file select the exact same bytes.
    default = run(RUNNER, *host, "review", raw, cwd=work)
    assert default["inputCount"] == 0 and default["preview"]["recording"]["inputs"] is None
    preview = run(CLI, *host, "review", raw, "--inputs", cwd=work)
    assert not preview["saved"] and not preview["sent"] and preview["preview"] == json.loads(report)
    output = work / "approved.json"
    export = (*host, "export", raw, "--inputs", "--output", output, "--confirm")
    run(CLI, *export, default["fingerprint"], fail="confirm")
    assert not output.exists()
    saved = run(RUNNER, *export, preview["fingerprint"])
    assert saved["saved"] and not saved["sent"]
    assert hashlib.sha256(output.read_bytes()).hexdigest().upper() == preview["fingerprint"]
    assert output.read_bytes() == raw.read_bytes()
    altered = work / "altered.json"
    bad = json.loads(report)
    bad["message"] = SECRET
    altered.write_text(json.dumps(bad))
    run(CLI, *host, "review", altered, fail="mapped")
    altered.write_text(report.replace('"schema":1', '"schema":1,"schema":1', 1))
    run(RUNNER, *host, "review", altered, fail="duplicate")
    altered.write_text(report.replace(bad["recording"]["hash"], "0" * 64))
    replay(altered, fail="World before")
    relative = Path("reports")
    fail_once(exe, work, "--diagnostics", relative)
    assert list(reports.iterdir()) == [raw]
    cases = [output]
    if desktop:
        for size in ("1920x1080", "2560x1440"):
            for key, tick, action in (("D", 6, None), ("C", 0, "clear")):
                file = live(exe, work / (size + key), size, key)
                verify(file, tick, action)
                redacted = run(CLI, *host, "review", file)["preview"]
                assert redacted["attempt"] is None and redacted["recording"]["inputs"] is None
                if references and size == "1920x1080":
                    phase = "command" if action else "step"
                    approval = run(CLI, *host, "review", file, "--inputs")
                    run(CLI, *host, "export", file, "--inputs", "--confirm", approval["fingerprint"],
                        "--output", references / f"depot-crash-{phase}.json")
                cases.append(file)
    code.write_text(broken.replace("InvalidDataException", "DivideByZeroException"), "utf-8")
    assert replay(output)["status"] == "different-failure"
    code.write_text(clean, "utf-8")
    for case in cases:
        result = replay(case)
        assert result["status"] == "completed" and not result["sameBuild"]
        assert result["afterTick"] == result["tick"] + (result["phase"] == "step")
    # Even if the operator chooses a directory in a project, keep diagnostic
    # artifacts out of copied assets and the player contract.
    local = project / "assets/private"
    local.mkdir()
    for name in ("local.DMP", "local.dmp.part", "local.crash.json", "local.crash.json.1.tmp",
                 "run.telemetry.json", "local.telemetry.json.1.tmp"):
        (local / name).write_text(SECRET)
    fixed = Path(run(CLI, "build", "windows", "--release", "--project", project)["exe"])
    assert not list((fixed.parent / "assets/private").glob("*"))
    run(CLI, "release", "prepare", "--channel", "test", "--package", fixed.parent, "--project", project)
    fail_once(fixed, work, "--diagnostics", reports, "--inputs", "--minidump", render=desktop, code=0)
    assert list(reports.iterdir()) == [raw]
    return {"reportsReplayed": len(cases), "fixed": len(cases), "privateWindows": len(cases)-1,
            "dumpStreamsChecked": True, "sent": False}


if __name__ == "__main__":
    if not __debug__ or os.name != "nt":
        raise RuntimeError("Run on Windows without -O after building both hosts and the player")
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--desktop", action="store_true", help="Exercise rollback on private Windows desktops")
    parser.add_argument("--references", type=Path, help="Export synthetic reports into a new review folder")
    args = parser.parse_args()
    if args.references:
        if not args.desktop:
            parser.error("--references requires --desktop")
        args.references.mkdir()
    (ROOT / ".work").mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT/".work", prefix="Crash тест ") as scratch:
        print(json.dumps(check(Path(scratch), args.desktop, args.references)))
