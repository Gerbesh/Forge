"""Verify the offline metrics workflow with disposable data and optional private Windows desktops."""
import argparse
from contextlib import ExitStack
import hashlib
import json
import os
from pathlib import Path
import subprocess
import tempfile
import time

from delivery_test import CLI, ROOT, RUNNER, run

INSIGHTS = ["dotnet", ROOT / "samples/telemetry-insights/bin/Release/net10.0/Insights.dll"]
BINS = ("below1", "from1To4", "from4To8", "from8To16", "from16To33", "from33To50", "from50To100", "atLeast100")


def invoke(host, work, *args, fail=False):
    p = subprocess.run([*host, *args], cwd=work, capture_output=True, timeout=60,
                       creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
                       env=dict(os.environ, FORGE_QA_SILENT="1", DOTNET_CLI_TELEMETRY_OPTOUT="1"))
    assert bool(p.returncode) == fail, (args, p.returncode, p.stdout[:300], p.stderr[:300])
    if not fail and p.stdout:
        return json.loads(p.stdout)


def portable(work):
    folder = work / "runs"
    folder.mkdir()
    raw = folder / "first.run.telemetry.json"
    another = folder / "second.run.telemetry.json"
    output = folder / "result.telemetry.json"
    fixture = dict(schema=1, game="depot", version="1.2.3", sessions=1,
                   gameplay=dict(steps=20, accepted=3, rejected=1, restarts=1),
                   performance=dict(step=dict(zip(BINS, [19, 0, 0, 0, 0, 1, 0, 0])),
                                    render=dict(zip(BINS, [0, 0, 0, 18, 0, 0, 1, 1]))))
    raw.write_text(json.dumps(fixture))
    (folder / "other.crash.json").write_text("ignored")
    review = ["telemetry", "review", folder, "--metrics"]
    export = ["telemetry", "export", folder, "--metrics", "all", "--output", output, "--confirm"]
    before = invoke(RUNNER, work, *review, "all")
    assert before["preview"] == fixture and not before["sent"] and not before["saved"]
    assert len(list(folder.iterdir())) == 2
    invoke(RUNNER, work, *review, "all", "--project", work, fail=True)
    invoke(RUNNER, work, *review, "all", "--output", output, fail=True)
    for invalid in [dict(user="secret"), dict(version="1.2.4"), dict(game="other"), dict(sessions=2),
                    dict(gameplay=None), dict(schema=2)]:
        another.write_text(json.dumps(dict(fixture, **invalid)))
        invoke(RUNNER, work, *review, "all", fail=True)
        if invalid == dict(gameplay=None):
            assert invoke(RUNNER, work, *review, "performance")["preview"]["sessions"] == 2
    another.write_bytes(raw.read_bytes())
    all_metrics = invoke(RUNNER, work, *review, "all")
    digest = all_metrics["fingerprint"]
    for group, absent in [("performance", "gameplay"), ("gameplay", "performance")]:
        selected = invoke(RUNNER, work, *review, group)
        assert selected["preview"][absent] is None
        invoke(RUNNER, work, *export, selected["fingerprint"], fail=True)
    invoke(RUNNER, work, *export, before["fingerprint"], fail=True)
    invoke(RUNNER, work, *export[:-2], folder / "reserved.run.telemetry.json", "--confirm", digest, fail=True)
    assert len(list(folder.iterdir())) == 3
    saved = invoke(RUNNER, work, *export, digest)
    assert saved["saved"] and not saved["sent"] and saved["bytes"] == len(output.read_bytes())
    assert hashlib.sha256(output.read_bytes()).hexdigest().upper() == digest
    assert json.loads(output.read_bytes()) == all_metrics["preview"]
    assert invoke(RUNNER, work, *review, "all") == all_metrics
    invoke(INSIGHTS, work, raw, "--confirm", before["fingerprint"], fail=True)
    invoke(INSIGHTS, work, output, "--confirm", before["fingerprint"], fail=True)
    result = invoke(INSIGHTS, work, output, "--confirm", digest)
    assert result["sessions"] == 2
    assert result["gameplay"] == dict(steps=40, commands=8, restarts=2, rejectedPercent=25)
    assert result["performance"] == dict(steps=40, renders=40, stepP95Ms="[0,1)", renderP95Ms="[50,100)",
                                         renderAtLeast50MsPercent=10)
    output.write_bytes(b"keep")
    invoke(RUNNER, work, *export, digest, fail=True)
    assert output.read_bytes() == b"keep" and len(list(folder.iterdir())) == 4


def live(exe, folder, size, cancel):
    from isolated_player import Desktop, require
    folder.mkdir()
    with ExitStack() as stack:
        desktop = Desktop(stack, size)
        with desktop.process([exe, "--telemetry", folder, "--metrics", "all"]) as (player, log):
            deadline = time.monotonic() + 50
            while not desktop.finished(player, 100):
                if hwnd := desktop.window(player):
                    break
                assert time.monotonic() < deadline
            else:
                raise RuntimeError(desktop.result(player, log))
            width, height = desktop.size(hwnd)
            assert (width, height) == tuple(map(int, size.split("x")))
            desktop.send(player, hwnd, "D")
            time.sleep(1)
            desktop.send(player, hwnd, "D")  # Busy courier, domain refusal.
            assert not list(folder.iterdir())

            def key(code, scan):
                require(desktop.post(hwnd, 0x100, code, 1 | (scan << 16)))
                require(desktop.post(hwnd, 0x101, code, 0xc0000001 | (scan << 16)))

            if cancel == "key":
                key(0x78, 0x43)  # F9
            elif cancel == "button":
                point = round(width * 1280 / 1440) | (round(height * 755 / 810) << 16)
                require(desktop.post(hwnd, 0x201, 1, point))
                require(desktop.post(hwnd, 0x202, 0, point))
            key(ord("R"), 0x13)
            desktop.send(player, hwnd, "D")
            time.sleep(.6)
            assert not list(folder.iterdir())
            desktop.send(player, hwnd)
            assert desktop.finished(player, 30000)
            desktop.result(player, log)
    if cancel:
        assert not list(folder.iterdir()), (size, cancel)
    else:
        path, = folder.iterdir()
        report = json.loads(path.read_bytes())
        g, p = report["gameplay"], report["performance"]
        assert g["steps"] == sum(p["step"].values()) > 0 and sum(p["render"].values()) > 0, report
        assert g["accepted"] == 2 and g["rejected"] == 1 and g["restarts"] == 1, report
        print(json.dumps(dict(resolution=size, steps=g["steps"], renders=sum(p["render"].values()))))


def windows(work, desktop):
    project, folder = work / "depot", work / "statistics"
    folder.mkdir()
    run(CLI, "create", project, "--3d")
    exe = Path(run(CLI, "build", "windows", "--release", "--project", project)["exe"])
    host = [exe, "--smoke", "--headless"]
    invoke(host, work)
    invoke(host, work, "--diagnostics", folder)
    flags = ["--telemetry", folder, "--metrics"]
    for invalid in [flags[:2], ["--metrics", "all"], [*flags, "other"], [*flags, "all", "--inputs"],
                    ["--telemetry", "statistics", "--metrics", "all"], [*flags, "all", "--minidump"]]:
        invoke(host, work, *invalid, fail=True)
    assert not list(work.rglob("*.telemetry.json")) and not list(folder.iterdir())
    for selected in ("all", "gameplay", "performance"):
        invoke(host, work, *flags, selected, "--diagnostics", folder)
        path, = folder.iterdir()
        report = json.loads(path.read_bytes())
        assert path.name.endswith(".run.telemetry.json") and report["sessions"] == 1
        assert report["gameplay"] == (None if selected == "performance" else
                                      dict(steps=1, accepted=0, rejected=0, restarts=0))
        if selected == "gameplay":
            assert report["performance"] is None
        else:
            assert sum(report["performance"]["step"].values()) == 1
            assert sum(report["performance"]["render"].values()) == 0
        args = ["telemetry", "review", folder, "--metrics", selected]
        review = invoke(CLI, work, *args)
        assert review == invoke(RUNNER, work, *args) and review["preview"] == report
        output = work / (selected + ".telemetry.json")
        invoke(CLI, work, "telemetry", "export", folder, "--metrics", selected, "--confirm", review["fingerprint"],
               "--output", output)
        assert output.read_bytes() == path.read_bytes()
        summary = invoke(INSIGHTS, work, output, "--confirm", review["fingerprint"])
        if summary["performance"]:
            assert summary["performance"]["renderP95Ms"] is None
        path.unlink()
    if desktop:
        for size in ("1920x1080", "2560x1440"):
            for cancel in ("", "key", "button"):
                live(exe, work / (size + cancel), size, cancel)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--desktop", action="store_true")
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as tmp:
        portable(Path(tmp))
        if os.name == "nt":
            player_work = Path(tmp) / "player"
            player_work.mkdir()
            windows(player_work, args.desktop)
    print(json.dumps(dict(offline=True, windows=os.name == "nt", desktop=args.desktop)))
