"""Run after the three native Windows targets have been built with Cargo."""
import copy
import hashlib
import json
from pathlib import Path
import shutil
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import notices as n


class RustNotices(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        temp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(temp.cleanup)
        cls.root = Path(temp.name)
        cls.out = cls.root / "inventory"
        cls.result = n.generate(cls.out)

    def test_inventory(self):
        n.verify_rust(self.out)
        pkgs = self.result["packages"]
        by_name = {f"{p['name']}-{p['version']}": p for p in pkgs}
        self.assertEqual(len(by_name), len(pkgs))
        sources = json.loads((n.SUPPLEMENTS / "manifest.json").read_bytes())
        self.assertEqual(set(sources["packages"]),
                         {key for key, p in by_name.items() if not p["license_file_found"]})
        used = set()
        for p in pkgs:
            self.assertTrue(any(x["kind"] in ("license", "upstream", "reference") for x in p["notices"]))
            for doc in p["notices"]:
                if "url" in doc:
                    self.assertRegex(doc["url"], r"^https://github\.com/[^/]+/[^/]+/blob/[0-9a-f]{40}/")
                    self.assertEqual(doc["sha256"], hashlib.sha256(doc["text"].encode()).hexdigest())
                    used.add(doc["sha256"])
        self.assertEqual(used, {f.stem for f in (n.SUPPLEMENTS / "texts").iterdir()})
        for key in ("nalgebra-macros-0.2.2", "wgpu-hal-24.0.4"):
            self.assertIn("pointer", {doc["kind"] for doc in by_name[key]["notices"]})
        self.assertTrue(by_name["wasmi-0.40.0"]["vcs_dirty"])
        self.assertIn("reference", {x["kind"] for x in by_name["hexf-parse-0.2.1"]["notices"]})

    def test_corruption(self):
        for name in ("RUST-NOTICES.txt", "rust-dependencies.json"):
            folder = self.root / ("bad-" + name)
            shutil.copytree(self.out, folder)
            (folder / name).write_bytes(b"bad")
            with self.assertRaises(ValueError):
                n.verify_rust(folder)

    def test_invalid_supplements(self):
        manifest = json.loads((n.SUPPLEMENTS / "manifest.json").read_bytes())
        key = "wgpu-hal-24.0.4"
        item = next(p for p in self.result["packages"] if p["name"] == "wgpu-hal")
        vcs = {"sha1": manifest["packages"][key]["revision"]}
        def attempt(replacement, directory=n.SUPPLEMENTS):
            changed = copy.deepcopy(manifest)
            changed["packages"][key].update(replacement)
            n.supplement(dict(item, notices=[]), vcs, changed, directory)
        for replacement in ({"checksum": "0"*64}, {"files": {}}, {"revision": "0"*40},
                            {"repo": "other/repo"}, {"files": {"LICENSE": "../x"}},
                            {"files": {"../LICENSE": "0"*64}}):
            with self.subTest(replacement=replacement), self.assertRaises(ValueError):
                attempt(replacement)
        digest = next(iter(manifest["packages"][key]["files"].values()))
        (self.root / "texts").mkdir()
        (self.root / "texts" / (digest + ".txt")).write_bytes(b"changed")
        with self.assertRaisesRegex(ValueError, "checksum"):
            attempt({"files": {"LICENSE": digest}}, self.root)

    def test_invalid_crate(self):
        package, _ = next(n.dependencies(n.ROOT / "native/core"))
        with self.assertRaisesRegex(ValueError, "checksum"):
            n.read_archive(package, "0"*64)


if __name__ == "__main__":
    unittest.main()
