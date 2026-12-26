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


def build(directories, output, entity=None):
    if not directories or output.suffix.lower() != ".html":
        raise ValueError("Expected at least one frame and an HTML output path")
    if output.exists():
        raise FileExistsError(output)
    frames = [pack(Path(d).resolve(), output.parent) for d in directories]
    template = Path(__file__).with_suffix(".html").read_text(encoding="utf-8")
    data = json.dumps(dict(frames=frames, entity=entity, rows=ROWS), allow_nan=False, separators=(",", ":"))
    # Frame data is not markup. Escape even a literal closing script tag in game state.
    output.parent.mkdir(exist_ok=True, parents=True)
    with output.open("x", encoding="utf-8") as file:
        file.write(template.replace("__FORGE_DATA__", data.replace("<", r"\u003c")))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("frames", type=Path, nargs="+", help="Directories containing frame.json and layers.zip")
    parser.add_argument("--output", type=Path, required=True, help="New local .html file")
    parser.add_argument("--entity", help="Initially select the observation with this entity key")
    args = parser.parse_args()
    build(args.frames, args.output.resolve(), args.entity)
    print(args.output.resolve())
