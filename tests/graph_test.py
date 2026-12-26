"""Conservative project context under renames, deleted files and rapid edits."""
from integration import CLI, ROOT, invoke
import hashlib
import subprocess
from pathlib import Path
import tempfile
import json
import os


def pinned_catalog(project):
    # A long-lived game MCP process must keep its snapshot when the editor modifies
    # a link, deletes the original dependency, or writes an incomplete catalog.
    with subprocess.Popen([CLI,'mcp','--project',project,'--session','pinned'],cwd=ROOT,
                          stdin=subprocess.PIPE,stdout=subprocess.PIPE,text=True,encoding='utf-8',
                          creationflags=getattr(subprocess,'CREATE_NO_WINDOW',0)) as child:
        seq=0
        def ask(method,params,reject=False):
            nonlocal seq
            seq+=1
            child.stdin.write(json.dumps(dict(id=seq,jsonrpc='2.0',method=method,params=params))+'\n')
            child.stdin.flush()
            result=json.loads(child.stdout.readline())
            if reject:
                assert result['id']==seq and result['error']['code']==-32602,result
                return
            assert result['id']==seq and 'result' in result,result
            return result['result']
        def context(**kwargs):
            response=ask('tools/call',dict(name='forge_context',arguments={'entity':'7',**kwargs}))
            assert not response['isError'],response
            return response['structuredContent']
        try:
            ask('initialize',dict(protocolVersion='2025-11-25',capabilities={},clientInfo=dict(name='graph',version='1')))
            child.stdin.write('{"jsonrpc":"2.0","method":"notifications/initialized"}\n')
            initial=context()
            assert initial['coverage']['workspace']=='current'
            code=context(code=1)
            location=code['location']
            assert code['active']==initial['instance']['source']=='code/World.cs#Command'
            assert location['symbol']=='Command' and code['version']==initial['coverage']['version']
            data=(project/location['path']).read_bytes()
            assert hashlib.sha256(data).hexdigest().upper()==code['digest']
            assert code['lines'][location['line']-code['firstLine']]==data.decode('utf-8-sig').splitlines()[location['line']-1]
            test=next(i for i,d in enumerate(code['declarations'],1) if d['kind']=='tests')
            assert context(code=test)['location']['symbol']=='Run'
            ask('tools/call',dict(name='forge_context',arguments={'entity':'7','code':0}),reject=True)
            ask('tools/call',dict(name='forge_context',arguments={'entity':'7','code':'../World.cs'}),reject=True)
            for path,modified,status in [
                ('code/World.cs',b'// editor buffer\n'+data, 'modified'),
                ('code/World.cs',None, 'modified'),
                ('assets/courier/look.json',b'{"schema":1}', 'modified'),
                ('animations/courier.json',None,'modified'),
                ('entities/courier.json',b'{','unavailable')
            ]:
                file=project/path
                data=file.read_bytes()
                if modified is None:
                    file.unlink()
                else:
                    file.write_bytes(modified)
                active=context()
                assert context(code=1)=={**code,'workspace':status}
                assert active['coverage']['workspace']==status and active['testSelection']=='runFullSuite'
                assert active['coverage']['version']==initial['coverage']['version']
                assert active['resources']==initial['resources'] and active['instance']==initial['instance']
                file.write_bytes(data)
                assert context()==initial
        finally:
            child.stdin.close()
            assert child.wait(timeout=10)==0


def main():
    if not __debug__:
        raise RuntimeError('Assertions must be enabled')
    (ROOT/'.work').mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT/'.work') as folder:
        project=Path(folder)/'sample'
        invoke('create',project,'--3d')
        count=0
        def do(*args,ok=True):
            nonlocal count
            count+=1
            return invoke(*args,'--session',f'check{count}',project=project,ok=ok)

        pinned_catalog(project)
        assert do('context','7','--code',1)['location']['symbol']=='Command'
        assert 'declaration' in do('context','7','--code',999,ok=False)['error']
        rack=do('context','depot.rack')
        assert {e['kind']:e['status'] for e in rack['resources']}=={
            'modelSource':'located','placement':'located','geometry':'located','resource':'located'}
        model=project/'models/rack.glb'
        side=project/'models/rack.glb.forge.json'
        geometry=project/'assets/rack/geometry.bin'
        for file in (model,side,geometry):
            data=file.read_bytes()
            if file==side:
                info=json.loads(data)
                side.write_text(json.dumps(info,indent=2))
                assert do('validate')['resourceEdges']>=3
                info['pivot']='other'
                file.write_text(json.dumps(info))
            else:
                file.write_bytes(data+b'!')
            error=do('validate',ok=False)['error']
            assert 'stale' in error and file.name in error,error
            assert 'repack' in do('build','windows','--dev',ok=False)['error']
            file.write_bytes(data)
        original_side=side.read_bytes()
        side.unlink()
        assert 'missing placement' in do('validate',ok=False)['error']
        assert do('context','depot.rack')['testSelection']=='runFullSuite'
        side.write_bytes(original_side)

        packed=Path(do('build','windows','--dev')['exe']).parent
        assert not (packed/'models').exists()
        assert 'No pinned' in invoke('context','7','--code',1,project=packed,ok=False)['error']
        # A source collection belongs to one exact binary, even after an update.
        digest=hashlib.sha256((packed/'Game.dll').read_bytes()).hexdigest().upper()
        sources=packed/'authoring/sources'
        archived=sources/('0'*64)/'code/World.cs'
        archived.parent.mkdir(parents=True)
        archived.write_bytes((project/'code/World.cs').read_bytes())
        assert 'No pinned' in invoke('context','7','--code',1,project=packed,ok=False)['error']
        archived.parents[1].rename(sources/digest)
        page=invoke('context','7','--code',1,project=packed)
        assert page['location']['status']=='archived' and page['location']['symbol']=='Command'
        (sources/digest).rename(archived.parents[1])
        assert invoke('validate',project=packed)['resourceEdges']>=3
        installed=invoke('context','depot.rack',project=packed)
        assert installed['coverage']['packaged'] and not installed['coverage']['errors']
        assert all(a['free'] and not a['reachable'] for a in installed['instance']['access'])
        invoke('command','dispatch',project=packed)
        blocked=invoke('simulate','--ticks',40,project=packed)
        assert blocked['world']['state']=='Blocked'
        assert all(not a['reachable'] for a in invoke('inspect','entity',197,project=packed)['access'])
        invoke('command','clear',project=packed)
        opened=invoke('inspect','entity',197,project=packed)['access']
        assert {a['name']:a['steps'] for a in opened}=={'left':5,'right':7}
        assert all(a['free'] and a['reachable'] for a in opened)
        assert {e['kind']:e['status'] for e in installed['resources']}=={
            'modelSource':'notPackaged','placement':'notPackaged','geometry':'located','resource':'located'}

        original=do('context','depot.courier')
        assert original['entity']['id']==7
        assert {e['pointer']:e['target'] for e in original['resources']}=={
            '/material/$resource':'materials/courier.json','/animation/$resource':'animations/courier.json',
            '/panel/$resource':'ui/panel.json'}
        assert invoke('context','depot.courier',project=packed)['resources']==original['resources']
        material=project/'materials/courier.json'
        animation=project/'animations/courier.json'
        assert (packed/'animations/courier.json').read_bytes()==animation.read_bytes()
        for file,field,value in ((animation,'bounce',-1),(animation,'armSwing',1),
                                  (material,'jacket','#FF0'),(material,'hair','1234567'),
                                  (animation,'extra',1),(material,'schema',2)):
            data=file.read_bytes()
            doc=json.loads(data)
            doc[field]=value
            file.write_text(json.dumps(doc))
            error=do('validate',ok=False)['error']
            assert file.relative_to(project).as_posix() in error,error
            file.write_bytes(data)
        for text in ['{}','null','{"schema":1,"schema":1}', '{"schema":null}']:
            data=animation.read_bytes()
            animation.write_text(text)
            assert 'animations/courier.json' in do('validate',ok=False)['error']
            animation.write_bytes(data)
        def walk(name):
            def run(*cmd):
                return invoke(*cmd,'--session',name,project=project)
            run('command','dispatch')
            state=run('simulate','--ticks',5)
            return state['hash'],run('inspect','entity',7)['pose']
        hash1,pose1=walk('normal')
        data=animation.read_bytes()
        stamp=animation.stat().st_mtime_ns
        doc=json.loads(data)
        doc.update(bounce=.020,headSway=.12,footLift=.08)
        animation.write_text(json.dumps(doc))
        os.utime(animation,ns=(stamp,stamp))
        hash2,pose2=walk('custom')
        assert hash1==hash2 and pose1['headYaw']!=pose2['headYaw'] and pose1['legs']!=pose2['legs']
        assert do('context','7')['coverage']['version']!=original['coverage']['version']
        animation.write_bytes(data)
        assert {(edge['kind'],edge['symbol']) for edge in original['links']} >= {
            ('systems','Plan'),('tests','Run'),('model','Courier'),('saves','Restore')}
        assert original['testSelection']=='declaredCandidates'
        for file in (project/'entities').glob('*.json'):
            file.write_text(file.read_text('utf-8').replace('depot.courier','depot.runner'),encoding='utf-8')
        assert 'not found' in do('context','depot.courier',ok=False)['error']
        changed=project/'entities/courier.json'
        obj=json.loads(changed.read_text(encoding='utf-8'))
        obj['links']['model']=['assets/runner.mesh']
        changed.write_text(json.dumps(obj),encoding='utf-8')
        assert 'assets/runner.mesh' in do('validate',ok=False)['error']
        partial=do('context','7')
        assert partial['testSelection']=='runFullSuite' and partial['coverage']['errors']
        asset=project/'assets/runner.mesh'
        asset.parent.mkdir(exist_ok=True)
        asset.write_bytes(b'AAAA')
        stamp=asset.stat().st_mtime_ns
        a=do('context','depot.runner')
        asset.write_bytes(b'BBBB')
        os.utime(asset,ns=(stamp,stamp))
        b=do('context','7')
        assert both_ok(a,b) and a['coverage']['version']!=b['coverage']['version']
        assert do('validate')['entities']==5
        obj['links']['model']=['../outside.mesh']
        changed.write_text(json.dumps(obj),encoding='utf-8')
        assert 'invalid project-local path' in do('validate',ok=False)['error']
        print(json.dumps(dict(ok=True,calls=count,renamed=b['entity']['key'],changesDetected=True)))


def both_ok(a,b):
    return all(x['coverage']['status']=='declared' and x['instance']['id']==7 and x['tests'] for x in (a,b))


if __name__=='__main__':
    main()
