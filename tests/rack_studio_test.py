"""Verify an isolated copy of a rack_studio review. Never change the actual decision."""
import argparse
import copy
import json
from pathlib import Path
import shutil
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0,str(ROOT/'tools'))
import rack_studio as studio

REVIEW = ROOT/'out/rack-studio'


class ReviewTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        temp = tempfile.TemporaryDirectory()
        cls.addClassCleanup(temp.cleanup)
        cls.root = Path(temp.name)/'review'
        shutil.copytree(REVIEW,cls.root)
        cls.report = studio.verify(cls.root)
        cls.proof = json.loads((cls.root/'package/build-proof.json').read_bytes())

    def test_views(self):
        shots = self.report['evidence']['shots']
        self.assertEqual(len(shots),18)
        for width,height in studio.SIZES:
            group = [s for s in shots if s['width']==width and s['height']==height]
            self.assertEqual(len(group),9)
            self.assertEqual({s['lod'] for s in group},{0,1})
            self.assertEqual({s['light'] for s in group},{'day','dusk','night'})
            self.assertEqual({s['angle'] for s in group},{0,35,90,180,270})
            for shot in group:
                for point in shot['pixels'].values():
                    self.assertGreater(point['count'],0)
                    self.assertTrue(0<=point['x']<width and 0<=point['y']<height)
        self.assertEqual(self.report['evidence']['build']['review_status'],'pending')
        self.assertEqual(self.report['decision'],dict(status='pending'))
        self.assertFalse((self.root/'player/.forge').exists())
        self.assertFalse((self.root/'player/models').exists())

    def test_damage(self):
        for file in ('art/rack.blend','art/rack.prop.json','player/Game.dll','player/assets/rack/geometry.bin',
                     'package/models/rack.glb','package/build-proof.json','near-1920.png','back-2560.png','index.html'):
            with self.subTest(file=file):
                path = self.root/file
                raw = path.read_bytes()
                try:
                    path.write_bytes(raw+b'!')
                    with self.assertRaisesRegex(ValueError,'contents changed'):
                        studio.verify(self.root)
                finally:
                    path.write_bytes(raw)
        self.assertEqual(studio.verify(self.root),self.report)

    def test_placement(self):
        for expected, change in (
                ('volume',lambda data:data['bounds'].update(collisions=[])),
                ('collision',lambda data:data['bounds']['collisions'][0].update(max=[.51,1.74,.48])),
                ('pivot',lambda data:data['bounds'].update(base_center=[.1,0,0])),
                ('socket',lambda data:data['levels'][0]['boxes']['tier.2'].__setitem__(1,.9)),
                ('adjacent',lambda data:data['bounds']['interactions'][0].update(position=[-.8,0,0]))):
            model = copy.deepcopy(self.proof)
            change(model)
            with self.subTest(expected=expected), self.assertRaisesRegex(ValueError,expected):
                studio.layout(model)

    def test_review_is_external(self):
        decision = dict(status='changes_requested',reviewer='test',note='test only',
                        fingerprint=self.report['fingerprint'])
        self.assertEqual(studio.verify(self.root,decision)['decision'],decision)
        with self.assertRaisesRegex(ValueError,'stale decision'):
            studio.verify(self.root,dict(decision,fingerprint='stale'))
        self.assertEqual(studio.verify(self.root),self.report)


if __name__=='__main__':
    args = argparse.ArgumentParser(description=__doc__)
    args.add_argument('--review',type=Path,default=REVIEW)
    config,extra = args.parse_known_args()
    REVIEW = config.review
    unittest.main(argv=[sys.argv[0],*extra])
