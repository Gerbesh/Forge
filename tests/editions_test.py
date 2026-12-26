"""Edition checks with tiny, deliberately non-executable files. Never launch them."""
import hashlib
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]/"tools"))
import editions as ed
import export_editions

ch = ed.ch
dn = ed.distribution_notices


def fixture(root, name):
    folder = root/name
    folder.mkdir()
    pe = b"MZ" + bytes(58) + (64).to_bytes(4, "little") + b"PE\x00\x00\x64\x86"
    for binary in ed.MODULES.values():
        (folder/binary).write_bytes(pe)
    (folder/"forge_modules.dll").write_bytes(pe)
    for value in ("ForgePlayer.dll", "Game.dll", "Forge.SDK.dll"):
        (folder/value).parent.mkdir(exist_ok=True)
        (folder/value).write_bytes(b"fixture")
    for value in ("ui/order.json", "materials/lighting.json", "localization/ru.json", "localization/en.json",
                  "ForgePlayer.runtimeconfig.json"):
        (folder/value).parent.mkdir(exist_ok=True)
        ch.write(folder/value, {})
    deps = folder/"ForgePlayer.deps.json"
    ch.write(deps, {"runtimeTarget": {"name": ".NETCoreApp,Version=v10.0/win-x64"},
                    "libraries": {f"runtimepack.{p}/10.0.0": {} for p in dn.RUNTIME_FILES}})
    notices = folder/"notices"
    notices.mkdir()
    (notices/dn.FORGE).write_bytes((ch.ROOT/"LICENSE").read_bytes())
    for notice in dn.RUST_FILES:
        (notices/notice).write_bytes(b"fixture")
    for package, names in dn.RUNTIME_FILES.items():
        for notice in names:
            (notices/f"{package}-{notice}").write_bytes(b"fixture")
    ch.write(notices/dn.INDEX, dn.component_index(notices, deps))
    (folder/"game.toml").write_text(f'[game]\nid="{name.lower()}"\nversion="0.3.0"\nengine="0.3.0"\n')
    files = ch.inventory(folder)
    contract = ed.contract(folder, files)
    ch.write(folder/"build.json", {"development": False, "project": name.lower(), "exe": "ForgePlayer.exe",
                                   "files": len(files) + 1, "contract": contract,
                                   "noticesSha256": ch.digest(notices/dn.INDEX).upper()})
    if name == "Depot":
        saved = root/"Studio/.forge/sessions/comparison"
        saved.mkdir(parents=True)
        ch.write(saved/"session.json", {"name": "comparison", "data": "{}", "contract": contract,
                                        "hash": hashlib.sha256(b"{}").hexdigest().upper()})


class Editions(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory(dir=ch.safe_folder(ch.ROOT/".work", create=True), prefix="edition-")
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        # The real locked crates are checked separately by notices_test.py.
        self.enterContext(patch.object(dn.notices, "verify_rust"))
        self.enterContext(patch.object(ch, "CHANNELS", self.root/"channels"))
        self.source = self.root/"Forge-0.3.0"
        self.source.mkdir()
        for name in ("Depot", "Cleanup", "Orbit"):
            fixture(self.source, name)

    def prepare(self):
        result = ed.prepare(self.source)
        self.channel = result["channel"]
        self.sandbox = Path(result["root"])
        self.pointer = self.sandbox/"current.json"

    def test_full_with_orbit_and_localized_addon(self):
        before = ch.inventory(self.source)
        data = ed.rehearse(self.source)
        self.assertEqual(ch.inventory(self.source), before)
        self.assertEqual(data["sequence"], ["Demo", "Full", "Full+aurora", "Full", "Demo"])
        self.assertEqual(data["smoke"], [])
        packages = Path(data["root"])/"packages"
        for kind, members in (("Demo", {"Depot"}), ("Full", {"Depot", "Cleanup", "Orbit"}),
                              ("Playtest", {"Cleanup"}), ("aurora", {"DepotAurora"})):
            entry = ch.read(packages/kind/"manifest.json")
            self.assertEqual(set(entry["players"]), members)
            self.assertFalse(entry["development"])
            self.assertTrue(all("Studio" not in name.split("/") for name in ch.files(packages/kind)))
            for player in entry["players"].values():
                self.assertIn("notices/Forge-LICENSE.txt", player["licenses"])
        game = packages/"aurora/players/DepotAurora"
        self.assertEqual(ch.read(game/"ui/order.json")["light"], "aurora")
        self.assertEqual(len(ch.read(game/"materials/lighting.json")["aurora"]), 8)
        for language in ("ru", "en"):
            self.assertTrue(ch.read(game/f"localization/{language}.json")["aurora"])
        self.assertNotEqual(ch.read(game/"build.json")["contract"], ch.read(self.source/"Depot/build.json")["contract"])

    def test_export_checks_previously_prepared_players(self):
        data = ed.rehearse(self.source)
        report = self.root/"report.json"
        ch.write(report, data)
        (self.root/".work").mkdir()
        (self.root/"out").mkdir()
        with patch.object(ch, "ROOT", self.root):
            with patch.object(dn.notices, "verify_rust", side_effect=ValueError("Stale Rust inventory")):
                with self.assertRaisesRegex(ValueError, "Stale Rust"):
                    export_editions.export(report)
                self.assertEqual(list((self.root/"out").iterdir()), [])
            self.assertEqual(len(export_editions.export(report)["packages"]), 4)

    def test_preflight_has_no_side_effects(self):
        for args in (("linux-x64", []), ("windows-x64", ["studio"]), ("windows-arm64", ["wgpu"])):
            with self.assertRaises(ValueError):
                ed.prepare(self.source, *args)
        (self.source/"Depot/forge_renderer.dll").write_bytes(b"MZ" + bytes(70))
        with self.assertRaisesRegex(ValueError, "x64"):
            ed.prepare(self.source)
        self.assertFalse(ch.CHANNELS.exists())

    def test_changed_notice_stops_preflight(self):
        for name in ("RUST-NOTICES.txt", dn.INDEX, "microsoft.windowsdesktop.app.runtime.win-x64-LICENSE"):
            path = self.source/"Depot/notices"/name
            original = path.read_bytes()
            path.write_bytes(b"corrupt")
            with self.subTest(name=name), self.assertRaisesRegex(ValueError, "(?i)notice"):
                ed.prepare(self.source)
            path.write_bytes(original)
        self.assertFalse(ch.CHANNELS.exists())

    def test_runtime_identity_stops_preflight(self):
        path = self.source/"Depot/ForgePlayer.deps.json"
        data = ch.read(path)
        key = next(iter(data["libraries"]))
        data["libraries"][key.replace("/10.0.0", "/10.0.1")] = data["libraries"].pop(key)
        path.write_bytes(ch.canonical(data))
        with self.assertRaisesRegex(ValueError, "runtime"):
            ed.prepare(self.source)
        self.assertFalse(ch.CHANNELS.exists())

    def test_no_local_reports_in_templates(self):
        import build
        source = self.root / "samples/test/assets"
        source.mkdir(parents=True)
        for name in ("local.DMP", "local.dmp.part", "local.crash.json", "local.crash.json.1.tmp",
                     "run.Telemetry.json", "local.telemetry.json.1.tmp", "data.json"):
            (source/name).write_text("synthetic test marker")
        templates = self.root / "templates"
        with patch.object(build, "root", self.root):
            build.copy_template("test", templates)
            target = templates / "test/assets"
            self.assertEqual(list(target.iterdir()), [target/"data.json"])
            stale = target / "stale.run.telemetry.json"
            stale.write_text("preserve")
            with self.assertRaisesRegex(ValueError, "Move local reports"):
                build.copy_template("test", templates)
            self.assertEqual(stale.read_text(), "preserve")
            self.assertEqual(len(list(source.iterdir())), 7)

    def test_no_local_diagnostics_in_editions(self):
        for name in ("local.DMP", "local.dmp.part", "local.crash.json", "local.crash.json.1.tmp",
                     "run.telemetry.json", "local.telemetry.json.1.tmp"):
            with self.subTest(name=name):
                artifact = self.source/"Depot"/"ui"/name
                artifact.write_bytes(b"synthetic test marker")
                with self.assertRaisesRegex(ValueError, "Development"):
                    ed.prepare(self.source)
                artifact.unlink()
                self.assertFalse(ch.CHANNELS.exists())

    def test_no_studio_rights(self):
        folder = self.source/"Depot"
        meta = ch.read(folder/"build.json")
        meta["development"] = True
        (folder/"build.json").write_bytes(ch.canonical(meta))
        with self.assertRaisesRegex(ValueError, "Development"):
            ed.prepare(self.source)
        (folder/"forge.exe").write_bytes(b"development")
        with self.assertRaisesRegex(ValueError, "unexpected executable"):
            ed.prepare(self.source)
        self.assertFalse(ch.CHANNELS.exists())

    def test_profile_copies_and_interruption(self):
        self.prepare()
        def sessions():
            return Path(ed.operate(self.channel)["sessions"])
        original = sessions()
        (original/"progress.bin").write_bytes(b"demo")
        ed.operate(self.channel, "Full")
        full = sessions()
        self.assertEqual((full/"progress.bin").read_bytes(), b"demo")
        (full/"progress.bin").write_bytes(b"full")
        pointer = self.pointer.read_bytes()
        with patch.object(ch.os, "replace", side_effect=InterruptedError):
            with self.assertRaises(InterruptedError):
                ed.operate(self.channel, "Full+aurora")
        self.assertEqual(self.pointer.read_bytes(), pointer)
        ed.operate(self.channel, "Full+aurora")
        (sessions()/"progress.bin").write_bytes(b"dlc")
        ed.operate(self.channel, "rollback")
        self.assertEqual((sessions()/"progress.bin").read_bytes(), b"full")
        ed.operate(self.channel, "rollback")
        self.assertEqual((sessions()/"progress.bin").read_bytes(), b"demo")
        for record, expected in zip(ed.operate(self.channel)["retired"], [b"dlc", b"full"], strict=True):
            path, files = ch.check_backup(self.sandbox, record)
            self.assertEqual((path/"sessions/progress.bin").read_bytes(), expected)

    def test_invalid_upgrade_or_corruption_keeps_active_edition(self):
        self.prepare()
        before = self.pointer.read_bytes()
        for action in ("Full+aurora", "Playtest", "rollback"):
            with self.assertRaises(ValueError):
                ed.operate(self.channel, action)
        for file in ("packages/Full/manifest.json", "packages/Full/players/Depot/Game.dll",
                     "packages/Demo/players/Depot/Game.dll", "editions.json"):
            path = self.sandbox/file
            original = path.read_bytes()
            path.write_bytes(b"corrupt")
            with self.assertRaises(ValueError):
                ed.operate(self.channel, "Full")
            path.write_bytes(original)
            self.assertEqual(self.pointer.read_bytes(), before)
        profile = Path(ed.operate(self.channel)["sessions"])
        (profile/"Depot/comparison/session.json").write_bytes(b"{}")
        with self.assertRaises((ValueError, KeyError)):
            ed.operate(self.channel, "Full")
        self.assertEqual(self.pointer.read_bytes(), before)

    def test_damaged_dlc_or_backup_does_not_replace_full(self):
        self.prepare()
        ed.operate(self.channel, "Full")
        before = self.pointer.read_bytes()
        addon = self.sandbox/"packages/aurora/players/DepotAurora/materials/lighting.json"
        addon.write_bytes(b"{}")
        with self.assertRaises(ValueError):
            ed.operate(self.channel, "Full+aurora")
        backup = ch.read(self.pointer)["state"]["previous"]["stack"][-1]
        saved = self.sandbox/"backups"/backup["backup"]/"sessions/Depot/comparison/session.json"
        saved.write_bytes(b"corrupted")
        with self.assertRaises(ValueError):
            ed.operate(self.channel, "rollback")
        self.assertEqual(self.pointer.read_bytes(), before)
        self.assertEqual(ed.operate(self.channel)["edition"], "Full")


if __name__ == "__main__":
    unittest.main()
