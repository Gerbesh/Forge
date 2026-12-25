"""Verify the ZIP after extraction with no SDK on PATH or active desktop windows."""
import argparse
from hashlib import file_digest
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import zipfile

ROOT = Path(__file__).resolve().parents[1]


def verify(archive):
    with archive.open('rb') as f:
        digest = file_digest(f, 'sha256').hexdigest()
    if digest != archive.with_suffix('.zip.sha256').read_text('ascii').split()[0]:
        raise ValueError('Different archive SHA-256')
    env = {k:v for k,v in os.environ.items() if not k.upper().startswith(('DOTNET_', 'CARGO_', 'RUSTUP_'))}
    data = dict(sha256=digest, sdkOnPath=False, runs=[])
    (ROOT/'.work').mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT/'.work', prefix='Чистый запуск ') as d:
        path = Path(d)
        with zipfile.ZipFile(archive) as z:
            for name in z.namelist():
                if not (path/name).resolve().is_relative_to(path) or not name.startswith(archive.stem+'/'):
                    raise ValueError('Invalid archive layout')
            z.extractall(path)
        root = path/archive.stem
        for key in ('APPDATA','LOCALAPPDATA','TEMP','TMP','USERPROFILE','HOME'):
            (path/key).mkdir()
            env[key] = str(path/key)
        env.update(PATH=str(Path(env['SYSTEMROOT'])/'System32'), DOTNET_ROOT=str(path/'missing'),
                   DOTNET_MULTILEVEL_LOOKUP='0', DOTNET_CLI_TELEMETRY_OPTOUT='1')

        def run(*args):
            r = subprocess.run(args,cwd=path,capture_output=True,encoding='utf-8',env=env,
                               timeout=75,creationflags=subprocess.CREATE_NO_WINDOW)
            if r.returncode:
                raise RuntimeError(r.stdout[-500:] + r.stderr[-1000:])
            return json.loads(r.stdout)

        sdk = root/'Studio'
        cli = sdk/'forge.exe'
        if run(cli, 'doctor')['sdk']:
            raise RuntimeError('SDK detected')
        for branch, expected in [('A','Blocked'), ('B','Delivered')]:
            result=run(cli,'replay','--project',sdk,'--session','comparison','--branch',branch)
            if not result['matchesHead'] or result['world']['state'] != expected:
                raise RuntimeError(f'Could not replay {branch}')
            data[branch]=result['hash']
        for branch, score in [('A',75), ('B',56)]:
            result=run(cli,'replay','--project',sdk/'cleanup','--session','comparison','--branch',branch)
            if not result['matchesHead'] or result['world']['satisfaction'] != score or result['world']['cleaned'] != 2:
                raise RuntimeError(f'Could not replay cleanup {branch}')
            data['cleanup'+branch]=result['hash']
        for branch, score in [('A',84), ('B',64)]:
            result=run(cli,'replay','--project',sdk/'orbit','--session','comparison','--branch',branch)
            if not result['matchesHead'] or result['world']['score']!=score:
                raise RuntimeError(f'Could not replay orbit {branch}')
            data['orbit'+branch]=result['hash']
        for branch, score in [('A',26), ('B',19)]:
            result=run(cli,'replay','--project',sdk/'line','--session','comparison','--branch',branch)
            if not result['matchesHead'] or result['world']['score']!=score or result['tick']!=300:
                raise RuntimeError(f'Could not replay line {branch}')
            data['line'+branch]=result['hash']
        for game, folder, prefix in [('depot',sdk,''),('cleanup',sdk/'cleanup','cleanup'),('orbit',sdk/'orbit','orbit'),('line',sdk/'line','line')]:
            for branch in ('A','B'):
                packet=root/'Replays'/f'{game}-{branch}.json'
                result=run(cli,'support','replay',packet,'--project',folder,'--session','packet')
                if not result['matches'] or result['hash'] != data[prefix+branch] or result['sent']:
                    raise RuntimeError(f'Portable report failed for {game}-{branch}')
        data['reports']=8
        for w,h in ((1920,1080),(2560,1440)):
            for mode in ('StudioLine','Line','Studio','Depot','StudioCleanup','Cleanup','StudioOrbit','Orbit'):
                command=[sys.executable, ROOT/'tests/isolated_player.py','--width',str(w),'--height',str(h),'--exe']
                project = sdk/'line' if mode.endswith('Line') else sdk/'cleanup' if mode.endswith('Cleanup') else sdk/'orbit' if mode.endswith('Orbit') else sdk
                command += [cli,'--project',project] if mode.startswith('Studio') else [root/mode/'ForgePlayer.exe']
                if mode.endswith('Cleanup'):
                    command.append('--cleanup')
                if mode.endswith('Orbit'):
                    command.append('--orbit')
                if mode.endswith('Line'):
                    command.append('--line')
                result=run(*command)
                result['mode']=mode
                data['runs'].append(result)
                print(mode, w, result['postedKeys'], result['exitCode'], flush=True)
        if any((root/name/'.forge').exists() for name in ['Depot','Cleanup','Orbit','Line']):
            raise RuntimeError('Player created a development session')
    # A local build should never replace the release evidence for a different ZIP.
    target=ROOT/'out'/('review-'+archive.stem.removeprefix('Forge-'))/'portable.json'
    target.parent.mkdir(exist_ok=True,parents=True)
    target.write_text(json.dumps(data,indent=2),encoding='utf-8')
    print(target)


if __name__ == '__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('archive',type=Path,nargs='?',default=ROOT/'out/Forge-0.4.0.zip')
    verify(parser.parse_args().archive.resolve(strict=True))
