"""Run after tests/showcase.py. No decision or asset in the release is modified."""
from pathlib import Path
import shutil
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT/'tools'))
import asset_review as audit


class RackReview(unittest.TestCase):
    def test_decision_is_for_exact_bundle(self):
        proof = audit.evidence(ROOT/'samples/depot', audit.PLAYER, audit.REVIEW)
        original = audit.report(proof)
        self.assertEqual(original['decision'], {'status':'pending'})
        decision = dict(fingerprint=original['fingerprint'], reviewer='test', note='fixture',
                        status='changes_requested')
        self.assertEqual(audit.report(proof, decision)['decision'], decision)
        for key in ('contract','shots','tools','files','sidecar'):
            with self.subTest(key=key), self.assertRaisesRegex(ValueError, 'stale decision'):
                audit.report({**proof, key:None}, decision)
        for key in ('status','reviewer','note'):
            with self.subTest(key=key), self.assertRaises(ValueError):
                audit.report(proof, {**decision, key:' '})

    def test_tampering(self):
        with tempfile.TemporaryDirectory() as folder:
            temp = Path(folder)
            cases = [(ROOT/'samples/depot', 'source', audit.FILES),
                     (audit.PLAYER, 'player', (*audit.FILES[2:], 'build.json')),
                     (audit.REVIEW, 'shots', ('showcase.json', *(f'depot-{name}.png' for name in audit.SHOTS)))]
            for root, group, names in cases:
                for name in names:
                    path = temp/group/name
                    path.parent.mkdir(parents=True, exist_ok=True)
                    shutil.copyfile(root/name, path)
            for group, name in [('source',audit.FILES[0]), ('source',audit.FILES[1]),
                                ('player',audit.FILES[2]), ('player',audit.FILES[3]),
                                ('shots','depot-zoom-75.png')]:
                with self.subTest(name=name):
                    path = temp/group/name
                    data = path.read_bytes()
                    path.write_bytes(data+b'!')
                    with self.assertRaisesRegex(ValueError,'mismatch|stale capture'):
                        audit.evidence(temp/'source', temp/'player', temp/'shots')
                    path.write_bytes(data)
            audit.evidence(temp/'source', temp/'player', temp/'shots')


if __name__ == '__main__':
    unittest.main()
