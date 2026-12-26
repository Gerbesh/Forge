"""Check the local viewer format without a GPU, browser or running session."""
import base64
import json
from pathlib import Path
import struct
import sys
import tempfile
import unittest
import zipfile
import zlib

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import frame_inspector as viewer


class InspectorTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        root = Path(tmp.name).resolve()
        self.frame = root / "frame #1"
        self.frame.mkdir()
        self.out = root / "review.html"
        self.meta = dict(frame="A-1-12", session="review", branch="A", tick=1, width=6, height=20,
                         pixels={"7": dict(x=1, y=18, count=1)}, layers=dict(version=1, width=2, height=17, hasHud=True),
                         viewport=dict(x=1, y=2, width=2, height=17), png="private.png")
        self.matrix = {f"m{r}{c}": int(r == c) for r in range(1, 5) for c in range(1, 5)}
        self.matrix["m41"] = 3
        self.actor = "courier</script><img src=x>"
        self.write_frame()
        for name in viewer.LAYERS:
            (self.frame / (name + ".png")).touch()
        self.pixel = struct.pack("<IfI4B4e", 7, .5, 0xff123456, 0, 128, 128, 255, .125, 1, 2, 4)
        with zipfile.ZipFile(self.frame / "layers.zip", "w") as archive:
            archive.writestr("0.bin", bytes(32*24))
            archive.writestr("0.hud", bytes(32))
            archive.writestr("1.bin", self.pixel + bytes(24))
            archive.writestr("1.hud", bytes([0, 1]))

    def write_frame(self):
        data = dict(metadata=self.meta, matrix=self.matrix, objects={"7": dict(entity=self.actor)})
        (self.frame / "frame.json").write_text(json.dumps(data), encoding="utf-8")

    def test_partial_strip_hud_and_escaping(self):
        viewer.build([self.frame], self.out, self.actor)
        text = self.out.read_text(encoding="utf-8")
        self.assertNotIn(self.actor, text)
        self.assertNotIn("private.png", text)
        data = json.loads(text.split('id="payload">')[1].split("</script>")[0])
        self.assertEqual(data["entity"], self.actor)
        frame, = data["frames"]
        self.assertEqual(frame["objects"]["7"]["entity"], self.actor)
        self.assertEqual(frame["images"]["light"], "frame%20%231/light.png")
        self.assertEqual(frame["inverse"][3], [-3, 0, 0, 1])
        self.assertEqual(zlib.decompress(base64.b64decode(frame["strips"][1])), self.pixel + bytes(25) + b"\x01")
        with self.assertRaises(FileExistsError):
            viewer.build([self.frame], self.out)

    def test_context_requires_matching_versions_and_escapes_text(self):
        path = self.out.parent / "source.json"
        row = dict(key=self.actor, definition="catalog/actor.json", traces={}, locations={},
                   links={"tests": [self.actor]}, dependencyCount=3)
        doc = dict(version="A"*64, mode="--context", query=self.actor, entities=[row],
                   gapCount=1, testSelection="runFullSuite", extra="do not embed")
        path.write_text(json.dumps(doc))
        for context in ({}, {"sourceVersion": "B"*64}):
            self.meta["context"] = context
            self.write_frame()
            with self.assertRaisesRegex(ValueError, "Source version"):
                viewer.build([self.frame], self.out, contexts=[path])
            self.assertFalse(self.out.exists())
        self.meta["context"] = {"sourceVersion": doc["version"]}
        self.write_frame()
        with self.assertRaisesRegex(ValueError, "duplicate source"):
            viewer.build([self.frame], self.out, contexts=[path, path])
        path.write_text(json.dumps({"context": {self.actor: doc, "file": {"mode": "--file"}}}))
        viewer.build([self.frame], self.out, contexts=[path])
        text = self.out.read_text(encoding="utf-8")
        self.assertNotIn(self.actor, text)
        self.assertNotIn("do not embed", text)
        data = json.loads(text.split('id="payload">')[1].split("</script>")[0])
        self.assertEqual(data["sources"][self.actor]["links"]["tests"], [self.actor])

    def test_no_hud(self):
        self.meta["layers"]["hasHud"] = False
        self.write_frame()
        frame = viewer.pack(self.frame, self.out.parent)
        self.assertFalse(frame["mask"])
        self.assertEqual(zlib.decompress(base64.b64decode(frame["strips"][1])), self.pixel + bytes(24))

    def test_reject_invalid_archives_before_writing(self):
        for obj, key, invalid in ((self.meta, "session", "wrong&&command"), (self.meta["viewport"], "x", -1),
                                  (self.meta["layers"], "version", 2), (self.matrix, "m22", 0)):
            previous, obj[key] = obj[key], invalid
            self.write_frame()
            with self.assertRaises(ValueError):
                viewer.build([self.frame], self.out)
            obj[key] = previous
        self.write_frame()
        with zipfile.ZipFile(self.frame / "layers.zip", "w") as archive:
            archive.writestr("0.bin", b"short")
        with self.assertRaisesRegex(ValueError, "Wrong size"):
            viewer.build([self.frame], self.out)
        self.assertFalse(self.out.exists())


if __name__ == "__main__":
    unittest.main()
