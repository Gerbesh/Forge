"""Exercise Blender's LOD convention, validation and publication without a GUI."""
import copy
import json
import os
from pathlib import Path
import shutil
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0,str(ROOT/'tools'))
import assets
import blender_prop as prop
import make_rack


def mock_export(binary, command, path, scene=None):
    if command=='seed':
        path.write_bytes(b'fake blend for unit tests')
        return
    # Equivalent Blender layout with the detailed and reduced objects in the same scene.
    data, blob = assets.parse_glb(make_rack.source())
    del data['extensionsUsed']
    for i, node in enumerate(data['nodes']):
        node.pop('extensions',None)
        node['name'] += '.LOD'+str(i//3)
    data['scenes'][0]['nodes'] = list(range(6))
    path.write_bytes(assets.glb_bytes(data,blob))
    path.with_suffix('.json').write_bytes(assets.canonical(dict(objects=sorted(n['name'] for n in data['nodes']))))


class PropTests(unittest.TestCase):
    def setUp(self):
        batch = patch.object(prop,'blender',mock_export)
        batch.start()
        self.addCleanup(batch.stop)
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        prop.stage(self.root/'art',prop.seed,None)
        self.recipe = self.root/'art/rack.prop.json'
        self.spec = prop.rules(self.recipe)

    def test_round_trip(self):
        out = self.root/'built'
        result = prop.stage(out, prop.build, None, self.recipe)
        self.assertEqual(result['triangles'],[3752,552])
        self.assertEqual(result['review_status'],'pending')
        self.assertEqual((out/'models/rack.glb').read_bytes(), make_rack.source())
        self.assertEqual((out/'assets/rack/geometry.bin').read_bytes(),
                         (ROOT/'samples/depot/assets/rack/geometry.bin').read_bytes())
        with self.assertRaisesRegex(ValueError,'already exists'):
            prop.stage(out, prop.build, None, self.recipe)
        self.assertEqual(prop.digest(out/'build-proof.json'), result['evidence'])

    def test_failed_checks_leave_no_partial_model(self):
        bad = [
            ('palette names',lambda s:s['palette'].pop('Rubber')),
            ('incorrect paint',lambda s:s['palette'].update(Ocean='#FF0000')),
            ('packed byte',lambda s:s.update(packed_bytes_limit=1024)),
            ('LOD1 triangle',lambda s:s.update(triangle_limits=[4000,400])),
            ('LOD parts',lambda s:s['parts'].pop()),
            ('size outside',lambda s:s['placement'].update(expected_size=[1,1,1])),
            ('inside collision',lambda s:s['placement']['interaction_points'][0].update(position=[0,1,0])),
            ('missing placement',lambda s:s['placement'].update(pivot='center')),
            ('rights',lambda s:s.update(rights='')),
            ('recipe name',lambda s:s.update(name='../escape'))
        ]
        for message, change in bad:
            with self.subTest(message=message):
                spec = copy.deepcopy(self.spec)
                change(spec)
                self.recipe.write_bytes(assets.canonical(spec))
                with self.assertRaisesRegex(ValueError,message):
                    prop.stage(self.root/'built',prop.build,None,self.recipe)
                self.assertFalse((self.root/'built').exists())
                self.assertEqual((self.root/'art/rack.blend').read_bytes(),b'fake blend for unit tests')

    def test_swapped_shelves_fail_even_with_equal_total_bounds(self):
        def swap(binary,command,path,scene):
            mock_export(binary,command,path,scene)
            data, blob = assets.parse_glb(path.read_bytes())
            a,b = data['nodes'][3],data['nodes'][4]
            a['name'],b['name'] = b['name'],a['name']
            path.write_bytes(assets.glb_bytes(data,blob))
        with patch.object(prop,'blender',swap), self.assertRaisesRegex(ValueError,'part bounds'):
            prop.stage(self.root/'built',prop.build,None,self.recipe)

    def test_incomplete_or_duplicate_definition(self):
        self.recipe.write_text('{"schema":1,"schema":1}')
        with self.assertRaisesRegex(ValueError,'duplicate'):
            prop.rules(self.recipe)
        self.recipe.write_bytes(assets.canonical(self.spec))
        self.recipe.with_name('rack.blend').unlink()
        with self.assertRaisesRegex(ValueError,'missing local'):
            prop.stage(self.root/'built',prop.build,None,self.recipe)


@unittest.skipUnless(os.environ.get('FORGE_BLENDER') or shutil.which('blender'), 'Blender not configured')
class BlenderIntegration(unittest.TestCase):
    def test_native_export_twice(self):
        with tempfile.TemporaryDirectory(prefix='Forge 3D ') as temp:
            art = Path(temp)/'source'
            prop.stage(art,prop.seed,None)
            recipe = art/'rack.prop.json'
            original = prop.digest(art/'rack.blend')
            a,b = [prop.stage(Path(temp)/name,prop.build,None,recipe) for name in ('one','two')]
            self.assertEqual(a,b)
            self.assertEqual(prop.digest(art/'rack.blend'),original)
            self.assertEqual(a['triangles'],[3752,552])
            proof = json.loads((Path(temp)/'one/build-proof.json').read_bytes())
            self.assertEqual(len(proof['blender']['objects']),6)
            self.assertIn('Blender',proof['exporter'])
            self.assertEqual(proof['inputs']['rack.blend'],original)
            self.assertEqual(set(proof['files']),{'assets/rack/manifest.json','assets/rack/geometry.bin',
                                                 'models/rack.glb','models/rack.glb.forge.json'})


if __name__ == '__main__':
    unittest.main()
