"""Stage an editable Blender rack, a standalone Depot package and game-lit review evidence."""
import argparse
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import tempfile

import asset_review
from assets import canonical, check
from blender_prop import build, digest, stage

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT/'out/cli/forge.exe'
TEMPLATE = Path(__file__).with_suffix('.html')
SIZES = [(1920,1080),(2560,1440)]
VIEWS = {'day':('day',100,0), 'dusk':('dusk',100,0), 'night':('night',100,0),
         'far':('day',75,0), 'near':('day',135,0), 'left':('day',100,90),
         'back':('day',100,180), 'right':('day',100,270), 'corner':('day',105,35)}


def invoke(*args, project=None, size=None):
    cmd = [CLI,*map(str,args)]
    if project:
        cmd.extend(['--project',project])
    env = dict(os.environ)
    if size:
        env['HEALIT_QA_RESOLUTION'] = env['FORGE_QA_RESOLUTION'] = size
    result = subprocess.run(cmd, cwd=ROOT, capture_output=True, timeout=90, env=env,
                            creationflags=getattr(subprocess,'CREATE_NO_WINDOW',0))
    check(result.returncode == 0, (result.stdout+result.stderr)[-1000:].decode('utf-8','replace'))
    return json.loads(result.stdout)


def layout(proof):
    spec = proof['recipe']
    check(spec['name']=='rack' and set(spec['parts'])=={'tier.0','tier.1','tier.2'} and
          len(proof['levels'])==2, 'Depot requires three bays in two LODs')
    # The sample rearranges the three bays at runtime. Check each socket, not just
    # the total height. Keep both the model and its solids within the reserved tile.
    bounds = proof['bounds']
    check(max(abs(v) for v in bounds['base_center']) <= .001 and
          all(abs(bounds[end][i])<=.5 for end in ('min','max') for i in (0,2)),
          'rack footprint crosses a cell or pivot moved')
    third = bounds['size'][1]/3
    for level in proof['levels']:
        for tier in range(3):
            box = level['boxes'][f'tier.{tier}']
            check(abs(box[1]-tier*third)<=.001 and abs(box[4]-(tier+1)*third)<=.001,
                  'bay crosses its vertical socket')
    solids = bounds['collisions']
    check(solids, 'missing collision volume')
    for box in solids:
        check(all(abs(box[end][i])<=.5 for end in ('min','max') for i in (0,2)) and
              box['min'][1]>=-.001 and box['max'][1]<=bounds['max'][1]+.001, 'collision crosses reserved cell')
    check({p['id']:p['position'] for p in bounds['interactions']}==
          {'left':[-1,0,0],'right':[1,0,0]}, 'expected both adjacent approaches')


def capture(folder, installed, contract, world, model):
    shots = []
    for width,height in SIZES:
        group = {}
        for label,(light,zoom,angle) in VIEWS.items():
            f = invoke('capture','--light',light,'--zoom',zoom,'--angle',angle,'--width',width,'--height',height,
                       project=installed, size=f'{width}x{height}')
            path = Path(f['png'])
            dst = folder/f'{label}-{width}.png'
            shutil.copyfile(path,dst)
            with dst.open('rb') as image:
                head = image.read(24)
            check(head.startswith(b'\x89PNG\r\n\x1a\n') and
                  struct.unpack('>II',head[16:])==(width,height)==(f['width'],f['height']), 'frame size mismatch')
            check(f['worldHash']==world and f['tick']==40 and f['branch']=='A' and f['contract']==contract
                  and f['design']['light']==light and f['lod']==int(zoom==75), 'capture state mismatch')
            pixels = {}
            for obj,position in ((197,[4,0,1]),(146,[4,0,-2])):
                pixel = f['pixels'][str(obj)]
                hit = invoke('inspect','pixel',pixel['x'],pixel['y'],'--frame',f['frame'],project=installed)
                check(hit['id']==obj and hit['observation']['model']==model and
                      hit['observation']['position']==position, 'wrong visible rack')
                pixels[str(obj)] = pixel
            group[label] = dict(file=dst.name,sha256=digest(dst),pixels=pixels,width=width,height=height,
                                angle=angle,zoom=zoom,light=light,lod=f['lod'],triangles=f['triangles'],
                                device=f['device'],maps=digest(path.with_name('maps.br')))
        check(len({group[k]['maps'] for k in ('day','dusk','night')})==1, 'light changed visibility')
        check(len({shot['sha256'] for shot in group.values()})==len(group), 'duplicate view')
        check(group['far']['triangles'] < group['near']['triangles'], 'LOD not applied to scene')
        shots.extend(group.values())
    return shots


def tree(root):
    return {f.relative_to(root).as_posix():digest(f) for f in root.rglob('*') if f.is_file()}


def prepare(directory, executable, source):
    source = Path(source).resolve(strict=True)
    check(source.name=='rack.prop.json','expected rack.prop.json')
    art, package = directory/'art', directory/'package'
    art.mkdir()
    for name in ('rack.prop.json','rack.blend'):
        path = source.with_name(name)
        check(path.is_file() and not path.is_symlink(),'missing regular '+name)
        shutil.copyfile(path,art/name)
    recipe = art/source.name
    built = stage(package,build,executable,recipe)
    proof = json.loads((package/'build-proof.json').read_bytes())
    layout(proof)
    with tempfile.TemporaryDirectory(dir=directory) as work:
        work = Path(work)
        check(stage(work/'repeat',build,executable,recipe)==built, 'different outputs on a second clean export')
        project = work/'depot'
        invoke('create',project,'--3d')
        for path in asset_review.FILES:
            shutil.copyfile(package/path,project/path)
        invoke('validate',project=project)
        installed = invoke('build','windows','--release',project=project)
        game = Path(installed['exe']).parent
        check(not (game/'models').exists() and not (game/'code').exists(), 'authoring files in runtime')
        for name in asset_review.FILES[2:]:
            check(digest(game/name)==proof['files'][name], 'wrong model in player')
        # All inspection writes go to the disposable copy, leaving a clean player.
        shutil.copytree(game,directory/'player')
        invoke('command','dispatch',project=game)
        blocked = invoke('simulate','--ticks',40,project=game)
        context = invoke('context','depot.rack',project=game)
        check(context['coverage']['packaged'] and context['coverage']['contract']==installed['contract']
              and not context['coverage']['errors'], 'wrong installed contract')
        item = context['instance']
        model = item['model']
        check(item['id']==197 and model['sourceSha256']==built['source_sha256'] and
              model['geometrySha256']==built['geometry_sha256'] and model['triangles']==built['triangles'],
              'inspector resolved a different asset')
        locked = item['access']
        check(blocked['world']['state']=='Blocked' and len(locked)==2 and
              all(p['free'] and not p['reachable'] for p in locked), 'unexpected blocked approaches')
        shots = capture(directory,game,installed['contract'],blocked['hash'],model)
        invoke('command','clear',project=game)
        opened = invoke('inspect','entity',197,project=game)['access']
        check({p['name']:p['steps'] for p in opened}=={'left':5,'right':7} and
              all(p['free'] and p['reachable'] for p in opened),'unreachable after clearing the gate')
        delivered = invoke('simulate','--ticks',56,project=game)
        check(delivered['world']['delivered']==1 and invoke('replay',project=game)['matchesHead'],
              'delivery or replay failed')
    data = dict(shots=shots,levels=proof['levels'],opened=opened,blocked=locked,contract=installed['contract'])
    page = TEMPLATE.read_text(encoding='utf-8').replace('/* SHOT_DATA */',json.dumps(data).replace('<','\\u003c'))
    (directory/'index.html').write_text(page, encoding='utf-8')
    evidence = dict(schema=1,objectId=197,contract=installed['contract'],build=built,model=model,shots=shots,
                    blocked=locked,opened=opened,tick=40,worldHash=blocked['hash'],delivered=delivered['hash'],
                    tools={p.name:digest(p) for p in (Path(__file__),TEMPLATE,Path(asset_review.__file__),CLI)},
                    files=tree(directory))
    report = asset_review.report(evidence)
    (directory/'review.json').write_bytes(canonical(report))
    return dict(validation='ok', fingerprint=report['fingerprint'], decision='pending', views=len(shots))


def verify(directory, decision=None):
    root = Path(directory)
    report = json.loads((root/'review.json').read_bytes())
    evidence = report['evidence']
    check(asset_review.report(evidence)==report,'review metadata changed')
    actual = tree(root)
    actual.pop('review.json')
    check(actual==evidence['files'], 'review contents changed')
    player = json.loads((root/'player/build.json').read_bytes())
    check(evidence['schema']==1 and evidence['objectId']==197 and player['contract']==evidence['contract']
          and evidence['build']['evidence']==actual['package/build-proof.json'], 'wrong build evidence')
    proof = json.loads((root/'package/build-proof.json').read_bytes())
    layout(proof)
    for name in asset_review.FILES:
        check(actual['package/'+name]==proof['files'][name], 'wrong package resource')
        if name.startswith('assets/'):
            check(actual['player/'+name]==proof['files'][name], 'wrong player resource')
    check(all(actual['art/'+name]==value for name,value in proof['inputs'].items()),'source mismatch')
    frames = {f"{name}-{width}.png" for name in VIEWS for width,_ in SIZES}
    shots = evidence['shots']
    check(len(shots)==len(frames) and {s['file'] for s in shots}==frames, 'missing or duplicated frame')
    for shot in shots:
        light,zoom,angle = VIEWS[shot['file'].split('-')[0]]
        check(actual[shot['file']]==shot['sha256'] and set(shot['pixels'])=={'146','197'} and
              (shot['width'],shot['height']) in SIZES and shot['file'].endswith(f"-{shot['width']}.png") and
              (shot['light'],shot['zoom'],shot['angle'])==(light,zoom,angle) and
              shot['lod']==int(zoom==75), 'wrong capture')
        check(all(p['count']>0 and 0<=p['x']<shot['width'] and 0<=p['y']<shot['height']
                  for p in shot['pixels'].values()), 'invalid inspection pixel')
    return asset_review.report(evidence, decision)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('action',choices=['prepare','verify'])
    parser.add_argument('--review',type=Path,required=True)
    parser.add_argument('--recipe',type=Path)
    parser.add_argument('--blender')
    parser.add_argument('--decision',type=Path,help='Read a separate reviewer decision during verification')
    args = parser.parse_args()
    try:
        if args.action=='prepare':
            check(args.recipe and not args.decision,'prepare needs --recipe and no --decision')
            result = stage(args.review,prepare,args.blender,args.recipe)
        else:
            check(not args.recipe and not args.blender,'verify only reads an existing review')
            decision = json.loads(args.decision.read_bytes()) if args.decision else None
            check(not args.decision or isinstance(decision,dict),'expected a reviewer decision object')
            report = verify(args.review,decision)
            result = dict(validation='ok', fingerprint=report['fingerprint'], decision=report['decision'])
        print(json.dumps(result))
    except (ValueError, KeyError, TypeError, OSError, subprocess.TimeoutExpired) as exc:
        parser.exit(1,str(exc)+'\n')
