"""Small non-executable bundle fixtures. No player, profile or distribution required."""
from pathlib import Path
import os
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1]/"tools"))
import channel as ch


def put(root, name, data):
    path = root/name
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)
    return path


class ChannelTests(unittest.TestCase):
    def setUp(self):
        work = ch.safe_folder(ch.ROOT/".work", create=True)
        tmp = tempfile.TemporaryDirectory(dir=work, prefix="channel-test-")
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.enterContext(patch.object(ch, "CHANNELS", self.root/"channels"))
        self.a = self.root/"Forge-0.1.0"
        self.b = self.root/"Forge-0.2.0"
        for folder in (self.a, self.b):
            put(folder, "Studio/forge.exe", b"fixture, not an actual program")
            put(folder, "Depot/ForgePlayer.exe", folder.name.encode())
            put(folder, "Studio/.forge/sessions/comparison/session.json", b'{"tick":23}')
        put(self.a, "Studio/obsolete.txt", b"removed")
        put(self.b, "Depot/Новый каталог/notes.txt", b"added")

    def prepare(self):
        info = ch.prepare(self.a, self.b)
        self.cid = info["channel"]
        self.sandbox = Path(info["root"])
        self.pointer = self.sandbox/"current.json"
        return info

    def status(self):
        return ch.operate(self.cid, "status")

    def test_delta_profiles_and_rollback(self):
        originals = [ch.inventory(folder) for folder in (self.a, self.b)]
        info = self.prepare()
        self.assertEqual((info["changed"], info["removed"]), (2, 1))
        self.assertEqual(ch.files(self.sandbox/"delta/files"),
                         ["Depot/ForgePlayer.exe", "Depot/Новый каталог/notes.txt"])
        self.assertLess(info["payloadBytes"], info["targetBytes"])
        old = self.status()
        put(Path(old["sessions"]), "player/session.json", b'{"tick":40}')
        ch.operate(self.cid, "apply")
        new = self.status()
        self.assertEqual(new["version"], "0.2.0")
        self.assertEqual(ch.inventory(Path(new["bundle"])), originals[1])
        new_session = Path(new["sessions"])/"player/session.json"
        self.assertEqual(new_session.read_bytes(), b'{"tick":40}')
        new_session.write_bytes(b'{"tick":73}')
        ch.operate(self.cid, "rollback")
        back = self.status()
        self.assertEqual(back["version"], "0.1.0")
        self.assertEqual(ch.inventory(Path(back["bundle"])), originals[0])
        self.assertEqual((Path(back["sessions"])/"player/session.json").read_bytes(), b'{"tick":40}')
        saved = self.sandbox/"backups"/back["previous"]["backup"]/"sessions/player/session.json"
        self.assertEqual(saved.read_bytes(), b'{"tick":73}')
        self.assertEqual(len({old["profile"], new["profile"], back["profile"]}), 3)
        self.assertEqual(originals, [ch.inventory(folder) for folder in (self.a, self.b)])

    def test_busy_directory(self):
        self.prepare()
        original = self.pointer.read_bytes()
        busy = PermissionError('temporary lock')
        busy.winerror = 5
        rename = Path.rename
        with patch.object(ch.time, "sleep") as pause:
            with patch.object(Path, "rename", side_effect=busy):
                with self.assertRaises(PermissionError):
                    ch.operate(self.cid, "apply")
            self.assertEqual(pause.call_count, 6)
            self.assertEqual(self.pointer.read_bytes(), original)
            attempts = []
            def transient(src, dest):
                attempts.append(dest)
                if len(attempts) == 1:
                    raise busy
                return rename(src, dest)
            with patch.object(Path, "rename", transient):
                ch.operate(self.cid, "apply")
            self.assertEqual(len(attempts), 2)
        self.assertEqual(self.status()["version"], "0.2.0")

    def test_rehearsal_and_state_machine(self):
        data = ch.rehearse(self.a, self.b)
        self.assertEqual(data["apply"]["version"], "0.2.0")
        self.assertEqual(data["rollback"]["version"], "0.1.0")
        self.cid = data["channel"]
        with self.assertRaises(ValueError):
            ch.operate(self.cid, "rollback")
        ch.operate(self.cid, "apply")
        with self.assertRaises(ValueError):
            ch.operate(self.cid, "apply")

    def test_corruption_and_added_files_leave_pointer_intact(self):
        self.prepare()
        original = self.pointer.read_bytes()
        for name in ("delta/files/Depot/ForgePlayer.exe", "delta/index.json",
                     "catalog/0.2.0.json", "versions/0.1.0/Studio/forge.exe"):
            path = self.sandbox/name
            saved = path.read_bytes()
            path.write_bytes(b"bad")
            with self.assertRaises(ValueError, msg=name):
                ch.operate(self.cid, "apply")
            self.assertEqual(self.pointer.read_bytes(), original)
            path.write_bytes(saved)
        put(self.sandbox, "delta/files/extra.bin", b"unexpected")
        with self.assertRaises(ValueError):
            ch.operate(self.cid, "apply")
        self.assertEqual(self.pointer.read_bytes(), original)
        self.assertEqual(self.status()["version"], "0.1.0")

    def test_interruption_before_atomic_replace_allows_retry(self):
        self.prepare()
        for action in ("apply", "rollback"):
            original = self.pointer.read_bytes()
            with patch.object(ch.os, "replace", side_effect=InterruptedError("interrupted")):
                with self.assertRaises(InterruptedError):
                    ch.operate(self.cid, action)
            self.assertEqual(self.pointer.read_bytes(), original)
            self.assertTrue(self.status()["verified"])
            ch.operate(self.cid, action)
        self.assertEqual(self.status()["version"], "0.1.0")

    def test_corrupt_backup_prevents_rollback(self):
        self.prepare()
        result = ch.operate(self.cid, "apply")
        original = self.pointer.read_bytes()
        backup = self.sandbox/"backups"/result["backup"]["backup"]
        put(backup, "sessions/comparison/session.json", b"damaged")
        with self.assertRaises(ValueError):
            ch.operate(self.cid, "rollback")
        self.assertEqual(self.pointer.read_bytes(), original)

    def test_path_rejection_and_corrupt_pointer(self):
        for bad in ("..", "aux.txt", "a:b", "end.", "a\\b", "/", "bad ", "nul", "x\n"):
            with self.assertRaises(ValueError):
                ch.component(bad)
        for cid in ("../escape", "", "0123", "C:\\", "g"*16):
            with self.assertRaises(ValueError):
                ch.operate(cid, "apply")
        with self.assertRaises(ValueError):
            ch.bundle(ch.ROOT/"samples/Forge-0.1.0")
        with self.assertRaises(ValueError):
            ch.prepare(self.b, self.a)
        self.prepare()
        self.pointer.write_bytes(b"{}")
        with self.assertRaises((ValueError, KeyError)):
            self.status()

    def test_links_and_exclusive_writer(self):
        # Hard links need no Windows symlink privilege. Both names live in this fixture.
        os.link(self.b/"Studio/forge.exe", self.root/"hardlink.bin")
        with self.assertRaises(ValueError):
            ch.prepare(self.a, self.b)
        (self.root/"hardlink.bin").unlink()
        self.prepare()
        with ch.locked(self.cid), self.assertRaises(OSError):
            ch.operate(self.cid, "apply")
        try:
            (self.sandbox/"redirect").symlink_to(self.a, target_is_directory=True)
        except OSError:
            # Even without symlink privileges the live tree rejects a second hard link.
            os.link(self.a/"Studio/forge.exe", self.sandbox/"redirect")
        with self.assertRaises(ValueError):
            ch.operate(self.cid, "apply")


if __name__ == "__main__":
    unittest.main()
