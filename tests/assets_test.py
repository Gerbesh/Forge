"""Exercise the GLB importer from a clean project with a generated triangle."""
import hashlib
import json
from pathlib import Path
import struct
import subprocess
import sys
import tempfile
import unittest
import zlib

TOOL = Path(__file__).resolve().parents[1] / "tools" / "assets.py"


def png_chunk(kind, data):
    return struct.pack(">I", len(data)) + kind + data + struct.pack(">I", zlib.crc32(kind+data))


def triangle():
    # Interleaved position, normal, unsigned normalized UV and padding.
    vertices = [(-1, 0, 0, 0), (1, 0, 255, 0), (0, 2, 128, 255)]
    raw = b"".join(struct.pack("<6f2B2x", x, y, 0, 0, 0, 1, u, v) for x,y,u,v in vertices)
    raw += struct.pack("<3H2x", 0, 1, 2)
    image = (b"\x89PNG\r\n\x1a\n" + png_chunk(b"IHDR", struct.pack(">2I5B", 1,1,8,6,0,0,0)) +
             png_chunk(b"IDAT", zlib.compress(b"\0\xff\0\0\xff")) + png_chunk(b"IEND", b""))
    raw += image
    data = {
        "asset": {"version": "2.0"}, "scene": 0, "scenes": [{"nodes": [0]}],
        "nodes": [{"children": [1]}, {"mesh": 0}],
        "meshes": [{"primitives": [{"attributes": {"POSITION": 0, "NORMAL": 1, "TEXCOORD_0": 2},
                                    "indices": 3, "material": 0}]}],
        "buffers": [{"byteLength": len(raw)}],
        "bufferViews": [{"buffer": 0, "byteLength": 84, "byteStride": 28},
                        {"buffer": 0, "byteOffset": 84, "byteLength": 6},
                        {"buffer": 0, "byteOffset": 92, "byteLength": len(image)}],
        "accessors": [{"bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3",
                       "min": [-1,0,0], "max": [1,2,0]},
                      {"bufferView": 0, "byteOffset": 12, "componentType": 5126, "count": 3, "type": "VEC3"},
                      {"bufferView": 0, "byteOffset": 24, "componentType": 5121, "normalized": True, "count": 3, "type": "VEC2"},
                      {"bufferView": 1, "componentType": 5123, "count": 3, "type": "SCALAR"}],
        "images": [{"mimeType": "image/png", "bufferView": 2}], "textures": [{"source": 0}],
        "materials": [{"name": "Paper", "pbrMetallicRoughness": {"baseColorTexture": {"index": 0}}}]
    }
    return data, raw


def glb(data, binary):
    def chunk(tag, b, pad):
        b += pad * (-len(b) % 4)
        return struct.pack("<I4s", len(b), tag) + b
    chunks = chunk(b"JSON", json.dumps(data).encode(), b" ") + chunk(b"BIN\0", binary, b"\0")
    return struct.pack("<4sII", b"glTF", 2, len(chunks)+12) + chunks


class AssetsTest(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name)
        self.source = self.root / "models" / "sample.glb"
        self.source.parent.mkdir()
        self.options = self.source.with_suffix(".glb.forge.json")
        self.data, self.raw = triangle()

    def run_tool(self, status=0, source="models/sample.glb", raw=None):
        self.source.write_bytes(raw if raw is not None else glb(self.data, self.raw))
        p = subprocess.run([sys.executable, str(TOOL), "--project", str(self.root), "--source", source],
                           capture_output=True, cwd=self.root)
        self.assertEqual(p.returncode, status, p.stdout + p.stderr)
        self.assertFalse(p.stderr, p.stderr)
        report = json.loads(p.stdout)
        if status:
            self.assertEqual(report["status"], "unsupported" if status==2 else "failed")
        else:
            self.assertEqual((self.root/report["cache"]/"report.json").read_bytes(), p.stdout)
        return report

    def test_portable_rack(self):
        run = subprocess.run([sys.executable, "-B", str(TOOL.with_name("make_rack.py")),
                              "--project", str(self.root)], cwd=self.root, capture_output=True)
        self.assertEqual(run.returncode, 0, run.stderr)
        report = json.loads(run.stdout)
        self.assertEqual(report["status"], "ok")
        self.assertEqual(report["review_status"], "pending")
        self.assertEqual(report["package"], "assets/rack")
        checked_in = TOOL.parents[1] / "samples/depot"
        package = self.root / report["package"]
        manifest = json.loads((package / "manifest.json").read_bytes())
        payload = (package / "geometry.bin").read_bytes()
        self.assertEqual(manifest["validation"], "ok")
        self.assertEqual(manifest["source"], "models/rack.glb")
        self.assertEqual(manifest["bounds"]["base_center"], [0,0,0])
        self.assertEqual(manifest["sidecar"]["expected_size"], [.96,1.74,.96])
        self.assertEqual([p["position"] for p in manifest["bounds"]["interactions"]], [[-1,0,0],[1,0,0]])
        self.assertEqual(hashlib.sha256(payload).hexdigest(), manifest["geometry_sha256"])
        self.assertEqual(hashlib.sha256((self.root/manifest["source"]).read_bytes()).hexdigest(),
                         manifest["source_sha256"])
        self.assertEqual(len(manifest["lods"]), 2)
        self.assertGreater(manifest["triangles"], manifest["lods"][1]["triangles"])
        for lod in manifest["lods"]:
            self.assertEqual({p["part"] for p in lod["primitives"]}, {"tier.0","tier.1","tier.2"})
            buf = payload[lod["offset"]:lod["offset"]+lod["size"]]
            self.assertEqual(hashlib.sha256(buf).hexdigest(), lod["sha256"])
            self.assertEqual(lod["triangles"], sum(p["triangles"] for p in lod["primitives"]))
            for primitive in lod["primitives"]:
                self.assertIn(primitive["material"], range(len(manifest["materials"])))
                self.assertTrue(primitive["uv0"] and primitive["normals"])
                self.assertFalse(primitive["collapsed_uv_triangles"])
                # Rack surfaces have flat normals, including the bevels. Check winding as well.
                for i in range(primitive["triangles"]):
                    ids = struct.unpack_from("<3I",buf,primitive["index_offset"]+i*12)
                    a,b,c = [struct.unpack_from("<6f",buf,primitive["vertex_offset"]+j*32) for j in ids]
                    x,y,z = [b[k]-a[k] for k in range(3)]
                    u,v,w = [c[k]-a[k] for k in range(3)]
                    self.assertGreater((y*w-z*v)*a[3] + (z*u-x*w)*a[4] + (x*v-y*u)*a[5], 0)
        clean = self.root / "cold"
        (clean/"models").mkdir(parents=True)
        for path in ["models/rack.glb", "models/rack.glb.forge.json",
                     "assets/rack/manifest.json", "assets/rack/geometry.bin"]:
            actual, expected = (self.root/path).read_bytes(), (checked_in/path).read_bytes()
            self.assertEqual(actual, expected.replace(b"\r\n", b"\n") if path.endswith(".json") else expected, path)
            if path.startswith("models/"):
                (clean/path).write_bytes(actual)
        cmd = [sys.executable, str(TOOL), "--project", str(clean), "--source", manifest["source"], "--pack"]
        self.assertEqual(json.loads(subprocess.check_output(cmd)), report)
        for name in ("manifest.json", "geometry.bin"):
            self.assertEqual((clean/report["package"]/name).read_bytes(), (package/name).read_bytes())
        self.assertFalse((clean/".forge").exists())
        # A bad placement cannot overwrite a working package.
        bad = manifest["sidecar"]
        bad["interaction_points"][1]["position"] = [0,.5,0]
        (clean/"models/rack.glb.forge.json").write_text(json.dumps(bad))
        fail = subprocess.run(cmd, capture_output=True)
        self.assertEqual(fail.returncode, 1)
        self.assertIn("inside collision",json.loads(fail.stdout)["error"])
        self.assertEqual((clean/report["package"]/"manifest.json").read_bytes(), (package/"manifest.json").read_bytes())

    def test_pack_rejects_textures_and_alpha(self):
        cmd = [sys.executable, str(TOOL), "--project", str(self.root), "--source", "models/sample.glb", "--pack"]
        for error in ("solid materials", "translucent material"):
            self.source.write_bytes(glb(self.data, self.raw))
            result = subprocess.run(cmd, capture_output=True)
            self.assertEqual(result.returncode, 2, result.stdout)
            self.assertIn(error, json.loads(result.stdout)["error"])
            self.assertFalse((self.root/"assets").exists())
            if error == "solid materials":
                del self.data["images"], self.data["textures"]
                self.data["materials"][0]["pbrMetallicRoughness"] = {"baseColorFactor":[1,1,1,.5]}

    def test_bad_lod_never_publishes(self):
        source = (TOOL.parents[1] / "samples/depot/models/rack.glb").read_bytes()
        length = struct.unpack_from("<I",source,12)[0]
        binary = source[28+length:]
        cmd = [sys.executable, str(TOOL), "--project", str(self.root), "--source", "models/sample.glb", "--pack"]
        for field, value, error in (("name","wrong","LOD node names differ"),
                                    ("translation",[.1,0,0],"LOD bounds differ"),
                                    ("mesh",0,"LOD does not reduce")):
            data = json.loads(source[20:20+length])
            if field == "mesh":
                for i in range(3):
                    data["nodes"][i+3]["mesh"] = i
            else:
                data["nodes"][3][field] = value
            self.source.write_bytes(glb(data,binary))
            result = subprocess.run(cmd, capture_output=True)
            self.assertEqual(result.returncode, 1, result.stdout)
            self.assertIn(error, json.loads(result.stdout)["error"])
            self.assertFalse((self.root/"assets").exists())

    def test_geometry_and_cache(self):
        report = self.run_tool()
        self.assertEqual(report["status"], "ok")
        self.assertEqual(report["bounds"]["size"], [2,2,0])
        self.assertEqual(report["triangles"], 1)
        self.assertEqual(report["materials"][0]["images"], {"baseColorTexture": 0})
        self.assertEqual(report["estimated_total_bytes"], 3*32 + 3*4 + 4)
        output = self.root/report["cache"]/"geometry.bin"
        mesh = output.read_bytes()
        self.assertEqual(hashlib.sha256(mesh).hexdigest(), report["geometry_sha256"])
        self.assertEqual(struct.unpack_from("<8f", mesh, 32), (1,0,0,0,0,1,1,0))
        self.assertEqual(struct.unpack_from("<3I", mesh, 96), (0,1,2))
        previous = output.stat().st_mtime_ns
        self.assertEqual(report, self.run_tool())
        self.assertEqual(previous, output.stat().st_mtime_ns)
        output.write_bytes(b"broken")
        self.assertEqual(report, self.run_tool())
        self.assertEqual(output.read_bytes(), mesh)

    def test_mirror_and_transform(self):
        self.data["nodes"][0]["translation"] = [5,0,2]
        self.data["nodes"][1]["scale"] = [-2,1,1]
        report = self.run_tool()
        self.assertEqual(report["bounds"]["min"], [3,0,2])
        mesh = (self.root/report["cache"]/"geometry.bin").read_bytes()
        self.assertEqual(struct.unpack_from("<3I", mesh, 96), (0,2,1))
        self.assertEqual(struct.unpack_from("<3f", mesh, 12), (0,0,1))
        self.options.write_text('{"pivot":"base_center"}')
        self.assertIn("pivot", self.run_tool(1)["error"])

    def test_sidecar(self):
        original = self.run_tool()
        options = dict(pivot="base_center", expected_size=[2,2,0],
                       interaction_points=[dict(id="grab", position=[0,1,2])],
                       collisions=[dict(id="case", min=[-1,0,-1], max=[1,2,1])])
        self.options.write_text(json.dumps(options))
        changed = self.run_tool()
        self.assertNotEqual(original["cache"], changed["cache"])
        self.options.write_text(json.dumps(options, sort_keys=True))
        self.assertEqual(self.run_tool(), changed)
        options["interaction_points"][0]["position"][2] = 0
        self.options.write_text(json.dumps(options))
        self.assertIn("inside collision", self.run_tool(1)["error"])
        self.options.write_text('{"expected_size":[3,2,0]}')
        self.assertIn("size", self.run_tool(1)["error"])

    def test_invalid_binary(self):
        self.assertIn("header", self.run_tool(1, raw=b"glTF")["error"])
        self.assertIn("length", self.run_tool(1, raw=glb(self.data, self.raw)[:-1])["error"])
        self.raw = self.raw[:84] + struct.pack("<H", 3) + self.raw[86:]
        self.assertIn("index", self.run_tool(1)["error"])
        self.data["accessors"][0]["count"] = 4
        self.assertIn("outside", self.run_tool(1)["error"])
        self.assertFalse((self.root/".forge").exists())

    def test_unsupported(self):
        self.data["accessors"][0]["sparse"] = {}
        self.assertIn("sparse", self.run_tool(2)["error"])
        self.data["skins"] = [{"joints":[0]}]
        self.assertIn("skeletal", self.run_tool(2)["error"])
        self.assertFalse((self.root/".forge").exists())

    def test_source_boundary(self):
        self.run_tool(1, "../model.glb")
        self.run_tool(1, str(self.source))
        self.data["images"][0] = {"uri": "https://example.invalid/a.png"}
        self.assertIn("forbidden", self.run_tool(1)["error"])
        self.data["buffers"][0]["uri"] = "../asset.bin"
        self.assertIn("forbidden", self.run_tool(1)["error"])
        self.assertFalse((self.root/".forge").exists())

    def test_cycle(self):
        self.data["nodes"][1]["children"] = [0]
        self.assertIn("cycle", self.run_tool(1)["error"])

    def test_geometry_rejections(self):
        self.raw = struct.pack("<f", float("nan")) + self.raw[4:]
        self.assertIn("non-finite", self.run_tool(1)["error"])
        self.data, self.raw = triangle()
        self.raw = self.raw[:12] + bytes(12) + self.raw[24:]
        self.assertIn("normal", self.run_tool(1)["error"])
        self.data, self.raw = triangle()
        self.raw = self.raw[:84] + struct.pack("<3H", 0,1,1) + self.raw[90:]
        self.assertIn("degenerate", self.run_tool(1)["error"])

    def test_texture_checks(self):
        self.data["materials"][0]["pbrMetallicRoughness"]["roughnessFactor"] = 2
        self.assertIn("material factor", self.run_tool(1)["error"])
        self.data, self.raw = triangle()
        self.raw = self.raw[:92] + bytes(8) + self.raw[100:]
        self.assertIn("PNG", self.run_tool(1)["error"])
        self.data, self.raw = triangle()
        del self.data["meshes"][0]["primitives"][0]["attributes"]["TEXCOORD_0"]
        self.assertIn("without UV", self.run_tool(1)["error"])

    def test_lod_and_collapsed_uv(self):
        self.data["nodes"].append({"mesh": 0})
        self.data["nodes"][1]["extensions"] = {"MSFT_lod": {"ids":[2]}}
        self.raw = self.raw[:80] + bytes(2) + self.raw[82:]
        report = self.run_tool()
        self.assertEqual(report["features"]["lod"], [{"node":1, "levels":[2]}])
        self.assertEqual(report["primitives"][0]["collapsed_uv_triangles"], 1)
        self.assertEqual(report["status"], "warning")

    def test_nonindexed_and_warnings(self):
        prim = self.data["meshes"][0]["primitives"][0]
        del prim["indices"], prim["attributes"]["NORMAL"]
        report = self.run_tool()
        self.assertEqual(report["status"], "warning")
        self.assertEqual(report["warnings"], ["missing normals"])
        self.assertEqual(report["triangles"], 1)


if __name__ == "__main__":
    unittest.main()
