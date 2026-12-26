"""Build an editable static prop into Forge staging files with a reproducible manifest."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import struct
import subprocess
import tempfile

import assets
import make_rack
from assets import canonical, check

TOOLS = Path(__file__).resolve().parent
WORKER = TOOLS/'blender_worker.py'


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def blender(executable, command, destination, scene=None, *, worker=WORKER):
    binary = executable or os.environ.get('FORGE_BLENDER') or shutil.which('blender')
    check(binary, 'Set FORGE_BLENDER or provide --blender pointing to the Blender executable')
    args = [str(binary), '--background', '--factory-startup', '--disable-autoexec', '-noaudio', '-t', '2']
    if scene:
        args.append(str(scene))
    args.extend(['--python-exit-code', '1', '--python', str(worker), '--', command, str(destination)])
    process = subprocess.run(args, cwd=destination.parent, stdin=subprocess.DEVNULL, capture_output=True,
                             timeout=180, creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
    check(process.returncode == 0 and destination.is_file(), 'Blender failed: ' +
          (process.stdout[-800:] + process.stderr[-1000:]).decode('utf-8', 'replace'))


def seed(directory, executable):
    blender(executable, 'seed', directory/'rack.blend')
    brief = dict(schema=1, name='rack', author='Forge contributors', rights='MIT',
                 concept='Three stackable steel bays with safety markings, latching totes and cartons.',
                 placement=make_rack.placement(), parts=['tier.0','tier.1','tier.2'],
                 triangle_limits=[3900,600], packed_bytes_limit=400000,
                 palette={k:f'#{rgb:06X}' for k,rgb in make_rack.PALETTE.items()})
    (directory/'rack.prop.json').write_text(json.dumps(brief, indent=2)+'\n', encoding='utf-8')
    return dict(recipe='rack.prop.json', source='rack.blend')


def rules(file):
    def unique(entries):
        result = dict(entries)
        check(len(entries) == len(result), 'duplicate recipe field')
        return result
    spec = json.loads(file.read_text(encoding='utf-8-sig'), object_pairs_hook=unique)
    check(isinstance(spec,dict) and set(spec)=={'schema','name','author','rights','concept','placement','parts',
          'triangle_limits','packed_bytes_limit','palette'} and spec['schema']==1, 'expected a v1 prop recipe')
    check(all(isinstance(spec[k],str) and spec[k].strip() for k in ('author','rights','concept','name')),
          'expected a concept, author and rights statement')
    name = spec['name']
    check(re.fullmatch('[a-z][a-z0-9_-]*', name) and file.name == name+'.prop.json', 'invalid recipe name')
    parts, limits = spec['parts'], spec['triangle_limits']
    check(isinstance(parts,list) and parts and all(isinstance(s,str) and s.strip() for s in parts)
          and len(set(parts))==len(parts), 'expected unique part names')
    check(isinstance(limits,list) and 2 <= len(limits) <= 8 and
          all(type(n) is int and n>0 for n in limits), 'expected 2 to 8 positive triangle limits')
    assets.integer(spec['packed_bytes_limit'], 'packed byte limit', 1)
    palette = spec['palette']
    check(isinstance(palette,dict) and palette and all(k.strip() and isinstance(v,str) and
          re.fullmatch('#[0-9a-fA-F]{6}', v) for k,v in palette.items()), 'expected named #RRGGBB colours')
    bounds = spec['placement']
    check(isinstance(bounds,dict) and bounds.get('pivot')=='base_center' and
          all(k in bounds for k in ('expected_size','collisions','interaction_points')), 'missing placement rules')
    return spec


def group_lods(raw, inventory, spec):
    """Turn Blender's named root meshes into parallel MSFT_lod chains."""
    data, binary = assets.parse_glb(raw)
    nodes = data['nodes']
    levels = len(spec['triangle_limits'])
    parts = spec['parts']
    expected = {f'{part}.LOD{level}' for part in parts for level in range(levels)}
    check(len(data['scenes']) == 1 and sorted(data['scenes'][0]['nodes']) == list(range(len(nodes))) and
          all('mesh' in node and not node.get('children') for node in nodes), 'expected independent root meshes')
    mapping = {node['name']:i for i,node in enumerate(nodes)}
    check(set(mapping)==expected and len(nodes)==len(expected) and inventory==sorted(expected),
          'LOD parts mismatch: '+str(sorted(set(mapping)^expected)))
    check(not data.get('extensionsUsed'), 'unsupported glTF extensions: '+str(data.get('extensionsUsed')))
    roots = []
    for part in parts:
        ids = [mapping[f'{part}.LOD{i}'] for i in range(levels)]
        roots.append(ids[0])
        for node in ids:
            nodes[node]['name'] = part
        nodes[ids[0]]['extensions'] = {'MSFT_lod': {'ids':ids[1:]}}
    data['scenes'][0]['nodes'] = roots
    data['extensionsUsed'] = ['MSFT_lod']
    return assets.glb_bytes(data, binary)


def part_bounds(geometry, stream, part):
    # A swapped shelf can keep the *aggregate* box intact but break a modular instance.
    points = []
    for p in stream['primitives']:
        if p['part'] == part:
            base = stream['offset'] + p['vertex_offset']
            points.extend(struct.unpack_from('<3f', geometry, base+32*i) for i in range(p['vertices']))
    check(points, 'missing geometry for '+part)
    return [f(axis) for f in (min,max) for axis in zip(*points)]


def audit(manifest, geometry, spec):
    palette = spec['palette']
    mats = manifest['materials']
    check(len(mats)==len(palette) and {m['name'] for m in mats}==set(palette), 'palette names mismatch')
    for m in mats:
        key = m['name']
        rgb = assets.linear_rgb(int(palette[key][1:],16))
        check(all(abs(a-b)<1e-5 for a,b in zip(m['base_color'],rgb)), 'incorrect paint: '+key)
    levels = manifest['lods']
    check(len(levels)==len(spec['triangle_limits']), 'LOD count mismatch')
    check(sum(l['size'] for l in levels)<=spec['packed_bytes_limit'], 'packed byte budget exceeded')
    result = []
    for level,stream in enumerate(levels):
        limit = spec['triangle_limits'][level]
        check(stream['triangles']<=limit, f'LOD{level} triangle budget exceeded')
        primitives = stream['primitives']
        check(all(p['material'] is not None and p['normals'] and p['uv0'] and not p['collapsed_uv_triangles']
                  for p in primitives), 'unpainted mesh or broken normals/UV')
        boxes = {p:part_bounds(geometry,stream,p) for p in spec['parts']}
        if level:
            for part, box in boxes.items():
                check(all(abs(a-b)<=.001 for a,b in zip(box,result[0]['boxes'][part])),
                      f'LOD{level} part bounds differ: {part}')
        result.append(dict(boxes=boxes, triangles=stream['triangles'], limit=limit, packed_bytes=stream['size'],
                           expanded_vertex_bytes=stream['triangles']*3*40, sha256=stream['sha256'],
                           tiled_uvs=sum(p['tiled_uvs'] for p in primitives)))
    return result


def build(directory, executable, recipe):
    recipe = Path(recipe).resolve(strict=True)
    recipe_digest = digest(recipe)
    spec = rules(recipe)
    name = spec['name']
    scene = recipe.with_name(name+'.blend')
    check(scene.is_file() and not scene.is_symlink(), 'missing local .blend source')
    inputs = {recipe.name:recipe_digest,scene.name:digest(scene)}
    with tempfile.TemporaryDirectory(dir=directory) as work:
        raw = Path(work)/'export.glb'
        blender(executable, 'export', raw, scene)
        info = json.loads(raw.with_suffix('.json').read_bytes())
        payload = group_lods(raw.read_bytes(), info['objects'], spec)
    check(inputs=={p.name:digest(p) for p in (recipe,scene)}, 'inputs changed while exporting')
    model = Path('models')/(name+'.glb')
    (directory/model.parent).mkdir()
    (directory/model).write_bytes(payload)
    (directory/model).with_suffix('.glb.forge.json').write_bytes(canonical(spec['placement']))
    package = assets.pack(directory, model)
    manifest = json.loads((directory/package['package']/'manifest.json').read_bytes())
    levels = audit(manifest, (directory/package['package']/'geometry.bin').read_bytes(), spec)
    files = {f.relative_to(directory).as_posix():digest(f) for f in directory.rglob('*') if f.is_file()}
    tools = {f.name:digest(f) for f in (Path(__file__),WORKER,Path(assets.__file__),Path(make_rack.__file__))}
    proof = dict(schema=1, recipe=spec, inputs=inputs, blender=info, exporter=manifest['origin'],
                 importer=assets.VERSION, tools=tools, files=files, levels=levels, bounds=manifest['bounds'])
    (directory/'build-proof.json').write_bytes(canonical(proof))
    return dict(**package, evidence=digest(directory/'build-proof.json'))


def stage(destination, action, *args):
    # Publish only a complete new directory. Neither a failed export nor a failed audit
    # should modify the artist's .blend or the previously installed prop.
    destination = Path(destination).absolute()
    check(not destination.exists() and not destination.is_symlink(), 'output already exists')
    destination.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=destination.parent) as temp:
        directory = Path(temp)/'staged'
        directory.mkdir()
        result = action(directory, *args)
        check(not destination.exists(), 'output already exists')
        directory.rename(destination)
    return result


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('action', choices=['seed-rack','build'])
    parser.add_argument('--recipe', type=Path)
    parser.add_argument('--blender')
    parser.add_argument('--output', type=Path, required=True)
    args = parser.parse_args()
    if (args.action=='build') != bool(args.recipe):
        parser.error('Only build requires --recipe')
    try:
        if args.action=='build':
            report = stage(args.output, build, args.blender, args.recipe)
        else:
            report = stage(args.output, seed, args.blender)
        print(json.dumps(report))
    except (ValueError, KeyError, TypeError, OSError, subprocess.TimeoutExpired) as exc:
        parser.exit(1, str(exc)+'\n')
