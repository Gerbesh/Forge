"""Compile a self-contained glTF 2.0 skeletal model for the Forge SDK."""
import hashlib
import math
import struct
from pathlib import Path

import assets
from assets import Unsupported, check, ref


def nonsingular(matrix, label):
    x, y, z = matrix[:3], matrix[4:7], matrix[8:11]
    det = sum(a*b for a, b in zip(x, assets.cross(y, z)))
    check(abs(det) > 1e-10 and tuple(matrix[3::4]) == (0, 0, 0, 1),
          f"singular or non-affine {label}")


def skeleton(model):
    data = model.data
    if len(data.get("skins", [])) != 1:
        raise Unsupported("expected one skin")
    skin, nodes = data["skins"][0], data["nodes"]
    joints = skin["joints"]
    check(0 < len(joints) <= 65536, "invalid joint count")
    parents = {child: i for i, n in enumerate(nodes) for child in n.get("children", [])}
    # instances() has already checked the hierarchy for cycles and duplicate parents.
    order = [i for i in range(len(nodes)) if i not in parents]
    for i in order:
        order.extend(nodes[i].get("children", []))
    remap = {i: k for k, i in enumerate(order)}
    rig = []
    for i in order:
        node = nodes[i]
        nonsingular(assets.transform(node), "rest pose")
        rig.append(dict(parent=remap.get(parents.get(i), -1),
                        **{k: node[k] for k in ("matrix", "translation", "rotation", "scale") if k in node}))

    if "inverseBindMatrices" in skin:
        inverse = list(model.read(skin["inverseBindMatrices"], "MAT4", (5126,), "inverse bind"))
        check(len(inverse) == len(joints), "inverse bind count mismatch")
    else:
        inverse = [assets.IDENTITY]*len(joints)
    bones, names, seen = [], set(), set()
    for i, matrix in zip(joints, inverse):
        node = ref(nodes, i, "joint")
        name = node.get("name") or f"joint-{i}"
        check(isinstance(name, str) and name.strip() and name not in names and i not in seen,
              "joint names and nodes must be unique")
        names.add(name)
        seen.add(i)
        nonsingular(matrix, "inverse bind")
        bones.append(dict(name=name, node=remap[i], inverse=matrix))
    return rig, bones, remap


def animation(model, clip, remap):
    tracks, seen = [], set()
    for channel in clip["channels"]:
        target = channel["target"]
        i, path = target["node"], target["path"]
        node = ref(model.data["nodes"], i, "target node")
        if path not in ("translation", "rotation", "scale"):
            raise Unsupported(f"animation path: {path}")
        check("matrix" not in node, "animation on a matrix node")
        check((i, path) not in seen, "duplicate animation channel")
        seen.add((i, path))
        sampler = ref(clip["samplers"], channel["sampler"], "sampler")
        mode = sampler.get("interpolation", "LINEAR")
        if mode not in ("LINEAR", "STEP", "CUBICSPLINE"):
            raise Unsupported(f"interpolation: {mode}")
        times = [t for t, in model.read(sampler["input"], "SCALAR", (5126,), "time")]
        check(times[0] >= 0 and all(a < b for a, b in zip(times, times[1:])), "invalid key times")
        shape = "VEC4" if path == "rotation" else "VEC3"
        values = list(model.read(sampler["output"], shape, (5126,), path))
        cubic = mode == "CUBICSPLINE"
        check(len(values) == len(times)*(3 if cubic else 1), "animation value count mismatch")
        for value in (values[1::3] if cubic else values):
            if path == "rotation":
                check(abs(math.hypot(*value)-1) < .001, "non-unit rotation key")
            if path == "scale":
                check(all(abs(x) > 1e-8 for x in value), "singular scale key")
        tracks.append(dict(node=remap[i], path=path, mode=mode, times=times, values=values))
    check(tracks, "empty clip")
    return tracks


def primitive(model, prim, count, materials, blob):
    attrs = prim["attributes"]
    if prim.get("mode", 4) != 4 or prim.get("targets"):
        raise Unsupported("expected skinned triangles without morph targets")
    if set(attrs) - {"POSITION", "NORMAL", "JOINTS_0", "WEIGHTS_0", "TEXCOORD_0", "TANGENT"}:
        raise Unsupported("expected one set of four bone influences and solid materials")
    if "material" in prim:
        ref(materials, prim["material"], "material")

    def read(attr, shape="VEC3", types=(5126,)):
        return list(model.read(attrs[attr], shape, types, attr))

    positions, normals = read("POSITION"), read("NORMAL")
    joints = read("JOINTS_0", "VEC4", (5121, 5123))
    weights = read("WEIGHTS_0", "VEC4", (5121, 5123, 5126))
    size, offset = len(positions), len(blob)
    check(size == len(normals) == len(joints) == len(weights), "vertex count mismatch")
    for p, n, j, w in zip(positions, normals, joints, weights):
        check(abs(math.hypot(*n) - 1) < .0005, "invalid vertex normal")
        check(max(j) < count, "joint index out of range")
        total = sum(w)
        check(min(w) >= 0 and abs(total-1) < .001, "invalid skin weights")
        blob.extend(struct.pack("<6f4H4f", *p, *n, *j, *(x/total for x in w)))
    indices = ([v for v, in model.read(prim["indices"], "SCALAR", (5121, 5123, 5125), "indices")]
               if "indices" in prim else range(size))
    check(len(indices) % 3 == 0 and max(indices) < size, "bad triangle indices")
    for index in indices:
        blob.extend(struct.pack("<I", index))
    return dict(material=prim.get("material"), offset=offset, vertices=size, triangles=len(indices)//3)


def compile_skin(raw, source):
    data, binary = assets.parse_glb(raw)
    model = assets.Model(data, binary)
    meshes = list(assets.instances(data))
    check(meshes, "empty scene")
    rig, bones, remap = skeleton(model)
    if data.get("images") or any(m.get("alphaMode", "OPAQUE") != "OPAQUE" for m in data.get("materials", [])):
        raise Unsupported("expected opaque materials without images")
    materials = model.materials([])
    check(all(m["base_color"][3] == 1 for m in materials), "expected opaque materials")
    parts, blob, clips = [], bytearray(), {}
    for i, mesh, _ in meshes:
        # Inverse binds include the transform of the mesh in the bind pose.
        if data["nodes"][i].get("skin") != 0:
            raise Unsupported("every mesh must use the same skin")
        for prim in ref(data["meshes"], mesh, "mesh")["primitives"]:
            parts.append(primitive(model, prim, len(bones), materials, blob))
    check(parts, "no triangles")
    for i, clip in enumerate(data.get("animations", [])):
        name = clip.get("name") or f"clip-{i}"
        check(isinstance(name, str) and name.strip() and name not in clips, "invalid clip name")
        clips[name] = animation(model, clip, remap)
    manifest = dict(version=assets.VERSION, kind="skin", skin_version=1, source=Path(source).as_posix(),
                    source_sha256=hashlib.sha256(raw).hexdigest(),
                    origin=data["asset"].get("generator", "unspecified"), sidecar={},
                    sidecar_sha256=hashlib.sha256(assets.canonical({})).hexdigest(),
                    review_status="pending", validation="ok", materials=materials, primitives=parts,
                    rig=rig, bones=bones, clips=clips, geometry_sha256=hashlib.sha256(blob).hexdigest())
    return manifest, blob


def pack(project, source):
    project, raw, options = assets.read_source(project, source)
    if options:
        raise Unsupported("static placement sidecars cannot be applied to skins")
    manifest, geometry = compile_skin(raw, source)
    directory = assets.publish_package(project, source, manifest, geometry)
    return dict(status="ok", package=directory.relative_to(project).as_posix(),
                geometry_sha256=manifest["geometry_sha256"], source_sha256=manifest["source_sha256"],
                triangles=sum(p["triangles"] for p in manifest["primitives"]), bones=len(manifest["bones"]),
                clips=list(manifest["clips"]), review_status="pending")


if __name__ == "__main__":
    raise SystemExit(assets.main(pack, __doc__))
