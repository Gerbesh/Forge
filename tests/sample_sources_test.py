"""Verify the bundled samples' source registry without a GPU or a player executable."""
import json
from pathlib import Path
import shutil
import sys
import tempfile
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import sample_sources as sample

ch = sample.ch


class Registry(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        temp = tempfile.TemporaryDirectory(dir=ch.safe_folder(ch.ROOT / ".work", create=True))
        cls.addClassCleanup(temp.cleanup)
        cls.root = Path(temp.name)
        studio = cls.root / "Studio"
        for name in sample.GAMES:
            source = ch.ROOT / "samples" / name.lower()
            player = cls.root / name
            template = studio / "templates" / name.lower()
            for dest in (player, template, studio if name == "Depot" else studio / name.lower()):
                dest.mkdir(parents=True, exist_ok=True)
                for area in sample.editions.AREAS:
                    if (source / area).is_dir():
                        shutil.copytree(source / area, dest / area)
            if name == "Depot":
                shutil.copytree(source / "models", template / "models")
            shutil.copyfile(source / "game.toml", player / "game.toml")
            for lib in ("Game.dll", "Forge.SDK.dll", "forge_core.dll", "forge_renderer.dll", "forge_modules.dll"):
                (player / lib).write_bytes(b"fixture")
            contract = sample.editions.contract(player, ch.inventory(player))
            ch.write(player / "build.json", dict(project=name.lower(), contract=contract, development=False))
        for folder in (*sample.GAMES, "Studio"):
            (cls.root / folder / "notices").mkdir()
            shutil.copyfile(ch.ROOT / "LICENSE", cls.root / folder / "notices/Forge-LICENSE.txt")
        cls.counts = sample.check(cls.root, create=True)

    def test_rebuild(self):
        self.assertEqual(self.counts, sample.check(self.root))
        index = (self.root / sample.INDEX).read_bytes()
        self.assertNotIn(str(ch.ROOT).encode(), index)
        games = json.loads(index)["games"]
        self.assertEqual(games["Depot"]["generated"]["rack"]["reviewStatus"], "pending")
        self.assertEqual(games["Line"]["generated"]["coast"]["outputs"], ["worlds/coast.fpg"])
        with self.assertRaises(FileExistsError):
            sample.check(self.root, create=True)
        self.assertEqual((self.root / sample.INDEX).read_bytes(), index)

    def test_modified_files(self):
        for rel in ("Studio/templates/depot/models/rack.glb", "Studio/orbit/mods/bonus.lua",
                    "Depot/assets/rack/geometry.bin", "Line/worlds/coast.fpg", "Cleanup/Game.dll",
                    "Studio/notices/Forge-LICENSE.txt", sample.INDEX):
            with self.subTest(path=rel):
                file = self.root / rel
                original = file.read_bytes()
                try:
                    file.write_bytes(b"{}")
                    with self.assertRaises(ValueError):
                        sample.check(self.root)
                finally:
                    file.write_bytes(original)

    def test_extra_file(self):
        path = self.root / "Studio/templates/cleanup/entities/extra.json"
        try:
            path.write_bytes(b"{}")
            with self.assertRaisesRegex(ValueError, "extra.json"):
                sample.check(self.root)
        finally:
            path.unlink(missing_ok=True)


if __name__ == "__main__":
    unittest.main()
