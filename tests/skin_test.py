"""Check the real GLB -> pack -> SDK path with independently known positions."""
import math
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / 'tools'))
import assets
import skin


def arm(bad=''):
    blob, views, accessors = bytearray(), [], []

    def store(rows, shape, kind=5126, normalized=False):
        blob.extend(bytes(-len(blob) % 4))
        payload = b''.join(struct.pack('<' + assets.FORMATS[kind]*assets.SHAPES[shape], *r) for r in rows)
        views.append(dict(buffer=0, byteOffset=len(blob), byteLength=len(payload)))
        blob.extend(payload)
        accessors.append(dict(bufferView=len(views)-1, count=len(rows), componentType=kind,
                              type=shape, normalized=normalized))
        return len(accessors)-1

    eye = list(assets.IDENTITY)
    fixed = eye.copy()
    fixed[12] = -2
    inverse = eye.copy()
    inverse[12] = -1
    q = math.sqrt(.5)
    attrs = dict(POSITION=store([(0,0,0), (2,0,0), (0,1,0)], 'VEC3'),
                 NORMAL=store([(q,q,0)]*3, 'VEC3'),
                 JOINTS_0=store([(0,1,0,0)]*3, 'VEC4', 5121),
                 WEIGHTS_0=store([(255,0,0,0), (0,255,0,0), (170,85,0,0)], 'VEC4', 5121, True))
    primitive = dict(attributes=attrs, indices=store([(0,), (1,), (2,)], 'SCALAR', 5123))
    nodes = [dict(name='elbow', translation=[1,0,0]), dict(name='root', translation=[2,0,0], children=[0]),
             dict(matrix=fixed, children=[1]), dict(mesh=0, skin=0, translation=[123,456,789])]
    rig = dict(joints=[1,0], inverseBindMatrices=store([eye, inverse], 'MAT4'))
    times = store([(0,), (2,)], 'SCALAR')
    rotation = store([(0,0,0,1), (0,0,q,q)], 'VEC4')
    step = store([(2,0,0), (2,3,0)], 'VEC3')
    scale = store([(0,0,0), (1,1,1), (1,0,0), (0,0,0), (2,1,1), (0,0,0)], 'VEC3')
    bend = dict(name='bend', channels=[dict(sampler=0, target=dict(node=0, path='rotation')),
                                      dict(sampler=1, target=dict(node=1, path='translation'))],
                samplers=[dict(input=times, output=rotation), dict(input=times, output=step, interpolation='STEP')])
    stretch = dict(name='stretch', channels=[dict(sampler=0, target=dict(node=1, path='scale'))],
                   samplers=[dict(input=times, output=scale, interpolation='CUBICSPLINE')])
    if bad == 'weights':
        attrs['WEIGHTS_0'] = store([(0,0,0,0)]*3, 'VEC4')
    if bad == 'joint':
        attrs['JOINTS_0'] = store([(0,2,0,0)]*3, 'VEC4', 5121)
    if bad == 'time':
        bend['samplers'][0]['input'] = store([(1,), (1,)], 'SCALAR')
    if bad == 'cycle':
        nodes[0]['children'] = [2]
    if bad == 'bind':
        rig['inverseBindMatrices'] = store([eye, [0]*16], 'MAT4')
    if bad == 'rotation':
        bend['samplers'][0]['output'] = store([(0,0,0,0)]*2, 'VEC4')
    if bad == 'extra':
        attrs['WEIGHTS_1'] = attrs['WEIGHTS_0']
    if bad == 'duplicate':
        bend['channels'].append(bend['channels'][0])
    data = dict(asset=dict(version='2.0'), nodes=nodes, scenes=[dict(nodes=[2,3])],
                buffers=[dict(byteLength=len(blob))], bufferViews=views, accessors=accessors,
                skins=[rig], animations=[bend, stretch], meshes=[dict(primitives=[primitive])])
    return assets.glb_bytes(data, blob)


class SkinTests(unittest.TestCase):
    def test_bad_data(self):
        for case in ('weights', 'joint', 'time', 'cycle', 'bind', 'rotation', 'extra', 'duplicate'):
            with self.subTest(case=case), self.assertRaises(ValueError):
                skin.compile_skin(arm(case), 'models/arm.glb')

    def test_playback(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            (root/'models').mkdir()
            (root/'models/arm.glb').write_bytes(arm())
            subprocess.run([sys.executable, '-B', ROOT/'tools/skin.py', '--project', root,
                            '--source', 'models/arm.glb'], check=True)
            manifest = root/'assets/arm/manifest.json'
            packed = manifest.read_bytes()
            skin.pack(root, 'models/arm.glb')
            self.assertEqual(packed, manifest.read_bytes())
            corrupt = root/'bad'
            for subdir in ('models', 'assets'):
                shutil.copytree(root/subdir,corrupt/subdir)
            binary = corrupt/'assets/arm/geometry.bin'
            data = bytearray(binary.read_bytes())
            data[-1] ^= 1
            binary.write_bytes(data)
            subprocess.run(['dotnet', 'run', '--project', ROOT/'tests/Skin', '-c', 'Release',
                            '--', root, corrupt], check=True)


if __name__ == '__main__':
    unittest.main()
