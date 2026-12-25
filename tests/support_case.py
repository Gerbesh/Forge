"""Synthetic Demo -> Full regression. Only our generated input is exported."""
import argparse
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import tempfile
import zipfile

ROOT=Path(__file__).resolve().parents[1]
OUT=ROOT/'out'
REFERENCE=ROOT/'tests/cases/depot-upgrade.json'


def installed(kind,project):
    # Read only the chosen game's checksummed local files, never write to the player.
    name=f'Forge-0.4.0-{kind}.zip'
    path=OUT/'Editions-0.4.0'/name
    expected={f:v for v,f in (s.split() for s in (ROOT/'docs/RELEASE-0.4.sha256').read_text('ascii').splitlines())}
    with path.open('rb') as f:
        assert hashlib.file_digest(f,'sha256').hexdigest()==expected[name]
    prefix=kind+'/players/Depot/'
    with zipfile.ZipFile(path) as archive:
        for member in archive.namelist():
            if not member.startswith(prefix):
                continue
            relative=Path(member[len(prefix):])
            if relative.parts[0] not in ('game.toml','Game.dll','worlds','assets','entities','localization',
                                         'materials','scenarios','shaders','ui','mods'):
                continue
            target=project/relative
            assert target.resolve().is_relative_to(project.resolve())
            target.parent.mkdir(parents=True,exist_ok=True)
            target.write_bytes(archive.read(member))


def test(root,editions,generate):
    cli=['dotnet',OUT/'runner/Forge.Runner.dll']
    def execute(folder,*args,ok=True,session='private-qa-name'):
        job=subprocess.run([*cli,*args,'--session',session,'--project',folder],cwd=root,capture_output=True,timeout=60)
        if job.returncode!=(0 if ok else 1):
            raise RuntimeError(f'{args} {job.stdout[-600:]} {job.stderr[-300:]}')
        return json.loads(job.stdout)
    depot=root/'depot'
    def game(*args,**kw):
        return execute(depot,*args,**kw)
    if editions:
        installed('Demo',depot)
    else:
        game('create',depot,'--sample','depot')
    game('command','dispatch','--id','do-not-export-this')
    before=game('simulate','--ticks','40')
    if editions:
        demo=root/'demo'
        depot.rename(demo)
        installed('Full',depot)
        shutil.copytree(demo/'.forge',depot/'.forge')
    assert game('inspect','world')==before
    game('command','clear')
    flags=['--inputs','--edition-step','40']
    stale=game('support','review',*flags)
    assert not stale['saved'] and not stale['sent']
    end=game('simulate','--ticks','56')
    assert end['tick']==96 and end['world']['delivered']==1
    game('support','export',*flags,'--confirm',stale['fingerprint'],ok=False)
    game('support','export',*flags,ok=False)
    assert not list(depot.rglob('*.case.json'))
    minimal=game('support','review')
    assert minimal['preview']['worlds'] is None and minimal['preview']['recording']['inputs'] is None
    limited=game('support','export','--confirm',minimal['fingerprint'])
    err=game('support','verify',limited['file'],ok=False)
    assert 'Missing input journal' in err['error']
    preview=game('support','review',*flags)
    game('support','export','--confirm',preview['fingerprint'],ok=False)
    saved=game('support','export',*flags,'--confirm',preview['fingerprint'])
    case=Path(saved['file'])
    raw=case.read_bytes()
    assert not saved['sent'] and saved['fingerprint']==hashlib.sha256(raw).hexdigest().upper()
    assert json.loads(raw)==preview['preview'] and len(preview['preview']['worlds'])==97
    assert all(value not in raw for value in (b'private-qa-name',b'do-not-export-this',str(root).encode()))
    same=game('support','verify',case)
    assert same['sameBuild'] and same['matches'] and same['demoToFullAt']==40
    if generate:
        assert editions and not REFERENCE.exists()
        REFERENCE.parent.mkdir(exist_ok=True)
        with REFERENCE.open('x',encoding='utf-8',newline='\n') as f:
            json.dump(preview['preview'],f,indent=2)
            f.write('\n')
    assert game('support','verify',REFERENCE)['matches']
    bad=root/'broken.json'
    altered=json.loads(raw)
    altered['worlds'][57]='0'*64
    bad.write_text(json.dumps(altered),encoding='utf-8')
    mismatch=game('support','verify',bad)
    assert mismatch['firstDifference']['tick']==57 and mismatch['differentTicks']==1
    for data in (raw.replace(b'"schema":1',b'"schema":1,"schema":1',1),
                 json.dumps({**altered,'path':'redacted'}).encode(),raw[:-1],b'x'*1048577):
        bad.write_bytes(data)
        game('support','verify',bad,ok=False)
    assert game('inspect','world')==end
    # Compile a faulty local upgrade. A dropped command affects state immediately.
    scratch=root/'fixture/depot'
    execute(scratch,'create',scratch,'--sample','depot')
    path=scratch/'code/Warehouse.cs'
    code=path.read_text('utf-8')
    trigger='world.Command(input.Action,input.X,input.Z);'
    assert code.count(trigger)==1
    path.write_text(code.replace(trigger,'if(input.Action!="clear") '+trigger),encoding='utf-8')
    broken=execute(scratch,'support','verify',REFERENCE,session='broken')
    assert not broken['matches'] and broken['firstDifference']['tick']==40
    assert broken['firstDifference']['actions']==['clear']
    path.write_text(code,encoding='utf-8')
    fixed=execute(scratch,'support','verify',REFERENCE,session='broken')
    assert fixed['matches'] and fixed['steps']==97
    assert not (scratch/'.forge/runner').exists()
    return dict(ok=True,installedEditions=editions,steps=same['steps'],firstDifference=40,
                transientDifference=57,restored=fixed['matches'],reportBytes=len(raw),sent=False)


if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--editions',action='store_true')
    parser.add_argument('--generate',action='store_true')
    args=parser.parse_args()
    if not __debug__:
        raise RuntimeError('Assertions required')
    with tempfile.TemporaryDirectory(prefix='Forge case ') as folder:
        print(json.dumps(test(Path(folder),args.editions,args.generate)))
