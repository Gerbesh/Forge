"""Assemble four local Windows games, a development runtime and A/B recordings."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import zipfile

if __package__:
    from .local_reports import is_local_report
    from . import distribution_notices
else:
    from local_reports import is_local_report
    import distribution_notices

ROOT = Path(__file__).resolve().parents[1]
SAMPLE = ROOT / 'samples/depot'
EXE = ROOT / 'out/cli/forge.exe'


def run(args, cwd=ROOT, env=None, data=None):
    child = subprocess.run(args, cwd=cwd, env=env, input=data, encoding='utf-8', capture_output=True,
                           timeout=120, creationflags=subprocess.CREATE_NO_WINDOW)
    if child.returncode:
        raise RuntimeError(f'{args[0]} returned {child.returncode}: {child.stdout[:800]} {child.stderr[:600]}')
    return child.stdout


def require(condition, msg):
    if not condition:
        raise RuntimeError(msg)


def sample_sources(sample, project):
    # Explicitly ship only the public examples' linked files, only in Studio.
    # This is not part of the generic packaging path for user games.
    module = hashlib.sha256((project/'Game.dll').read_bytes()).hexdigest().upper()
    target = project/'authoring/sources'/module
    for entity in (sample/'entities').glob('*.json'):
        if is_local_report(entity):
            continue
        for refs in json.loads(entity.read_text(encoding='utf-8-sig'))['links'].values():
            for ref in refs:
                name = ref.split('#')[0]
                if not name.startswith('code/') or not name.endswith('.cs'):
                    continue
                src = (sample/name).resolve(strict=True)
                require(src.is_relative_to(sample/'code') and '..' not in Path(name).parts, 'Bad sample source')
                dest = target/name
                if not dest.exists():
                    dest.parent.mkdir(parents=True, exist_ok=True)
                    shutil.copyfile(src, dest)


def smoke(root, profile):
    studio, depot = root / 'Studio', root / 'Depot'
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith(('DOTNET_', 'CARGO_', 'RUSTUP_'))}
    for key in ('APPDATA', 'LOCALAPPDATA', 'TEMP', 'TMP', 'USERPROFILE', 'HOME'):
        path = profile / key
        path.mkdir(parents=True, exist_ok=True)
        env[key] = str(path)
    env.update(PATH=str(Path(env['SYSTEMROOT'])/'System32'), DOTNET_ROOT=str(profile/'missing'),
               DOTNET_MULTILEVEL_LOOKUP='0', DOTNET_CLI_TELEMETRY_OPTOUT='1')
    exe = studio/'forge.exe'

    def command(*args, project=studio):
        return json.loads(run([exe, *args, '--project', project, '--session', 'comparison'], profile, env))

    require(command('doctor')['sdk'] is False, 'SDK detected on test PATH')
    require(command('inspect', 'world')['world']['state'] == 'Idle', 'New project is not idle')
    command('command', 'dispatch', '--id', 'demo')
    command('simulate', '--ticks', '23')
    command('snapshot', 'carrying')
    a = command('simulate', '--ticks', '17')
    require(a['world']['blockedBy'] == 18, 'Missing obstacle')
    source = command('context','7','--code','1')
    require(source['location']['status']=='archived' and source['location']['symbol']=='Plan'
            and source['tick']==40, 'Missing source of blocked courier decision')
    for folder in ('Depot','Cleanup','Orbit','Line'):
        require(not any((root/folder).rglob('*.cs')), 'Unexpected source in '+folder)
    command('fork', 'B', '--point', 'carrying')
    command('command', 'clear')
    b = command('simulate', '--ticks', '73')
    require(b['world']['delivered'] == 1, 'No delivery')
    require(command('replay')['matchesHead'], 'B did not replay')
    require(command('switch', 'A')['hash'] == a['hash'], 'A was modified')
    require(command('replay')['matchesHead'], 'A did not replay')
    # Same floor and clock. The only change after the fork is the courier's input.
    def route(*args):
        return json.loads(run([exe, *args, '--project', studio, '--session', 'routes'], profile, env))

    plan = json.loads((studio/'scenarios/waypoints.json').read_text(encoding='utf-8'))
    points = plan['commands'][0]['input']['data']
    sketch = studio/'authoring/routes/aisle.json'
    sketch.parent.mkdir(parents=True, exist_ok=True)
    sketch.write_text(json.dumps(points, separators=(',', ':'))+'\n', encoding='utf-8')
    route('command','clear')
    route('snapshot','open')
    route('command','dispatch')
    direct = route('simulate','--ticks','96')
    route('fork','B','--point','open')
    route('command','route','--via',sketch.read_text(encoding='utf-8').strip())
    guided = route('simulate','--ticks','96')
    require(direct['world']['delivered']==1 and guided['world']['state']=='Walking'
            and guided['world']['via'], 'Route demo must show two different outcomes')
    for branch, recording in [('A',direct), ('B',guided)]:
        require(route('switch',branch)['hash']==recording['hash'] and route('replay')['matchesHead'],
                'Route replay mismatch in branch '+branch)
    messages = [
        ('initialize', {'protocolVersion': '2025-11-25', 'capabilities': {},
                        'clientInfo': {'name': 'smoke', 'version': '1'}}),
        ('tools/call', {'name': 'forge_inspect_entity', 'arguments': {'id': 7}}),
    ]
    text = ''.join(json.dumps(dict(jsonrpc='2.0', id=i+1, method=m, params=p))+'\n'
                   for i, (m, p) in enumerate(messages))
    reply = run([exe, 'mcp', '--project', studio, '--session', 'comparison'], profile, env, text)
    require(json.loads(reply.splitlines()[-1])['result']['structuredContent']['blockedBy'] == 18, 'MCP smoke')
    def clean(*args):
        return command(*args, project=studio/'cleanup')
    clean('command','call')
    require(clean('simulate','--ticks','56')['world']['hasBrush'], 'Missing brush')
    clean('snapshot','ready')
    clean('command','exit')
    exit_first = clean('simulate','--ticks','224')
    clean('fork','B','--point','ready')
    clean('command','cafe')
    cafe_first = clean('simulate','--ticks','160')
    for branch, recording, score in (('B', cafe_first, 56), ('A', exit_first, 75)):
        require(recording['world']['satisfaction'] == score and recording['world']['cleaned'] == 2, 'Wrong cleanup result')
        require(clean('switch', branch)['hash'] == recording['hash'], 'Modified cleanup history')
        require(clean('replay')['matchesHead'], 'Cleanup replay mismatch')
    def orbit(*args):
        return command(*args,project=studio/'orbit')
    def play(*tubes):
        for tube in tubes:
            orbit('command',tube)
            result=orbit('simulate','--ticks','80')
        require(orbit('replay')['matchesHead'],'Orbit replay mismatch')
        return result
    win=play('center','left','right')
    orbit('fork','B','--point','origin')
    miss=play('left','center','right')
    require(win['world']['won'] and win['world']['score']==84 and miss['world']['score']==64, 'Invalid orbit outcomes')
    orbit('switch','A')
    def line(*args):
        return command(*args,project=studio/'line')
    line('command','depart')
    line('simulate','--ticks','100')
    line('snapshot','market')
    def board(first):
        for action,ticks in ([('board','120'),('pass','80')] if first else [('pass','80'),('board','120')]):
            line('command',action)
            result=line('simulate','--ticks',ticks)
        require(line('replay')['matchesHead'],'Line replay mismatch')
        return result
    park=board(False)
    line('fork','B','--point','market')
    market=board(True)
    require(park['world']['score']==26 and market['world']['score']==19,'Incorrect passenger count')
    line('switch','A')
    trailer_dir = studio / 'trailers'
    trailer_dir.mkdir()
    plan = trailer_dir / 'depot.json'
    shutil.copyfile(ROOT / 'samples/trailers/depot.json', plan)
    cut = command('trailer', 'check', plan)
    require(cut['frames'] == 228 and cut['fps'] == 20 and cut['shots'][3]['hash'] == a['hash']
            and cut['shots'][-1]['hash'] == b['hash'], 'Trailer does not match the two recorded routes')
    examples = root/'Replays'
    examples.mkdir()
    for game, call, states in [('depot',command,[a,b]),('cleanup',clean,[exit_first,cafe_first]),('orbit',orbit,[win,miss]),('line',line,[park,market])]:
        for branch, recording in zip(('A','B'),states):
            preview=call('support','preview','--inputs','--branch',branch)
            path=examples/f'{game}-{branch}.json'
            path.write_text(json.dumps(preview['packet'],indent=2),encoding='utf-8')
            require(call('support','replay',path)['hash']==recording['hash'], 'Report differs from original')
    for folder in (depot, root/'Cleanup',root/'Orbit',root/'Line'):
        run([folder/'ForgePlayer.exe', '--smoke'], profile, env)
        require(not (folder/'.forge').exists(), 'Unexpected ordinary player session')
    compare = ' --session comparison --branch A --compare'
    for name, folder, extra in [('Compare','.',compare),('Clean','cleanup',''),('CleanCompare','cleanup',compare),
                                ('Orbit','orbit',''),('OrbitCompare','orbit',compare),('Pose','.',' --session comparison --branch A --pose'),
                                ('Routes','.',' --session routes --branch B --route --compare'),
                                ('Line','line',''),('LineCompare','line',compare)]:
        (studio/(name+'.cmd')).write_text(f'@echo off\n"%~dp0forge.exe" run --project "%~dp0{folder}"{extra}\n',
                                          encoding='ascii', newline='\r\n')
    (root/'verification.json').write_text(json.dumps(dict(
        sdkOnPath=False, isolatedProfileVariables=True, networkDisabled=False, mcp=True, playerRender=[1920,1080],
        A=a, B=b, trailer=cut, routes=dict(A=direct,B=guided), cleanup=dict(A=exit_first,B=cafe_first),orbit=dict(A=win,B=miss),line=dict(A=park,B=market)), ensure_ascii=False, indent=2), encoding='utf-8')


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--name', default='Forge-0.4.0')
    args = parser.parse_args()
    require(args.name.startswith('Forge-') and all(c.isalnum() or c in '.-_' for c in args.name), 'Invalid folder name')
    dest = ROOT/'out'/args.name
    archive = dest.with_name(args.name+'.zip')
    require(not (dest.exists() or archive.exists()), 'Bundle exists. Use --name Forge-... for a new build.')
    subprocess.run([sys.executable, ROOT/'tools/build.py','--player'], cwd=ROOT, check=True)
    (ROOT/'.work').mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT/'.work', prefix='Portable версия ') as work:
        root = Path(work)/args.name
        contracts = []
        for mode, folder in [('--release', 'Depot'), ('--dev', 'Studio')]:
            package = json.loads(run([EXE, 'build', 'windows', mode, '--project', SAMPLE]))
            contracts.append(package['contract'])
            shutil.copytree(Path(package['exe']).parent, root/folder)
        require(contracts[0] == contracts[1], 'Game versions differ')
        games={}
        for sample in ['cleanup','orbit','line']:
            pkg=json.loads(run([EXE,'build','windows','--release','--project',ROOT/'samples'/sample]))
            games[sample]=pkg['contract']
            player=root/sample.title()
            shutil.copytree(Path(pkg['exe']).parent,player)
            project=root/'Studio'/sample
            project.mkdir()
            for name in ('Game.dll','game.toml'):
                shutil.copy2(player/name,project/name)
            for name in ('entities','worlds','materials','assets','shaders','localization','ui','scenarios','mods','animations'):
                if (player/name).is_dir():
                    shutil.copytree(player/name,project/name)
            sample_sources(ROOT/'samples'/sample, project)
        sample_sources(SAMPLE, root/'Studio')
        shutil.copytree(EXE.parent/'templates', root/'Studio/templates')
        shutil.copy2(ROOT/'docs/START.txt',root/'START.txt')
        for folder in ('Studio','Depot','Cleanup','Orbit','Line'):
            distribution_notices.verify_package(root/folder, 'forge.exe' if folder == 'Studio' else 'ForgePlayer.exe')
        subprocess.run([sys.executable, '-B', ROOT/'tools/sample_sources.py', root, '--create'],
                       cwd=ROOT, check=True, stdout=sys.stderr)
        smoke(root, Path(work)/'profile')
        require(not any(is_local_report(p) for p in root.rglob('*') if p.is_file()),
                'Local report in bundle')
        shutil.copytree(root, dest, ignore=shutil.ignore_patterns('*.lock'))
    with zipfile.ZipFile(archive, 'x', zipfile.ZIP_DEFLATED, compresslevel=3) as z:
        for path in sorted(dest.rglob('*')):
            if path.is_file():
                z.write(path, path.relative_to(dest.parent))
    with zipfile.ZipFile(archive) as z:
        require(z.testzip() is None, 'Archive checksum failed')
    with archive.open('rb') as f:
        digest = hashlib.file_digest(f, 'sha256').hexdigest()
    archive.with_suffix('.zip.sha256').write_text(f'{digest}  {archive.name}\n', encoding='ascii')
    print(json.dumps(dict(archive=str(archive), folder=str(dest), bytes=archive.stat().st_size,
                          sha256=digest, contract=contracts[0], **games, smoke=True)))


if __name__ == '__main__':
    main()
