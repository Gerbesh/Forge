"""Build a self-contained frame report from Forge profile or FrameTimeline JSON."""
import argparse
import json
import math
from pathlib import Path


def validate(trace):
    def require(ok):
        if not ok:
            raise ValueError("Inconsistent frame timeline")

    def number(x):
        return type(x) in (float, int) and math.isfinite(x) and x >= 0

    def close(a, b):
        return math.isclose(a, b, abs_tol=1e-6, rel_tol=1e-9)

    def breakdown(row, duration):
        parts = row["phasesMs"]
        require(type(parts) is dict and 1 <= len(parts) <= 64)
        require(parts.keys() == trace["phasesMs"].keys() and all(k.strip() for k in parts))
        require(all(number(v) for v in parts.values()) and number(row["unmarkedMs"]))
        require(close(sum(parts.values()) + row["unmarkedMs"], duration))
        require(all(number(row[k]) for k in ("allocatedBytes", "gcPauseMs", "jitMs")))

    n = trace["frames"]
    rows = trace["slowest"]
    require(type(n) is int and n > 0 and 1 <= len(rows) <= min(256, n))
    require(number(trace["elapsedMs"]) and number(trace["budgetMs"]) and trace["budgetMs"] > 0)
    breakdown(trace, trace["elapsedMs"])
    seen = set()
    previous = math.inf
    for row in rows:
        index, duration, start = row["frame"], row["wallMs"], row["startMs"]
        require(type(index) is int and 1 <= index <= n and index not in seen)
        seen.add(index)
        require(number(duration) and duration <= previous and number(start))
        require(start + duration <= trace["elapsedMs"] + 1e-6)
        previous = duration
        breakdown(row, duration)
        require(row["tick"] is None or type(row["tick"]) is int)
        require(all(type(row[k]) is int and row[k] >= 0 for k in ("gen0", "gen1", "gen2")))
        require(row["reused"] is None or type(row["reused"]) is bool)
        require(all(row[k] is None or number(row[k]) for k in ("gpuWorldMs", "gpuScreenMs")))
        require(not row["reused"] or row["gpuWorldMs"] is None)
    end = 0
    for row in sorted(rows, key=lambda x: x["frame"]):
        require(row["startMs"] + 1e-6 >= end)
        end = row["startMs"] + row["wallMs"]
    for key, threshold in (("overBudget", trace["budgetMs"]), ("over33", 33), ("over50", 50)):
        recorded = sum(r["wallMs"] > threshold for r in rows)
        require(type(trace[key]) is int and recorded == min(trace[key], len(rows)) and trace[key] <= n)
    require(trace["over33"] >= trace["over50"])
    # Optional in older traces and absent when the host recorded no picks.
    picks = trace.get("picks")
    if picks is not None:
        require(type(picks) is dict)
        for key in ("presented", "hits", "superseded", "unpresented"):
            require(type(picks[key]) is int and picks[key] >= 0)
        count = picks["presented"]
        samples = picks["slowest"]
        require(picks["hits"] <= count <= n and type(samples) is list)
        require(len(samples) == min(count, len(rows)))
        retained = {r["frame"]: r for r in rows}
        previous = math.inf
        picked = set()
        for sample in samples:
            frame, wall = sample["frame"], sample["wallMs"]
            require(type(frame) is int and 1 <= frame <= n and frame not in picked)
            picked.add(frame)
            require(sample["tick"] is None or type(sample["tick"]) is int)
            require(type(sample["hit"]) is bool and number(wall))
            age = sample["queueMs"]
            require(age is None or type(age) is int and 0 <= age <= 2147483647)
            lookup, response = sample["lookupMs"], sample["toPresentMs"]
            require(number(lookup) and number(response) and lookup <= response <= min(previous, wall))
            previous = response
            if frame in retained:
                require(retained[frame]["tick"] == sample["tick"] and close(retained[frame]["wallMs"], wall))
            else:
                require(wall <= rows[-1]["wallMs"] + 1e-6)
        omitted = count - len(samples)
        require(0 <= picks["hits"] - sum(row["hit"] for row in samples) <= omitted)
        if count:
            lookup, response = picks["meanLookupMs"], picks["meanToPresentMs"]
            require(number(lookup) and number(response) and lookup <= response)
            # Omitted responses are no slower than the shortest retained one.
            extra = response * count - sum(r["toPresentMs"] for r in samples)
            extra_lookup = lookup * count - sum(r["lookupMs"] for r in samples)
            tolerance = max(1e-6, response * count * 1e-9)
            require(-tolerance <= extra <= previous * omitted + tolerance)
            require(-tolerance <= extra_lookup <= extra + tolerance)
        else:
            require(picks["meanLookupMs"] is None and picks["meanToPresentMs"] is None)
    return trace


def load(path):
    doc = json.loads(path.read_text(encoding="utf-8-sig"))
    trace = validate(doc.get("timeline", doc))
    if "steps" in doc and doc["steps"] != trace["frames"]:
        raise ValueError("Frame count differs from profile")
    return trace


def write_report(inputs, output):
    if not 1 <= len(inputs) <= 32:
        raise ValueError("Expected 1..32 measurements")
    items = [{"name": name, "trace": load(path)} for name, path in inputs]
    template = Path(__file__).with_suffix(".html").read_text(encoding="utf-8")
    # JSON stays inert inside the data element, even for user-defined labels.
    payload = json.dumps(items, ensure_ascii=False, allow_nan=False).replace("<", "\\u003c")
    if output.resolve() in {file.resolve() for _, file in inputs}:
        raise ValueError("Choose a separate report file")
    output.parent.mkdir(exist_ok=True, parents=True)
    with output.open("x", encoding="utf-8") as stream:
        stream.write(template.replace("{{TIMELINES}}", payload))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("files", nargs="+", type=Path)
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    try:
        write_report([(p.name, p) for p in args.files], args.out)
    except (OSError, KeyError, TypeError, ValueError, AttributeError, OverflowError) as error:
        parser.error(str(error))
    print(args.out)


if __name__ == "__main__":
    main()
