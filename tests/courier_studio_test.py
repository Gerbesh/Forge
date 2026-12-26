"""Verify a generated Blender courier and benchmark two independent installed players."""
import argparse
import json
from pathlib import Path
import shutil
import statistics
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0,str(ROOT/'tools'))
from assets import check, canonical
from blender_prop import digest
from courier_studio import MANIFEST, SIZES, invoke


def validate(root):
    report = json.loads((root/'report.json').read_bytes())
    check(report['scene']==digest(root/'courier.blend'), 'changed authoring scene')
    check(report['package']['source_sha256']==digest(root/'project/models/runner.glb'), 'changed GLB')
    for copy in ('player','project'):
        check(digest(root/copy/MANIFEST)==report['manifest'], 'changed manifest')
        check(digest(root/copy/'assets/runner/geometry.bin')==report['package']['geometry_sha256'], 'changed vertices')
    comparison = report['comparison']
    check(comparison['exactReverse'] and comparison['frames']==35 and
          comparison['worstMetres']<=comparison['toleranceMetres']<=.00005, 'Blender mismatch')
    routes = report['routes']
    check({r['solver'] for r in routes}=={'bfs','astar'} and len({r['hash'] for r in routes})==1 and
          all(r['delivered']==2 and r['samples']==323 and r['supports']>=323 and r['grips']>400 and
              r['worstJointMetres']<=.00005 for r in routes),'lost contact or changed delivery')
    names = {'pickup','blocked','stride','back','pose','handoff','return'}
    check(len(report['shots'])==len(names)*len(SIZES) and
          {(s['name'],s['width'],s['height']) for s in report['shots']} ==
          {(name,w,h) for name in names for w,h in SIZES}, 'incomplete camera coverage')
    for shot in report['shots']:
        check(shot['file']==f"{shot['name']}-{shot['width']}.png" and
              digest(root/shot['file'])==shot['sha256'] and shot['pixels']>0,'missing or changed screenshot')
        skin = shot['skin']
        check(skin['source']==MANIFEST and skin['bones']==len(skin['modelSpaceJoints'])==19 and
              all(len(v)==12 for v in skin['modelSpaceJoints'].values()),'missing inspected bone frames')
    return report


def benchmark(root,work):
    proof = validate(root)
    source = work/'source'
    invoke('create',source,'--3d')
    default = Path(invoke('build','windows','--release',project=source)['exe']).parent
    target = work/'animated'
    shutil.copytree(root/'player',target)
    check(invoke('inspect','entity',7,project=target)['skin']['source']==MANIFEST,'wrong model')
    check('skin' not in invoke('inspect','entity',7,project=default),'expected procedural reference')
    results = []
    for width,height in SIZES:
        for i in range(3):
            order = [('procedural',default),('skinned',target)]
            if i==1:
                order.reverse()
            for model,player in order:
                row = invoke('benchmark','--render','--scenario','delivery','--frames',360,
                             '--width',width,'--height',height,project=player,size=f'{width}x{height}')
                check((row['width'],row['height'])==(width,height) and row['steps']==360 and row['loops']==2 and
                      row['cycleHash']==row['finalHash'], 'incomplete delivery benchmark')
                if model=='skinned':
                    check(row['contract']==proof['contract'],'stale player')
                results.append(dict(model=model,**row))
    check(len({r['finalHash'] for r in results})==1 and len({str(r['device']) for r in results})==1,
          'different outcome or device')
    medians = {}
    for w,h in SIZES:
        for model in ('procedural','skinned'):
            group = [r for r in results if r['model']==model and r['width']==w]
            medians[f'{model}-{w}'] = dict(fps=statistics.median(r['fps'] for r in group),
                p95Ms=statistics.median(r['wallMs']['p95'] for r in group))
    return dict(medians=medians,runs=results)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('folder',type=Path)
    parser.add_argument('--benchmark',type=Path,help='Also render 3 x 360 frames per model and resolution')
    args = parser.parse_args()
    base = args.folder.resolve(strict=True)
    if args.benchmark:
        with tempfile.TemporaryDirectory(dir=ROOT/'out') as temp:
            data = benchmark(base,Path(temp))
        args.benchmark.write_bytes(canonical(data))
        print(data['medians'])
    else:
        print(validate(base)['comparison'])
