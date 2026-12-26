"""Conservative project context under renames, deleted files and rapid edits."""
from integration import ROOT, invoke
from pathlib import Path
import tempfile
import json
import os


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

        rack=do('context','depot.rack')
        assert {e['kind']:e['status'] for e in rack['resources']}=={
            'modelSource':'located','placement':'located','geometry':'located'}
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
        assert invoke('validate',project=packed)['resourceEdges']>=3
        installed=invoke('context','depot.rack',project=packed)
        assert installed['coverage']['packaged'] and not installed['coverage']['errors']
        assert {e['kind']:e['status'] for e in installed['resources']}=={
            'modelSource':'notPackaged','placement':'notPackaged','geometry':'located'}

        original=do('context','depot.courier')
        assert original['entity']['id']==7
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
