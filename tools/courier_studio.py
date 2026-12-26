"""Build, edit and replay an animated Blender courier in an isolated copy of Depot."""
import argparse
import json
from pathlib import Path
import shutil
import struct
import subprocess
import tempfile

import skin
from assets import check, canonical
from blender_prop import blender, digest, stage
from rack_studio import ROOT, SIZES, invoke

WORKER = Path(__file__).with_name('courier_worker.py')
RIG = ROOT/'tools/CourierRig'
LOOK = 'assets/courier/look.json'
MANIFEST = 'assets/runner/manifest.json'


def rig(command, project, output, *args):
    task = subprocess.run(['dotnet','run','--project',RIG,'-c','Release','--',command,project,output,*args],
                          cwd=ROOT, timeout=120, capture_output=True,
                          creationflags=getattr(subprocess,'CREATE_NO_WINDOW',0))
    check(task.returncode == 0, (task.stdout + task.stderr)[-1500:].decode('utf-8','replace'))


def pack(root, project, work, binary, source):
    scene = root/'courier.blend'
    if source:
        check(source.is_file() and source.suffix.lower() == '.blend', 'expected a Blender scene')
        shutil.copyfile(source,scene)
    else:
        rig('export',project,work/'actor.json')
        blender(binary,'seed',work/'courier.blend',worker=WORKER)
        shutil.copyfile(work/'courier.blend',scene)
    glb = work/'runner.glb'
    blender(binary,'export',glb,scene,worker=WORKER)
    blender(binary,'export',work/'repeat.glb',scene,worker=WORKER)
    for suffix in ('glb','reference'):
        check(digest(work/('runner.'+suffix)) == digest(work/('repeat.'+suffix)),
              'repeat Blender export changed '+suffix)
    shutil.copyfile(glb,project/'models/runner.glb')
    package = skin.pack(project,'models/runner.glb')
    look = json.loads((project/LOOK).read_bytes())
    look['skin'] = {'$resource':MANIFEST}
    (project/LOOK).write_text(json.dumps(look,indent=2)+'\n', encoding='utf-8')
    proof = json.loads((work/'runner.json').read_bytes())
    check(proof['mixed'] and proof['joints'] == package['bones'], 'missing weights or joints')
    rig('check',project,work/'checks.json',work/'runner.reference')
    proof.update(json.loads((work/'checks.json').read_bytes()))
    proof.update(package=package,scene=digest(scene),manifest=digest(project/MANIFEST))
    return proof


def render(folder, game, contract):
    shots = []
    tick = 0

    def shot(name, target, angle, zoom, ui=False):
        nonlocal tick
        data = invoke('simulate','--ticks',target-tick,project=game)
        tick = target
        actor = invoke('inspect','entity',7,project=game)
        for width,height in SIZES:
            frame = invoke('capture','--zoom',zoom,'--angle',angle,'--width',width,'--height',height,
                           *(['--ui','--pose'] if ui else []), project=game,size=f'{width}x{height}')
            path = folder/f'{name}-{width}.png'
            shutil.copyfile(frame['png'],path)
            with path.open('rb') as image:
                head = image.read(24)
            check(head.startswith(b'\x89PNG\r\n\x1a\n') and
                  struct.unpack('>II',head[16:])==(width,height)==(frame['width'],frame['height']), 'wrong dimensions')
            check(frame['tick']==tick and frame['worldHash']==data['hash'] and
                  frame['contract']==contract, 'capture mismatch')
            p = frame['pixels']['7']
            hit = invoke('inspect','pixel',p['x'],p['y'],'--frame',frame['frame'],project=game)
            check(hit['id']==7 and hit['observation']['skin']==actor['skin'] and p['count']>0,
                  'pixel selected another pose')
            shots.append(dict(name=name,file=path.name,width=width,height=height,tick=tick,skin=actor['skin'],
                              sha256=digest(path),world=data['hash'],pixels=p['count'],device=frame['device']))

    invoke('command','dispatch',project=game)
    shot('pickup',2,-12,134)
    shot('blocked',40,20,325)
    invoke('command','clear',project=game)
    shot('stride',46,46,365)
    shot('back',50,-88,365)
    shot('pose',52,8,212,True)
    shot('handoff',94,-18,130)
    first = invoke('simulate','--ticks',2,project=game)
    tick = 96
    check(first['world']['delivered']==1, 'missed first handoff')
    invoke('command','dispatch',project=game)
    shot('return',142,-42,350)
    end = invoke('simulate','--ticks',146,project=game)
    check(end['world']['delivered']==2 and invoke('replay',project=game)['matchesHead'],'delivery replay mismatch')
    return shots,end['hash']


def prepare(root, binary, source):
    project = root/'project'
    invoke('create',project,'--3d')
    with tempfile.TemporaryDirectory(dir=root) as temp:
        work = Path(temp)
        proof = pack(root,project,work,binary,source)
        copy = work/'depot'
        shutil.copytree(project,copy)
        invoke('validate',project=copy)
        installed = invoke('build','windows','--release',project=copy)
        game = Path(installed['exe']).parent
        check(not (game/'models').exists() and not (game/'code').exists() and
              digest(game/MANIFEST)==proof['manifest'], 'wrong player contents')
        shutil.copytree(game,root/'player')
        proof['contract'] = installed['contract']
        proof['shots'],proof['replay'] = render(root,game,installed['contract'])
    proof['review'] = 'pending'
    proof['versions'] = {p.name:digest(p) for p in (WORKER,Path(__file__),Path(skin.__file__),*RIG.glob('*.cs'))}
    viewer = Path(__file__).with_suffix('.html').read_text(encoding='utf-8')
    data = json.dumps(proof,ensure_ascii=True).replace('<','\\u003c')
    (root/'index.html').write_text(viewer.replace('/* REPORT */',data),encoding='utf-8')
    (root/'report.json').write_bytes(canonical(proof))
    return dict(validation='ok',review='pending',shots=len(proof['shots']),comparison=proof['comparison'])


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--blender')
    parser.add_argument('--scene', type=Path, help='Reimport an edited courier.blend')
    args = parser.parse_args()
    try:
        print(json.dumps(stage(args.output,prepare,args.blender,args.scene)))
    except (ValueError, KeyError, TypeError, OSError, subprocess.TimeoutExpired) as exc:
        parser.exit(1,str(exc)+'\n')
