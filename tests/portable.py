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
        for w,h in ((1920,1080),(2560,1440)):
            for mode in ('Studio','Depot'):
                command=[sys.executable, ROOT/'tests/isolated_player.py','--width',str(w),'--height',str(h),'--exe']
                command += [cli,'--project',sdk] if mode=='Studio' else [root/'Depot/ForgePlayer.exe']
                result=run(*command)
                data['runs'].append(result)
                print(mode, w, result['postedKeys'], result['exitCode'], flush=True)
        if (root/'Depot/.forge').exists():
            raise RuntimeError('Player created a development session')
    target=ROOT/'out/review/portable.json'
    target.parent.mkdir(exist_ok=True,parents=True)
    target.write_text(json.dumps(data,indent=2),encoding='utf-8')
    print(target)


if __name__ == '__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('archive',type=Path,nargs='?',default=ROOT/'out/Forge-0.1.0.zip')
    verify(parser.parse_args().archive.resolve(strict=True))
