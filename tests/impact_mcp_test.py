"""Verify live source edits, pinned versions, errors and read-only stdio operation."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

ROOT=Path(__file__).resolve().parents[1]
TOOL=ROOT/'tools/Impact'


def main():
    if not __debug__:
        raise RuntimeError('Assertions required')
    subprocess.run(['dotnet','build',TOOL,'--nologo','-v:q','-c','Release'],check=True,cwd=ROOT)
    (ROOT/'.work').mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT/'.work',prefix='Forge impact ') as folder:
        project=Path(folder)/'line'
        shutil.copytree(ROOT/'samples/line',project,ignore=shutil.ignore_patterns('dist','bin','obj','.forge'))
        cmd=['dotnet',TOOL/'bin/Release/net10.0/Impact.dll',ROOT/'out/cli/Forge.SDK.dll',
             'impact','--project',project,'--mcp']
        with subprocess.Popen(cmd,cwd=ROOT,stdin=subprocess.PIPE,stdout=subprocess.PIPE,text=True,
                              encoding='utf-8',creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0)) as child:
            seq=0
            def ask(method,params=None):
                nonlocal seq
                seq+=1
                child.stdin.write(json.dumps(dict(id=seq,jsonrpc="2.0",method=method,params=params or {}))+'\n')
                child.stdin.flush()
                r=json.loads(child.stdout.readline())
                assert r['id']==seq
                return r
            def query(kind,value,**opts):
                return ask('tools/call',dict(name='forge_impact',arguments=dict(kind=kind,value=value,**opts)))
            try:
                assert ask('tools/list')['error']['code']==-32600
                discovery=ask('server/discover')['result']
                protocol=discovery['supportedVersions'][0]
                meta={'io.modelcontextprotocol/protocolVersion':protocol}
                assert ask('tools/list',{'_meta':meta})['result']['tools'][0]['annotations']['readOnlyHint']
                assert ask('initialize',dict(protocolVersion='2025-11-25'))['result']['protocolVersion']=='2025-11-25'
                child.stdin.write('{"jsonrpc":"2.0","method":"notifications/initialized"}\n')
                result=query('entity','line.tram')['result']
                assert not result['isError']
                v1=result['structuredContent']['version']
                first=query('file','code/Architecture.cs',expectedVersion=v1)['result']['structuredContent']
                assert set(e['key'] for e in first['entities'])=={'line.tram','line.station','line.pier'}
                assert [e['symbol'] for e in first['entities'][0]['dependencies'][0]['witness']]==['BuildFrame','Tram','Eight']
                assert query('file','../outside')['result']['isError']
                assert query('file','game.toml',root='outside')['error']['code']==-32602
                assert query('entity','line.tram',expectedVersion='123')['error']['code']==-32602
                assert query('file','missing.cs')['result']['structuredContent']['testSelection']=='runFullSuite'
                assert not query('file','worlds/coast.fpg')['result']['structuredContent']['gaps']
                source=project/'code/Architecture.cs'
                before=source.read_bytes()
                source.write_bytes(before+b'\n// modified in editor\n')
                stale=query('entity','line.tram',expectedVersion=v1)['result']
                assert stale['isError'] and 'Stale' in stale['structuredContent']['error']
                v2=query('entity','line.tram')['result']['structuredContent']['version']
                assert v1!=v2
                source.write_bytes(before+b'\nclass Bad { void Test()=>BadName(); }')
                assert query('entity','line.tram')['result']['structuredContent']['testSelection']=='runFullSuite'
                source.write_bytes(before)
                assert query('entity','line.tram',expectedVersion=v1)['result']['structuredContent']['gaps']==[]
                # All files stay in place while JSON edges change behind a cached compilation.
                scenario=project/'assets/tram.json'
                scenario.parent.mkdir(exist_ok=True)
                entity=project/'entities/tram.json'
                item=json.loads(entity.read_text(encoding='utf-8'))
                item['links']['model'].append('assets/tram.json')
                entity.write_text(json.dumps(item))
                motion='animations/tram.json'
                (project/'animations').mkdir(exist_ok=True)
                (project/motion).write_text(json.dumps({'loop':{'$resource':'assets/tram.json'}}))
                for name in ('red','sky'):
                    (project/f'materials/{name}.json').write_text(json.dumps({'clip':{'$resource':motion}}))
                def link(name):
                    scenario.write_text(json.dumps({'styles':[{'$resource':name}]}))
                    return query('entity','line.tram')['result']['structuredContent']
                red=link('materials/red.json')
                assert red['resourceEdges']==4 and not red['gaps']
                stamp=scenario.stat().st_mtime_ns
                scenario.write_bytes(scenario.read_bytes().replace(b'red',b'sky'))
                os.utime(scenario,ns=(stamp,stamp))
                sky=query('file',motion)['result']['structuredContent']
                assert sky['binding']==red['binding'] and sky['version']!=red['version']
                witness=sky['entities'][0]['dependencies'][0]['witness']
                assert [s['file'] for s in witness]==['assets/tram.json','materials/sky.json',motion]
                assert not query('file','materials/red.json')['result']['structuredContent']['entities']
                for invalid in ('../escape.json','code/Coast.cs','shaders/missing.wgsl','assets//data.json'):
                    check=link(invalid)
                    assert check['gaps'] and check['testSelection']=='runFullSuite',check
                scenario.write_text(json.dumps({'$resource':motion,'surprise':True}))
                assert 'single $resource' in query('entity','line.tram')['result']['structuredContent']['gaps'][0]
                assert link('materials/red.json')['gaps']==[]
                assert not (project/'.forge').exists() and not (project/'obj').exists()
            finally:
                child.stdin.close()
                if child.wait(timeout=10)!=0:
                    raise RuntimeError('Impact server failed')
    path=ROOT/'out/review-0.4.0/impact-mcp.json'
    path.parent.mkdir(exist_ok=True,parents=True)
    data=dict(calls=seq,protocol=protocol,source=v1,staleRejected=True,refresh=True,noGameExecution=True)
    path.write_text(json.dumps(data,indent=2),'utf-8')
    print(data)


if __name__=='__main__':
    main()
