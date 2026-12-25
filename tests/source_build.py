"""Rebuild the committed source using only local package caches on Windows."""
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import zipfile

ROOT = Path(__file__).resolve().parents[1]


def main():
    report = {}
    (ROOT/'.work').mkdir(exist_ok=True)
    env = dict(os.environ, CARGO_NET_OFFLINE='true', CARGO_BUILD_JOBS='4',
               DOTNET_CLI_TELEMETRY_OPTOUT='1', DOTNET_NOLOGO='1',
               MSBUILDDISABLENODEREUSE='1', UseSharedCompilation='false')
    for key in ('CARGO_TARGET_DIR', 'ForgeSdk', 'FORGE_TRACE'):
        env.pop(key, None)
    with tempfile.TemporaryDirectory(dir=ROOT/'.work', prefix='Clean tree ') as work:
        path = Path(work)
        def run(*args, cwd=path, limit=240):
            result = subprocess.run(args,cwd=cwd,env=env,encoding='utf-8',errors='replace',
                                    capture_output=True,timeout=limit,creationflags=subprocess.CREATE_NO_WINDOW)
            if result.returncode:
                raise RuntimeError(f'{args[0]} failed: {result.stderr[-1100:]} {result.stdout[-900:]}')
            return result.stdout.strip()
        report['revision']=run('git','rev-parse','HEAD',cwd=ROOT)
        run('git','archive','--format=zip','-o',path/'source.zip','HEAD',cwd=ROOT)
        # Exclude the two optional integration adapters and verify that no copy
        # of the external game is required by the package build.
        with zipfile.ZipFile(path/'source.zip') as archive:
            archive.extractall(path, [f for f in archive.namelist() if not f.startswith('adapters/')])
        offline=path/'empty-packages'
        offline.mkdir()
        (path/'NuGet.Config').write_text('<configuration><packageSources><clear />'
            '<add key="offline" value="empty-packages"/></packageSources></configuration>', encoding='utf-8')
        for tool in ['rustc','cargo','dotnet']:
            report[tool]=run(tool,'--version')
        print('Rebuilding from',report['revision'],flush=True)
        run(sys.executable,'tools/build.py','--player',limit=720)
        exe=path/'out/cli/forge.exe'
        report['doctor']=json.loads(run(exe,'doctor'))
        report['projects']=[]
        for name, sample in [('depot_a','depot'),('depot_b','depot'),('hall','cleanup'),('pins','orbit'),('tram','line')]:
            project=path/name
            run(exe,'create',name,'--sample',sample,'--2d' if sample=='orbit' else '--3d')
            def command(*args):
                return json.loads(run(exe,*args,'--project',project))
            valid=command('validate')
            if sample=='depot':
                if valid['entities']!=5 or command('inspect','world')['world']['state']!='Idle':
                    raise RuntimeError('Fresh project failed validation')
                command('command','dispatch')
                state=command('simulate','--ticks','40')
                if state['world']['blockedBy']!=18:
                    raise RuntimeError('Clean delivery failed')
            elif sample=='line':
                for action,ticks in [('depart',100),('pass',80),('board',120)]:
                    command('command',action)
                    state=command('simulate','--ticks',str(ticks))
                if state['world']['score']!=26 or state['tick']!=300:
                    raise RuntimeError('Clean service failed')
            elif sample=='orbit':
                for action in ['center','left','right']:
                    command('command',action)
                    state=command('simulate','--ticks','80')
                if state['world']['score']!=84 or not state['world']['won']:
                    raise RuntimeError('Clean orbit failed')
            else:
                if valid['entities']!=4:
                    raise RuntimeError('Fresh hall failed validation')
                command('command','call')
                command('simulate','--ticks','56')
                command('command','exit')
                state=command('simulate','--ticks','224')
                if state['world']['satisfaction']!=75 or state['world']['cleaned']!=2:
                    raise RuntimeError('Clean hall failed')
            if not command('replay')['matchesHead'] or not command('ui-check')['ok']:
                raise RuntimeError('Clean replay or UI check failed')
            report['projects'].append(dict(name=name,hash=state['hash']))
        for name in ['depot_a','hall','pins','tram']:
            player=json.loads(run(exe,'build','windows','--release','--project',path/name))
            run(player['exe'],'--smoke')
        report['playerRender']=True
    target=ROOT/'out/review-0.4.0/source-build.json'
    target.parent.mkdir(exist_ok=True,parents=True)
    target.write_text(json.dumps(report,indent=2),encoding='utf-8')
    print(report)


if __name__=='__main__':
    main()
