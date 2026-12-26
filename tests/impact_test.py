"""Static dependency analysis on four templates and an isolated overload regression."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

ROOT=Path(__file__).resolve().parents[1]
TOOL=ROOT/'tools/Impact'
SDK=ROOT/'out/cli/Forge.SDK.dll'


def main():
    if not __debug__:
        raise RuntimeError('Assertions required')
    subprocess.run(['dotnet','build',TOOL,'-c','Release','--nologo','-v:q'],cwd=ROOT,check=True)
    (ROOT/'.work').mkdir(exist_ok=True)
    stats={}
    def query(folder,mode,name,ok=True):
        cmd=['dotnet',TOOL/'bin/Release/net10.0/Impact.dll',SDK,'impact','--project',folder,mode,name]
        r=subprocess.run(cmd,cwd=ROOT,capture_output=True,timeout=45)
        assert r.returncode==(0 if ok else 2),r.stderr[:500]
        return json.loads(r.stdout)

    for project,path,entity,expected in [
        ('depot','code/CourierPose.cs','depot.courier',['Courier','Sample']),
        ('orbit','mods/bonus.lua','orbit.probe',['Configure',None]),
        ('line','code/Architecture.cs','line.tram',['BuildFrame','Tram','Eight']),
        ('cleanup','code/Art.cs','cleanup.robot',['Robot'])
    ]:
        root=ROOT/'samples'/project
        data=query(root,'--file',path)
        selected=next(e for e in data['entities'] if e['key']==entity)
        assert [x['symbol'] for x in selected['dependencies'][0]['witness']]==expected
        assert data['edges']>0 and data['tests']
        if project=='depot':
            assert data['testSelection']=='runFullSuite' and len(data['gaps'])==1 and '#Reject' in data['gaps'][0]
        else:
            assert data['testSelection']=='declaredCandidates' and not data['gaps'],data['gaps']
        reverse=query(root,'--entity',entity)
        assert [e['key'] for e in reverse['entities']]==[entity]
        paths={d['file'] for d in reverse['entities'][0]['dependencies']}
        assert {path,'game.toml','shaders/grade.wgsl','ui/order.json'}<=paths
        if project=='line':
            assert 'worlds/coast.fpg' in paths
        assert data['version']==reverse['version']
        stats[project]={k:data[k] for k in ('files','members','edges','version','testSelection','gaps')}
        stats[project]['affected']=[e['key'] for e in data['entities']]

    with tempfile.TemporaryDirectory(dir=ROOT/'.work',prefix='Forge models ') as folder:
        project=Path(folder)/'game'
        shutil.copytree(ROOT/'samples/depot',project,ignore=shutil.ignore_patterns('dist','bin','obj','.forge'))
        for path in ('materials/courier.json','animations/courier.json'):
            hit=query(project,'--file',path)
            assert [e['key'] for e in hit['entities']]==['depot.courier']
            trace=hit['entities'][0]['dependencies'][0]['witness']
            assert [s['file'] for s in trace]==['assets/courier/look.json',path]
        manifest='assets/rack/manifest.json'
        for path in ('models/rack.glb','models/rack.glb.forge.json'):
            hit=query(project,'--file',path)
            assert [e['key'] for e in hit['entities']]==['depot.rack']
            assert [s['file'] for s in hit['entities'][0]['dependencies'][0]['witness']]==[manifest,path]
        src=project/'models/rack.glb'
        data=src.read_bytes()
        stamp=src.stat().st_mtime_ns
        src.write_bytes(data[:-1]+bytes([data[-1]^1]))
        os.utime(src,ns=(stamp,stamp))
        changed=query(project,'--file','models/rack.glb')
        assert changed['version']!=hit['version'] and any('stale modelSource' in g for g in changed['gaps'])
        src.unlink()
        missing=query(project,'--file','models/rack.glb')
        assert missing['entities'][0]['key']=='depot.rack' and any('missing modelSource' in g for g in missing['gaps'])

    with tempfile.TemporaryDirectory(dir=ROOT/'.work',prefix='Forge impact ') as folder:
        project=Path(folder)
        for area in ('entities','code','scenarios'):
            (project/area).mkdir()
        for f in ('game.toml','Game.csproj'):
            shutil.copyfile(ROOT/'samples/depot'/f,project/f)
        entity=dict(schema=1,key='test.runner',id=7,related=[],
                    links={'model':['code/Owner.cs#Go'],'tests':['scenarios/check.json']})
        (project/'entities/runner.json').write_text(json.dumps(entity))
        (project/'scenarios/check.json').write_text('{}')
        source=project/'code/Owner.cs'
        source.write_text('class Owner { public int Go()=>Labels.Find(1); } // Labels.Find("1")')
        for kind in ('int','string'):
            (project/f'code/{kind}.cs').write_text(
                'static partial class Labels { public static int Find('+kind+' x)=>42; }')
        initial=query(project,'--file','code/int.cs')
        assert initial['entities'][0]['key']=='test.runner' and not initial['gaps']
        other=query(project,'--file','code/string.cs')
        assert not other['entities'] and other['testSelection']=='runFullSuite'
        stamp=source.stat().st_mtime_ns
        source.write_text('class Owner { public int Go()=>Labels.Find("1"); } // Labels.Find(1)')
        os.utime(source,ns=(stamp,stamp))
        changed=query(project,'--file','code/string.cs')
        assert changed['version']!=initial['version'] and changed['entities'] and not changed['gaps']
        (project/'scenarios/check.json').unlink()
        partial=query(project,'--entity','test.runner')
        assert 'Missing catalog dependency scenarios/check.json' in partial['gaps']
        assert partial['testSelection']=='runFullSuite'
        source.write_text('class Owner { public int Go()=>MissingCall(); }')
        broken=query(project,'--entity','test.runner')
        assert any('CS0103' in gap for gap in broken['gaps']) and broken['testSelection']=='runFullSuite'
        assert query(project,'--entity','old.name',False)['testSelection']=='runFullSuite'
    target=ROOT/'out/review-0.4.0/impact.json'
    target.parent.mkdir(exist_ok=True,parents=True)
    target.write_text(json.dumps(stats,indent=2),encoding='utf-8')
    print({k:v['edges'] for k,v in stats.items()},'overload, edit, missing resource and broken call verified')


if __name__=='__main__':
    main()
