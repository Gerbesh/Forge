"""Build an offline inspector next to a set of Forge --layers all archives."""
import argparse
import base64
import json
import math
import os
from pathlib import Path
import re
from urllib.parse import quote
import zipfile
import zlib

LAYERS = ("color", "objects", "depth", "normals", "light", "sun", "peak")
ROWS = 16


def inverse(matrix):
    # System.Numerics uses row vectors. Keep the same orientation as the CLI.
    table = [[matrix[f"m{r+1}{c+1}"] for c in range(4)] + [int(c == r) for c in range(4)]
             for r in range(4)]
    for i in range(4):
        j = max(range(i, 4), key=lambda r: abs(table[r][i]))
        table[i], table[j] = table[j], table[i]
        pivot = table[i][i]
        if not math.isfinite(pivot) or pivot == 0:
            raise ValueError("Invalid camera projection")
        table[i] = [v / pivot for v in table[i]]
        for r in range(4):
            if r != i:
                table[r] = [a - table[r][i]*b for a, b in zip(table[r], table[i])]
    return [row[4:] for row in table]


def pack(directory, destination):
    doc = json.loads((directory / "frame.json").read_text(encoding="utf-8-sig"))
    meta = doc["metadata"]
    layers = meta.get("layers") or {}
    if layers.get("version") != 1:
        raise ValueError(f"{directory} needs a 3D archive with --layers all")
    w, h = layers["width"], layers["height"]
    vp = meta.get("viewport", dict(x=0, y=0, width=w, height=h))
    if not (0 < w <= meta["width"] <= 4096 and 0 < h <= meta["height"] <= 4096 and w*h <= 12_000_000 and
            (vp["width"], vp["height"]) == (w, h) and
            0 <= vp["x"] <= meta["width"]-w and 0 <= vp["y"] <= meta["height"]-h):
        raise ValueError("Invalid archive dimensions")
    for key in ("session", "frame"):
        if not re.fullmatch(r"[a-zA-Z0-9_-]+", meta[key]):
            raise ValueError(f"Invalid {key} identifier")
    result = {k: meta[k] for k in ("frame", "tick", "session", "branch", "width", "height", "pixels")}
    if isinstance(meta.get("highlight"), dict):
        hit = meta["highlight"]
        result["highlight"] = {k: hit.get(k) for k in ("bounds", "id", "control")}
    if isinstance(meta.get("context"), dict):
        result["sourceVersion"] = meta["context"].get("sourceVersion")
    result.update(objects=doc["objects"], inverse=inverse(doc["matrix"]), ui=meta.get("ui", []),
                  viewport=vp, mask=bool(layers.get("hasHud")), strips=[], images={})
    for name in LAYERS:
        path = (directory / (name + ".png")).resolve(strict=True)
        if path.parent != directory:
            raise ValueError("Preview outside capture directory")
        result["images"][name] = quote(Path(os.path.relpath(path, destination)).as_posix())
    with zipfile.ZipFile(directory / "layers.zip") as archive:
        for row in range(0, h, ROWS):
            count = w * min(ROWS, h-row)

            def read(ext, size):
                entry = archive.getinfo(f"{row//ROWS}.{ext}")
                if entry.file_size != count * size:
                    raise ValueError(f"Wrong size for {entry.filename}")
                return archive.read(entry)

            raw = read("bin", 24)
            if result["mask"]:
                raw += read("hud", 1)
            result["strips"].append(base64.b64encode(zlib.compress(raw, 1)).decode("ascii"))
    return result


def sources(paths, frames):
    """Only import compact context rows from the same indexed build as every frame."""
    result = {}
    for path in paths:
        doc = json.loads(Path(path).read_bytes())
        reports = [doc] if doc.get("mode") == "--context" else doc.get("context", {}).values()
        before = len(result)
        for report in reports:
            if report.get("mode") != "--context":
                continue
            version = report["version"]
            if not re.fullmatch(r"[A-F0-9]{64}", version) or any(f.get("sourceVersion") != version for f in frames):
                raise ValueError("Source version does not match all frames")
            key = report["query"]
            row, = report["entities"]
            if not key or key != row["key"] or key in result:
                raise ValueError("Invalid or duplicate source key")
            result[key] = dict(definition=row["definition"], links=row["links"], traces=row["traces"],
                               locations=row["locations"], count=row["dependencyCount"],
                               gaps=report["gapCount"], selection=report["testSelection"])
        if len(result) == before:
            raise ValueError("No compact source context")
    return result


def build(directories, output, entity=None, contexts=(), region=None):
    if not directories or output.suffix.lower() != ".html":
        raise ValueError("Expected at least one frame and an HTML output path")
    if output.exists():
        raise FileExistsError(output)
    frames = [pack(Path(d).resolve(), output.parent) for d in directories]
    focus = None
    if region is None and (hit := frames[0].get("highlight")):
        box = hit["bounds"]
        region = [box[k] for k in ("x", "y", "width", "height")]
        if entity is None:
            focus = dict(id=hit["id"], control=hit["control"])
    if region is not None:
        x, y, w, h = region
        if not (all(type(v) is int for v in region) and x >= 0 and y >= 0 and w > 0 and h > 0 and
                x+w <= frames[0]["width"] and y+h <= frames[0]["height"]):
            raise ValueError("Region must fit inside the initial frame")
        region = dict(x=x, y=y, width=w, height=h)
    template = Path(__file__).with_suffix(".html").read_text(encoding="utf-8")
    script = Path(__file__).with_suffix(".region.js").read_text(encoding="utf-8")
    template = template.replace("__FORGE_REGION__", script)
    data = json.dumps(dict(frames=frames, entity=entity, rows=ROWS, region=region, focus=focus, sources=sources(contexts, frames)),
                      allow_nan=False, separators=(",", ":"))
    # Frame data is not markup. Escape even a literal closing script tag in game state.
    output.parent.mkdir(exist_ok=True, parents=True)
    with output.open("x", encoding="utf-8") as file:
        file.write(template.replace("__FORGE_DATA__", data.replace("<", r"\u003c")))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("frames", type=Path, nargs="+", help="Directories containing frame.json and layers.zip")
    parser.add_argument("--output", type=Path, required=True, help="New local .html file")
    parser.add_argument("--entity", help="Initially select the observation with this entity key")
    parser.add_argument("--context", type=Path, action="append", default=[], help="Versioned impact --context report")
    parser.add_argument("--region", type=int, nargs=4, metavar=("X", "Y", "WIDTH", "HEIGHT"),
                        help="Initial selection in output pixels")
    args = parser.parse_args()
    build(args.frames, args.output.resolve(), args.entity, args.context, args.region)
    print(args.output.resolve())
