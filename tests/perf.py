"""Repeatable, uncapped offscreen benchmark (not desktop presentation FPS)."""
import argparse, json, statistics, subprocess, uuid, winreg, hashlib
from pathlib import Path
from datetime import datetime, timezone
root=Path(__file__).resolve().parents[1]
def hardware():
    def field(key,name):
        try:
            with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE,key) as handle:
                return winreg.QueryValueEx(handle,name)[0]
        except OSError:
            return None
    drivers=[]
    for i in range(32):
        key=fr'SYSTEM\CurrentControlSet\Control\Class\{{4d36e968-e325-11ce-bfc1-08002be10318}}\{i:04}'
        if name:=field(key,'DriverDesc'):
            drivers.append(dict(adapter=name,version=field(key,'DriverVersion')))
    return dict(cpu=field(r'HARDWARE\DESCRIPTION\System\CentralProcessor\0','ProcessorNameString'),drivers=drivers)
def main():
    parser=argparse.ArgumentParser()
    parser.add_argument('--frames',type=int,default=300)
    parser.add_argument('--repeats',type=int,default=3)
    parser.add_argument('--output',type=Path)
    parser.add_argument('--scenario',choices=['delivery','exit','cafe','orbit','ferry'],default='delivery')
    args=parser.parse_args()
    sample = {'delivery':'depot','orbit':'orbit','ferry':'line'}.get(args.scenario,'cleanup')
    project = root/'samples'/sample
    ticks = json.loads((project/'scenarios'/(args.scenario+'.json')).read_text('utf-8'))['ticks']
    if args.frames<=ticks or args.repeats<1:
        parser.error(f'Require at least one complete {ticks}-step cycle plus one frame and one repeat')
    if not args.output:
        args.output=root/'out'/('benchmark.json' if sample=='depot' else f'benchmark-{args.scenario}.json')
    name='bench-'+uuid.uuid4().hex[:12]
    modes={'color':[], 'record':['--record'], 'inspect':['--record','--inspect']}
    runs=[]
    for w,h in [(1920,1080),(2560,1440)]:
        for i in range(args.repeats):
            for m in list(modes)[i%3:]+list(modes)[:i%3]:
                command=[root/'out/cli/forge.exe','benchmark','--project',project,'--session',name,
                         '--scenario',args.scenario,'--render','--width',str(w),'--height',str(h),'--frames',str(args.frames),*modes[m]]
                r=subprocess.run(command,capture_output=True,encoding='utf-8',timeout=120)
                if r.returncode:raise RuntimeError(r.stdout+r.stderr)
                result=json.loads(r.stdout)
                if not result['cycleHash'] or (runs and any(result[k]!=runs[0][k] for k in ('contract','cycleHash','finalHash','device'))):
                    raise AssertionError('Runs are not comparable')
                runs.append(dict(result,setting=m,repeat=i+1))
                print(f"{w} {m:7} {i+1} {result['fps']:.1f} fps",flush=True)
    stats=[]
    for w in [1920,2560]:
        for m in modes:
            values=[a for a in runs if a['width']==w and a['setting']==m]
            gpu=[a['gpuMs']['median'] for a in values if a['gpuMs'] is not None]
            median=statistics.median
            stats.append(dict(width=w,setting=m,fps=round(median(a['fps'] for a in values),2),
                frameMs=round(median(a['wallMs']['median'] for a in values),3),
                p95FrameMs=round(median(a['wallMs']['p95'] for a in values),3),
                gpuMs=round(median(gpu),3) if gpu else None))
    args.output.parent.mkdir(exist_ok=True,parents=True)
    hashes={name:hashlib.sha256((root/'out/cli'/name).read_bytes()).hexdigest() for name in
            ['forge.dll','Forge.SDK.dll','forge_core.dll','forge_renderer.dll','forge_modules.dll']}
    args.output.write_text(json.dumps(dict(utc=datetime.now(timezone.utc).isoformat(),hardware=hardware(),binaries=hashes,
        scenario=args.scenario,project=sample,
        method='offscreen, one simulation tick per frame, five warmup frames per run, median of runs; no window compositing',stats=stats,runs=runs),indent=2),encoding='utf-8')
    print(args.output)
if __name__=='__main__':main()
