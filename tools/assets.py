"""Offline static GLB validator and geometry cache. See assets.md for the format."""
import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import struct
import sys
import tempfile


VERSION = 2
FORMATS = {5121: "B", 5123: "H", 5125: "I", 5126: "f"}
SHAPES = {"SCALAR": 1, "VEC2": 2, "VEC3": 3, "VEC4": 4, "MAT4": 16}
IDENTITY = (1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1)


class Unsupported(ValueError):
    """The asset needs a feature outside the static importer's contract."""


def check(condition, message):
    if not condition:
        raise ValueError(message)


def integer(n, label, low=0):
    check(type(n) is int and n >= low, f"invalid {label}")
    return n


def ref(items, i, label):
    check(isinstance(items, list) and integer(i, label) < len(items), f"{label} out of range")
    return items[i]


def vector(value, n, label):
    check(isinstance(value, (tuple, list)) and len(value) == n and
          all(type(v) in (float, int) and math.isfinite(v) for v in value), f"invalid {label}")
    return value


def canonical(data):
    return (json.dumps(data, sort_keys=True, ensure_ascii=False, allow_nan=False,
                       separators=(",", ":")) + "\n").encode("utf-8")


def no_uris(value):
    if isinstance(value, dict):
        if "uri" in value:
            if str(value["uri"]).lower().startswith("data:"):
                raise Unsupported("data URI: embed bytes in a GLB bufferView")
            raise ValueError("external URIs are forbidden")
        for item in value.values():
            no_uris(item)
    elif isinstance(value, list):
        for item in value:
            no_uris(item)


def parse_glb(raw):
    check(len(raw) >= 20, "truncated GLB header")
    magic, version, length = struct.unpack_from("<4sII", raw)
    check(magic == b"glTF" and length == len(raw), "invalid GLB magic or file length")
    if version != 2:
        raise Unsupported(f"GLB container version {version}")
    chunks = []
    offset = 12
    while offset < length:
        check(offset + 8 <= length, "truncated chunk header")
        size, kind = struct.unpack_from("<I4s", raw, offset)
        offset += 8
        check(size % 4 == 0 and size <= length - offset, "invalid chunk length or alignment")
        chunks.append((kind, memoryview(raw)[offset:offset+size]))
        offset += size
    check(chunks[0][0] == b"JSON", "the first chunk must be JSON")
    data = json.loads(bytes(chunks[0][1]).decode("utf-8"))
    check(isinstance(data, dict) and data["asset"]["version"] == "2.0", "expected glTF 2.0")
    no_uris(data)
    if data.get("extensionsRequired"):
        raise Unsupported(f"required extensions: {data['extensionsRequired']}")
    if len(chunks) > 2:
        raise Unsupported("additional GLB chunks")
    check(len(chunks) == 2 and chunks[1][0] == b"BIN\0", "missing GLB binary chunk")
    check(len(data["buffers"]) == 1, "expected a single binary buffer")
    size = integer(data["buffers"][0]["byteLength"], "buffer size", 1)
    binary = chunks[1][1]
    check(size <= len(binary) <= size+3 and not any(binary[size:]), "invalid binary buffer or padding")
    return data, binary[:size]


def linear_rgb(rgb):
    def linear(channel):
        v = channel/255
        return round(v/12.92 if v <= .04045 else ((v+.055)/1.055)**2.4,8)
    return [linear((rgb>>shift)&255) for shift in (16,8,0)]


def glb_bytes(data, binary):
    """Write a canonical glTF 2.0 document with a single embedded binary buffer."""
    def chunk(tag, payload, pad):
        payload += pad*(-len(payload)%4)
        return struct.pack("<I4s", len(payload), tag) + payload
    chunks = chunk(b"JSON", canonical(data).rstrip(), b" ") + chunk(b"BIN\0", bytes(binary), b"\0")
    return struct.pack("<4sII", b"glTF", 2, len(chunks)+12) + chunks


def transform(node):
    # glTF stores matrices in column-major order and composes local T * R * S.
    if "matrix" in node:
        check(not any(k in node for k in ("rotation", "scale", "translation")), "matrix mixed with TRS")
        matrix = vector(node["matrix"], 16, "matrix")
        check(matrix[3::4] == [0, 0, 0, 1], "non-affine matrix")
        return matrix
    sx, sy, sz = vector(node.get("scale", [1]*3), 3, "scale")
    tx, ty, tz = vector(node.get("translation", [0]*3), 3, "translation")
    x, y, z, w = vector(node.get("rotation", [0, 0, 0, 1]), 4, "rotation")
    check(abs(x*x+y*y+z*z+w*w-1) < .0001, "rotation is not a unit quaternion")
    return ((1-2*(y*y+z*z))*sx, 2*(x*y+z*w)*sx, 2*(x*z-y*w)*sx, 0,
            2*(x*y-z*w)*sy, (1-2*(x*x+z*z))*sy, 2*(y*z+x*w)*sy, 0,
            2*(x*z+y*w)*sz, 2*(y*z-x*w)*sz, (1-2*(x*x+y*y))*sz, 0, tx, ty, tz, 1)


def multiply(a, b):
    return tuple(sum(a[row+4*k]*b[4*col+k] for k in range(4))
                 for col in range(4) for row in range(4))


def cross(a, b):
    return (a[1]*b[2]-a[2]*b[1], a[2]*b[0]-a[0]*b[2], a[0]*b[1]-a[1]*b[0])


def sub(a, b):
    return tuple(x-y for x, y in zip(a, b))


def instances(data, lod_index=0):
    nodes = data.get("nodes", [])
    if not nodes and not data.get("scenes"):
        for i in range(len(data["meshes"])):
            yield None, i, IDENTITY
        return
    parents = set()
    for node in nodes:
        for child in node.get("children", []):
            ref(nodes, child, "child")
            check(child not in parents, "node has multiple parents")
            parents.add(child)
    roots = [i for i in range(len(nodes)) if i not in parents]
    queue = list(roots)
    for i in queue:
        queue.extend(nodes[i].get("children", []))
    check(len(queue) == len(nodes), "cycle in node hierarchy")
    if "scenes" in data:
        if len(data["scenes"]) > 1 and "scene" not in data:
            raise Unsupported("multiple scenes without default scene")
        scene = ref(data["scenes"], data.get("scene", 0), "scene")
        roots = scene.get("nodes", [])
    if lod_index:
        roots = [ref(ref(nodes, i, "node")["extensions"]["MSFT_lod"]["ids"],
                     lod_index-1, "LOD") for i in roots]
    seen = set()
    stack = [(i, IDENTITY) for i in reversed(roots)]
    while stack:
        index, parent = stack.pop()
        node = ref(nodes, index, "node")
        check(index not in seen, "node repeated in scene")
        seen.add(index)
        matrix = multiply(parent, transform(node))
        if "mesh" in node:
            yield index, node["mesh"], matrix
        stack.extend((child, matrix) for child in reversed(node.get("children", [])))


def image_size(blob, mime):
    # Inspect headers only. Pixel payloads are not decompressed.
    if mime == "image/png":
        check(len(blob) >= 33 and blob[:16] == b"\x89PNG\r\n\x1a\n\0\0\0\rIHDR", "invalid PNG header")
        return struct.unpack_from(">II", blob, 16)
    if mime != "image/jpeg":
        raise Unsupported(f"embedded image format {mime}")
    check(blob[:2] == b"\xff\xd8", "invalid JPEG header")
    pos = 2
    while pos+4 <= len(blob) and blob[pos] == 255:
        if blob[pos+1] == 255:
            pos += 1
            continue
        size = struct.unpack_from(">H", blob, pos+2)[0]
        check(size >= 2 and pos+size+2 <= len(blob), "invalid JPEG segment")
        if blob[pos+1] in (192, 193, 194) and size >= 8:
            h, w = struct.unpack_from(">HH", blob, pos+5)
            return w, h
        pos += size+2
    raise Unsupported("JPEG dimensions unavailable")


class Model:
    def __init__(self, data, binary):
        self.data = data
        self.views = []
        self.mesh = bytearray()
        self.parts = []
        self.warnings = set()
        self.lower, self.upper = [math.inf]*3, [-math.inf]*3
        for view in data["bufferViews"]:
            check(integer(view["buffer"], "buffer") == 0, "unexpected buffer")
            start = integer(view.get("byteOffset", 0), "view offset")
            size = integer(view["byteLength"], "view size", 1)
            stride = integer(view["byteStride"], "stride", 4) if "byteStride" in view else 0
            check(stride <= 252 and stride % 4 == 0, "invalid byteStride")
            check(start+size <= len(binary), "bufferView outside buffer")
            self.views.append((binary[start:start+size], stride, start))

    def read(self, index, shape, types, label):
        accessor = ref(self.data["accessors"], index, "accessor")
        if "sparse" in accessor or "bufferView" not in accessor:
            raise Unsupported(f"{label}: sparse or implicit accessor")
        blob, stride, base = ref(self.views, accessor["bufferView"], "bufferView")
        count = integer(accessor["count"], "count", 1)
        start = integer(accessor.get("byteOffset", 0), "accessor offset")
        typ = integer(accessor["componentType"], "componentType")
        check(accessor["type"] == shape and typ in types, f"invalid {label} type")
        fmt = struct.Struct("<"+FORMATS[typ]*SHAPES[shape])
        align = struct.calcsize("<"+FORMATS[typ])
        check(start % align == (base+start) % align == 0, "misaligned accessor")
        check(shape != "SCALAR" or not stride, "strided indices are invalid")
        stride = stride or fmt.size
        check(stride >= fmt.size and start+(count-1)*stride+fmt.size <= len(blob),
              f"{label} accessor outside bufferView")
        normalise = label in ("TEXCOORD_0", "WEIGHTS_0") and typ != 5126
        check(accessor.get("normalized", False) is normalise, f"invalid {label} normalization")
        for i in range(count):
            row = fmt.unpack_from(blob, start+i*stride)
            if typ == 5126:
                check(all(math.isfinite(f) for f in row), f"{label} contains non-finite values")
            if normalise:
                row = tuple(f/(255 if typ == 5121 else 65535) for f in row)
            yield row

    def images(self):
        images = []
        for image in self.data.get("images", []):
            blob, stride, _ = ref(self.views, image["bufferView"], "image bufferView")
            check(not stride, "image view must be contiguous")
            width, height = image_size(blob, image["mimeType"])
            check(width and height, "empty image dimensions")
            images.append(dict(width=width, height=height, mime=image["mimeType"],
                               bytes=len(blob), sha256=hashlib.sha256(blob).hexdigest()))
        return images

    def materials(self, images):
        textures = self.data.get("textures", [])
        for texture in textures:
            ref(images, texture["source"], "texture image")
            if "sampler" in texture:
                ref(self.data["samplers"], texture["sampler"], "sampler")
        materials = []
        for mat in self.data.get("materials", []):
            pbr = mat.get("pbrMetallicRoughness", {})
            maps = {}
            for block, keys in [(mat, ("normalTexture", "emissiveTexture", "occlusionTexture")),
                                (pbr, ("baseColorTexture", "metallicRoughnessTexture"))]:
                for key in keys:
                    if key not in block:
                        continue
                    tex = block[key]
                    if tex.get("texCoord", 0) != 0:
                        raise Unsupported("material needs an additional UV set")
                    maps[key] = ref(textures, tex["index"], key)["source"]
            color = vector(pbr.get("baseColorFactor", [1]*4), 4, "baseColorFactor")
            metallic, roughness = vector([pbr.get("metallicFactor", 1), pbr.get("roughnessFactor", 1)],
                                         2, "metallic or roughness")
            check(all(0 <= v <= 1 for v in [*color, metallic, roughness]), "material factor outside [0,1]")
            materials.append(dict(name=mat.get("name", ""), images=maps, base_color=color,
                                  metallic=metallic, roughness=roughness))
        return materials

    def primitive(self, node_id, mesh_id, matrix, prim, materials):
        if prim.get("mode", 4) != 4 or "targets" in prim:
            raise Unsupported("only TRIANGLES without morph targets are supported")
        attrs = prim["attributes"]
        mat = prim.get("material")
        if "material" in prim:
            material = ref(materials, mat, "material")
            check(not material["images"] or "TEXCOORD_0" in attrs, "textured material without UV")
        if "NORMAL" not in attrs:
            self.warnings.add("missing normals")
        if "TEXCOORD_0" not in attrs:
            self.warnings.add("missing TEXCOORD_0")
        normal = uv = None
        if "NORMAL" in attrs:
            normal = self.read(attrs["NORMAL"], "VEC3", (5126,), "NORMAL")
        if "TEXCOORD_0" in attrs:
            uv = self.read(attrs["TEXCOORD_0"], "VEC2", (5126, 5123, 5121), "TEXCOORD_0")
        a, b, c = matrix[:3], matrix[4:7], matrix[8:11]
        cof = (cross(b,c), cross(c,a), cross(a,b))
        determinant = sum(x*y for x,y in zip(a, cof[0]))
        check(math.isfinite(determinant) and determinant != 0, "singular transform")
        sign = -1 if determinant < 0 else 1
        offset = len(self.mesh)
        count = bad_normals = tiled = 0
        for x,y,z in self.read(attrs["POSITION"], "VEC3", (5126,), "POSITION"):
            p = tuple(a[i]*x+b[i]*y+c[i]*z+matrix[12+i] for i in range(3))
            for axis, value in enumerate(p):
                check(math.isfinite(value), "invalid transformed position")
                self.lower[axis] = min(self.lower[axis], value)
                self.upper[axis] = max(self.upper[axis], value)
            n = next(normal, None) if normal else (0,0,0)
            t = next(uv, None) if uv else (0,0)
            check(n is not None and t is not None, "attribute count mismatch")
            if normal:
                bad_normals += abs(math.hypot(*n)-1) > .01
                v = [sum(n[j]*cof[j][i] for j in range(3)) for i in range(3)]
                length = math.hypot(*v)
                check(0 < length < math.inf, "invalid normal")
                n = tuple(sign*k/length for k in v)
            tiled += any(f < 0 or f > 1 for f in t)
            self.mesh.extend(struct.pack("<8f", *p, *n, *t))
            count += 1
        for stream in (normal, uv):
            check(stream is None or next(stream, None) is None, "attribute count mismatch")
        if bad_normals:
            self.warnings.add("non-unit normals")
        if "indices" in prim:
            rows = self.read(prim["indices"], "SCALAR", (5121,5123,5125), "indices")
            indices = (row[0] for row in rows)
        else:
            indices = iter(range(count))
        index_offset = len(self.mesh)
        triangles = flat = 0
        for first in indices:
            second, third = next(indices, None), next(indices, None)
            check(third is not None, "index count not divisible by three")
            if sign < 0:
                second, third = third, second
            check(max(first, second, third) < count, "index outside vertex range")
            points = [struct.unpack_from("<8f", self.mesh, offset+i*32) for i in (first, second, third)]
            ab, ac = sub(points[1], points[0]), sub(points[2], points[0])
            check(any(cross(ab, ac)), "degenerate triangle")
            flat += bool(uv) and abs(ab[6]*ac[7]-ab[7]*ac[6]) < 1e-12
            self.mesh.extend(struct.pack("<3I", first, second, third))
            triangles += 1
        if flat:
            self.warnings.add("collapsed UV triangles")
        self.parts.append(dict(node=node_id, mesh=mesh_id, material=mat, vertex_offset=offset,
                               index_offset=index_offset, vertices=count, triangles=triangles,
                               normals=bool(normal), non_unit_normals=bad_normals, uv0=bool(uv),
                               tiled_uvs=tiled, collapsed_uv_triangles=flat))


def placement(options, lo, hi):
    allowed = {"expected_size", "tolerance", "pivot", "interaction_points", "collisions"}
    check(isinstance(options, dict) and set(options) <= allowed, "unknown sidecar option")
    tolerance = vector([options.get("tolerance", .001)], 1, "tolerance")[0]
    check(tolerance >= 0, "negative tolerance")
    size = sub(hi, lo)
    if "expected_size" in options:
        expected = vector(options["expected_size"], 3, "expected_size")
        check(all(abs(a-b) <= tolerance for a,b in zip(size, expected)), "size outside tolerance")
    base = [(lo[0]+hi[0])/2, lo[1], (lo[2]+hi[2])/2]
    if "pivot" in options:
        check(options["pivot"] == "base_center", "pivot must be base_center")
        check(all(abs(v) <= tolerance for v in base), "pivot not at base center")
    solids, points = options.get("collisions", []), options.get("interaction_points", [])
    for entries in (solids, points):
        check(isinstance(entries, list), "expected an array in sidecar")
        ids = set()
        for item in entries:
            name = item["id"]
            check(isinstance(name, str) and name and name not in ids, "invalid or duplicate sidecar id")
            ids.add(name)
    for box in solids:
        a = vector(box["min"], 3, "collision min")
        b = vector(box["max"], 3, "collision max")
        check(all(x < y for x,y in zip(a,b)), "inverted or empty collision box")
    for point in points:
        p = vector(point["position"], 3, "interaction point")
        for box in solids:
            check(not all(a < v < b for a,v,b in zip(box["min"],p,box["max"])),
                  f"point {point['id']} inside collision {box['id']}")
    return dict(min=lo, max=hi, size=size, base_center=base, pivot=[0,0,0],
                interactions=points, collisions=solids, pathfinding="not_checked")


def build(raw, options, *, lod_index=0, packing=False):
    data, binary = parse_glb(raw)
    model = Model(data, binary)
    nodes = data.get("nodes", [])
    lod = []
    for i, node in enumerate(nodes):
        ext = node.get("extensions", {})
        if "EXT_mesh_gpu_instancing" in ext:
            raise Unsupported("GPU-instanced geometry")
        if "MSFT_lod" in ext:
            ids = ext["MSFT_lod"]["ids"]
            for other in ids:
                ref(nodes, other, "LOD node")
            lod.append({"node": i, "levels": ids})
    skins = data.get("skins", [])
    features = dict(skins=len(skins), animations=len(data.get("animations", [])), lod=lod)
    if skins or any("skin" in n for n in nodes):
        raise Unsupported(f"skeletal deformation ({len(skins)} skins)")
    if features["animations"]:
        model.warnings.add("animations omitted, static transforms only")
    if lod and not packing:
        model.warnings.add("MSFT_lod references recorded, only active scene meshes extracted")
    if set(data.get("extensionsUsed", [])) - {"MSFT_lod"}:
        model.warnings.add("optional extensions ignored, core fallback only")
    images = model.images()
    materials = model.materials(images)
    for node, mesh_id, matrix in instances(data, lod_index):
        mesh = ref(data["meshes"], mesh_id, "mesh")
        for prim in mesh["primitives"]:
            model.primitive(node, mesh_id, matrix, prim, materials)
            if node is not None:
                model.parts[-1]["part"] = nodes[node].get("name", "")
    check(model.parts, "no triangle meshes in default scene")
    bounds = placement(options, model.lower, model.upper)
    rgba = sum(4*i["width"]*i["height"] for i in images)
    report = dict(status="warning" if model.warnings else "ok", warnings=sorted(model.warnings),
                  primitives=model.parts, bounds=bounds, features=features,
                  images=images, materials=materials, textures=len(data.get("textures", [])),
                  vertices=sum(p["vertices"] for p in model.parts),
                  triangles=sum(p["triangles"] for p in model.parts),
                  geometry_sha256=hashlib.sha256(model.mesh).hexdigest(),
                  geometry_bytes=len(model.mesh), estimated_rgba8_bytes=rgba,
                  estimated_total_bytes=rgba+len(model.mesh))
    return report, model.mesh


def publish(path, payload):
    # Avoid rewriting a verified cache hit. Atomic replacement also repairs stale outputs.
    if path.is_file() and path.read_bytes() == payload:
        return
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as tmp:
        pending = Path(tmp.name)
    try:
        pending.write_bytes(payload)
        os.replace(pending, path)
    finally:
        pending.unlink(missing_ok=True)


def read_source(project, source):
    project = Path(project).resolve(strict=True)
    source = Path(source)
    check(project.is_dir() and not source.anchor and ".." not in source.parts and
          source.suffix.lower() == ".glb", "expected project-relative .glb path")
    path = project / source
    sidecar = path.with_suffix(path.suffix+".forge.json")
    for file in (path, sidecar):
        check(file.resolve().is_relative_to(project), "file outside project")
    raw = path.read_bytes()
    options = json.loads(sidecar.read_text(encoding="utf-8-sig")) if sidecar.exists() else {}
    return project, raw, options


def validate(project, source):
    project, raw, options = read_source(project, source)
    report, geometry = build(raw, options)
    sha = hashlib.sha256(raw).hexdigest()
    key = hashlib.sha256(canonical([VERSION, sha, options])).hexdigest()
    relative = Path(".forge") / "assets" / key
    out = project / relative
    check(out.resolve().is_relative_to(project), "cache outside project")
    out.mkdir(parents=True, exist_ok=True)
    report.update(version=VERSION, source_sha256=sha, cache=relative.as_posix())
    for name in ("geometry.bin", "report.json"):
        check(not (out / name).is_symlink(), "cache file is a symlink")
    publish(out / "geometry.bin", geometry)
    publish(out / "report.json", canonical(report))
    return report


def pack(project, source):
    """Create a portable static model for Forge.SDK from the GLB and placement rules."""
    project, raw, options = read_source(project, source)
    report, geometry = build(raw, options, packing=True)
    data, _ = parse_glb(raw)
    if report["images"] or report["features"]["animations"]:
        raise Unsupported("static runtime supports solid materials and no animation")
    if any(m.get("alphaMode", "OPAQUE") != "OPAQUE" or
           m.get("pbrMetallicRoughness", {}).get("baseColorFactor", [1]*4)[3] != 1
           for m in data.get("materials", [])):
        raise Unsupported("translucent material")
    lod = report["features"]["lod"]
    levels = 1
    if lod:
        roots = data["scenes"][data.get("scene", 0)]["nodes"]
        counts = {len(entry["levels"]) for entry in lod}
        if (len(counts) != 1 or 0 in counts or {entry["node"] for entry in lod} != set(roots)):
            raise Unsupported("pack requires matching MSFT_lod chains on all scene roots")
        levels += counts.pop()
    combined, streams = bytearray(), []
    for i in range(levels):
        part, mesh = (report, geometry) if i == 0 else build(raw, options, lod_index=i, packing=True)
        check(part["status"] == "ok", "resolve before packing: " + ", ".join(part["warnings"]))
        check(all(p["normals"] and p["uv0"] for p in part["primitives"]), "missing vertex attributes")
        if i:
            check(part["triangles"] < streams[-1]["triangles"], "LOD does not reduce triangle count")
            for corner in ("min", "max"):
                check(all(abs(x-y) <= .001 for x,y in zip(report["bounds"][corner],part["bounds"][corner])),
                      "LOD bounds differ")
            check({p["part"] for p in part["primitives"]} == {p["part"] for p in report["primitives"]},
                  "LOD node names differ")
        streams.append(dict(offset=len(combined), size=len(mesh), triangles=part["triangles"],
                            primitives=part["primitives"], sha256=part["geometry_sha256"]))
        combined.extend(mesh)
    manifest = dict(version=VERSION, source=Path(source).as_posix(), source_sha256=hashlib.sha256(raw).hexdigest(),
                    origin=data["asset"].get("generator", "unspecified"), sidecar=options,
                    sidecar_sha256=hashlib.sha256(canonical(options)).hexdigest(),
                    review_status="pending", validation=report["status"], bounds=report["bounds"],
                    materials=report["materials"], triangles=report["triangles"], lods=streams,
                    geometry_sha256=hashlib.sha256(combined).hexdigest())
    directory = publish_package(project, source, manifest, combined)
    return dict(status="ok", package=directory.relative_to(project).as_posix(),
                geometry_sha256=manifest["geometry_sha256"], source_sha256=manifest["source_sha256"],
                triangles=[stream["triangles"] for stream in streams], review_status="pending")


def publish_package(project, source, manifest, combined):
    directory = project / "assets" / Path(source).stem
    check(directory.resolve().is_relative_to(project), "output outside project")
    directory.mkdir(parents=True, exist_ok=True)
    for name in ("geometry.bin", "manifest.json"):
        check(not (directory/name).is_symlink(), "output file is a symlink")
    publish(directory/"geometry.bin", combined)
    publish(directory/"manifest.json", canonical(manifest))
    return directory


def main(compiler=None, description=__doc__):
    parser = argparse.ArgumentParser(description=description)
    parser.add_argument("--project", type=Path, required=True)
    parser.add_argument("--source", type=Path, required=True)
    if compiler is None:
        parser.add_argument("--pack", action="store_true", help="build assets/<stem> for Forge.SDK")
    args = parser.parse_args()
    try:
        report = (compiler or (pack if args.pack else validate))(args.project, args.source)
    except Unsupported as exc:
        report = {"status": "unsupported", "error": str(exc)}
    except (ValueError, KeyError, TypeError, AttributeError, IndexError, OSError,
            OverflowError, RecursionError, struct.error) as exc:
        report = {"status": "failed", "error": str(exc)}
    sys.stdout.buffer.write(canonical(report))
    return {"failed": 1, "unsupported": 2}.get(report["status"], 0)


if __name__ == "__main__":
    sys.exit(main())
