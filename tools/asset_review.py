"""Rebuild Depot's rack and tie a local art decision to the exact player and shots."""
import argparse
import hashlib
import json
from pathlib import Path
import platform
import struct
import tempfile

import assets
import make_rack

ROOT = Path(__file__).resolve().parents[1]
PLAYER = ROOT / 'out/Forge-0.4.0/Depot'
REVIEW = ROOT / 'out/review-0.4.0'
FILES = ('models/rack.glb', 'models/rack.glb.forge.json',
         'assets/rack/manifest.json', 'assets/rack/geometry.bin')
SHOTS = {'day': 0, 'dusk': 0, 'night': 0, 'zoom-75': 1, 'zoom-135': 0}


def sha(data):
    return hashlib.sha256(data).hexdigest()


def require(condition, message):
    if not condition:
        raise ValueError(message)


def model_inputs(project, player):
    proof = {}
    (ROOT/'.work').mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT/'.work') as folder:
        fresh = Path(folder)
        make_rack.make(fresh)
        for name in FILES:
            data = (fresh/name).read_bytes()
            require(data == (project/name).read_bytes(), 'source mismatch: '+name)
            if name.startswith('assets/'):
                require(data == (player/name).read_bytes(), 'player mismatch: '+name)
            proof[name] = sha(data)
        manifest = json.loads((fresh/FILES[2]).read_bytes())
    require(manifest['validation'] == 'ok' and manifest['origin'] == 'Forge Depot / tools/make_rack.py',
            'model did not pass validation')
    require([manifest[k+'_sha256'] for k in ('source','sidecar','geometry')] ==
            [proof[FILES[i]] for i in (0,1,3)], 'model digest mismatch')
    lods = manifest['lods']
    require(len(lods) == 2 and all(l['primitives'] and all(p['normals'] and p['uv0']
            for p in l['primitives']) for l in lods), 'expected two LODs with normals and UV0')
    return proof, manifest


def evidence(project, player, review):
    proof, manifest = model_inputs(project, player)
    lods = manifest['lods']
    contract = json.loads((player/'build.json').read_bytes())['contract']
    demo = json.loads((review/'showcase.json').read_bytes())['depot']
    model = dict(source=manifest['source'], sourceSha256=manifest['source_sha256'],
                 geometrySha256=manifest['geometry_sha256'], reviewStatus=manifest['review_status'],
                 levelCount=len(lods), size=demo['model']['size'], triangles=[l['triangles'] for l in lods])
    # System.Text.Json emits the shortest round-trip decimals for Vector3 (float32).
    require(struct.pack('<3f', *model['size']) == struct.pack('<3f', *manifest['bounds']['size']),
            'inspector bounds mismatch')
    require(demo['model'] == model, 'stale in-game inspector')
    images = []
    for key, level in SHOTS.items():
        name = f'depot-{key}.png'
        found = [i for i in demo['captures'] if i['file'] == name]
        require(len(found) == 1, 'missing or duplicated capture: '+name)
        c = found[0]
        require(c['contract'] == contract and c['tick'] == 40 and c['lod'] == level and
                c['branch'] == 'A' and c['sha256'] == sha((review/name).read_bytes()), 'stale capture: '+name)
        if key in ('day','dusk','night'):
            require(c['design']['light'] == key, 'wrong lighting: '+name)
        images.append({k:c[k] for k in ('file','sha256','maps','worldHash','width','height','lod','tick')})
    require(len({i['worldHash'] for i in images}) == 1 and len({i['maps'] for i in images[:3]}) == 1
            and len({i['sha256'] for i in images}) == len(images), 'inconsistent captures')
    provenance = {f:sha((ROOT/f).read_bytes()) for f in ('tools/assets.py','tools/make_rack.py','LICENSE')}
    return dict(schema=1, objectId=197, contract=contract, files=proof, model=model, origin=manifest['origin'],
                tools=provenance, python=platform.python_version(), importer=assets.VERSION, shots=images,
                sidecar=manifest['sidecar'], lods=[{k:l[k] for k in ('triangles','size','sha256')} for l in lods])


def report(proof, decision=None):
    fingerprint = sha(assets.canonical(proof))
    if decision is not None:
        require(isinstance(decision, dict) and decision.get('fingerprint') == fingerprint, 'stale decision')
        require(decision.get('status') in ('approved','changes_requested') and
                all(isinstance(decision.get(k), str) and decision[k].strip() for k in ('reviewer','note')),
                'expected status, reviewer and note')
    return dict(validation='ok', fingerprint=fingerprint, evidence=proof,
                decision=decision if decision is not None else dict(status='pending'))


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--player', type=Path, default=PLAYER)
    parser.add_argument('--review', type=Path, default=REVIEW)
    parser.add_argument('--decision', type=Path)
    args = parser.parse_args()
    record = json.loads(args.decision.read_bytes()) if args.decision else None
    data = report(evidence(ROOT/'samples/depot', args.player, args.review), record)
    target = args.review/('rack-decision.json' if record is not None else 'rack-review.json')
    require(not target.is_symlink() and (args.decision is None or args.decision.resolve() != target.resolve()),
            'output must not alias an input')
    assets.publish(target, assets.canonical(data))
    print(target, data['fingerprint'], data['decision']['status'])
