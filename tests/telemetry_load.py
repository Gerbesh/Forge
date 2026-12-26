"""Time the first and repeated reads of a full batch of synthetic reports outside the game."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import tempfile
from time import perf_counter

from telemetry_test import BINS, CLI, ROOT, RUNNER, invoke


def batch(work, hosts):
    runs = work / "runs"
    runs.mkdir()
    histogram = dict.fromkeys(BINS, 0)
    record = dict(schema=1, game="depot", version="0.4.0", sessions=1,
                  gameplay=dict(steps=1, accepted=0, rejected=0, restarts=0),
                  performance=dict(step=histogram.copy(), render=histogram.copy()))
    expected = dict(steps=0, accepted=0, rejected=0, restarts=0)
    volume = 0
    start = perf_counter()
    for i in range(10_000):
        record["gameplay"].update(accepted=i, rejected=i % 3, restarts=i % 2)
        for key in expected:
            expected[key] += record["gameplay"][key]
        for group, index in (("step", i), ("render", 7 - i)):
            record["performance"][group] = dict(histogram, **{BINS[index % 8]: 1})
        data = json.dumps(record, separators=(",", ":")).encode("ascii")
        (runs / f"{i}.run.telemetry.json").write_bytes(data)
        volume += len(data)
    generation = perf_counter() - start
    checks = []
    first = None
    review = ["telemetry", "review", runs, "--metrics", "all"]
    for name in list(hosts) * 2:
        start = perf_counter()
        result = invoke(hosts[name], work, *review)
        checks.append(dict(host=name, seconds=round(perf_counter() - start, 3)))
        assert not result["saved"] and not result["sent"]
        if first is None:
            first = result
        assert first == result
        aggregate = result["preview"]
        assert aggregate["gameplay"] == expected and aggregate["sessions"] == 10_000
        for group in ("step", "render"):
            assert aggregate["performance"][group] == dict.fromkeys(BINS, 1250)

    output = work / "confirmed.telemetry.json"
    host = next(iter(hosts.values()))
    export = ["telemetry", "export", runs, "--metrics", "all", "--confirm", first["fingerprint"]]
    result = invoke(host, work, *export, "--output", output)
    data_out = output.read_bytes()
    assert result["saved"] and not result["sent"] and json.loads(data_out) == first["preview"]
    assert hashlib.sha256(data_out).hexdigest().upper() == first["fingerprint"]
    (runs / "extra.run.telemetry.json").write_bytes(data)
    for command in hosts.values():
        invoke(command, work, *review, fail=True)
    blocked = work / "blocked.telemetry.json"
    invoke(host, work, *export, "--output", blocked, fail=True)
    assert not blocked.exists() and output.read_bytes() == data_out
    return dict(syntheticSessions=10_000, jsonBytes=volume, generationSeconds=round(generation, 3),
                review=checks, exportBytes=len(data_out), overflowRejected=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--studio-first", action="store_true", help="Run the Windows CLI before Runner")
    flags = parser.parse_args()
    if not __debug__:
        parser.error("Assertions required")
    commands = {"runner": RUNNER}
    if os.name == "nt":
        commands["studio"] = CLI
    if flags.studio_first:
        if os.name != "nt":
            parser.error("--studio-first requires Windows")
        commands = dict(reversed(commands.items()))
    (ROOT / ".work").mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT / ".work", prefix="metrics-") as tmp:
        print(json.dumps(batch(Path(tmp), commands)))
