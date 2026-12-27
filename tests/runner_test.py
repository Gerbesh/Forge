"""Exercise an installed Runner outside its checkout. No interactive surfaces."""
import argparse
import json
from pathlib import Path
import shutil
import struct
import subprocess
import sys
import tempfile
import zlib

ROOT=Path(__file__).resolve().parents[1]
# Windows reference runs. Contracts include native binaries, world digests do not.
EXPECTED={
    'delivery':('depot',1,120,'d11b3385660d42cd610d8e0b56a8f73a17abbdc9ce35fe96414e57dd8388f5d1'),
    'waypoints':('depot',1,320,'5559e2a8e225ac76683857f019ad056375552a6cd51ab385680f6c8a83b10a53'),
    'exit':('cleanup',75,320,'11F408A10C994ADCCD66A8C01DDBFF086ACE899569A0758EAFD2A754BB8E7D84'),
    'cafe':('cleanup',56,320,'CC537387A93A2D30C22FCE6DEE272B671A4A169A8330DB3FE6D23F059173D0D6'),
    'orbit':('orbit',84,240,'E9EE3EB72BC07C3E8E73AF5F121272FFC9442D0ADDC28F0E1B357254ED81B720'),
    'ferry':('line',26,310,'D54257E7E796FB78EEE410D2A5C82033692C6103238AE14AB9CF8F2A146675F2')
}


def check_png(path,w,h,min_values=31):
    data=Path(path).read_bytes()
    assert data[:8]==b'\x89PNG\r\n\x1a\n'
    pos=8
    for name in (b'IHDR',b'IDAT',b'IEND'):
        size=struct.unpack_from('>I',data,pos)[0]
        chunk=data[pos+4:pos+8+size]
        assert chunk[:4]==name and zlib.crc32(chunk)==struct.unpack_from('>I',data,pos+8+size)[0]
        if name==b'IHDR':
            assert struct.unpack('>IIBBBBB',chunk[4:])==(w,h,8,6,0,0,0)
        elif name==b'IDAT':
            raw=zlib.decompress(chunk[4:])
            assert len(raw)==h*(w*4+1) and not any(raw[::w*4+1])
            assert len(set(raw[1::101]))>=min_values,path
        pos+=size+12
    assert pos==len(data)


def exercise(root,render):
    app=root/'CLI tools'
    shutil.copytree(ROOT/'out/runner',app)
    cli=['dotnet',app/'Forge.Runner.dll']
    def call(*args,ok=True):
        proc=subprocess.run([*cli,*map(str,args)],cwd=root,capture_output=True,timeout=120)
        if proc.returncode!=(0 if ok else 1):
            raise RuntimeError(f'{args}: {proc.stdout[-700:]} {proc.stderr[-700:]}')
        return json.loads(proc.stdout)
    doctor=call('doctor')
    assert all((app/file).is_file() for file in doctor['native'])
    cases={}
    for name,(game,score,tick,digest) in EXPECTED.items():
        if not (root/game).exists():
            call('create',game,'--sample',game)
            call('validate','--project',game)
        dest=['--project',game,'--session',name]
        observed=call('scenario',name,*dest)
        assert observed['score']==score and observed['tick']==tick and observed['hash']==digest,observed
        assert observed['replay'] and call('replay',*dest)['matchesHead']
        assert 'unused' in call('scenario',name,*dest,ok=False)['error']
        assert call('inspect','world',*dest)['hash']==digest
        cases[name]=observed['hash']
    # Retain exact intervals even when rendering is off. Replay and profiling
    # a copied scenario must not change the stored session.
    profile=['--project','depot','--scenario','delivery','--frames',120,'--record']
    plain=call('profile',*profile)
    assert plain.get('timeline') is None
    for limit in [0, -1, 257]:
        call('profile',*profile,'--slow-frames',limit,ok=False)
        # Invalid options must fail before loading a project or opening SDL.
        error=call('play','--project','missing','--slow-frames',limit,ok=False)
        assert '1..256' in error['error'],error

    def verify_trace(result,capacity):
        t=result['timeline']
        assert result['steps']==t['frames'] and t['budgetMs']>0
        work=t['work']
        assert work['waitPhase'] is None and work['workMs']==t['elapsedMs']
        assert work['overBudget']==t['overBudget'] and 0<len(work['ranges'])<=128
        assert work['ranges'][0]['first']==1 and work['ranges'][-1]['last']==t['frames']
        assert t['overBudget']>=t['over33']>=t['over50']>=0
        assert len(t['slowest'])==min(t['frames'],capacity)
        assert abs(sum(t['phasesMs'].values())+t['unmarkedMs']-t['elapsedMs'])<1e-5
        assert len(set(row['frame'] for row in t['slowest']))==len(t['slowest'])
        assert t['slowest'][0]['wallMs']==result['wallMs']['max']
        assert t['slowest']==sorted(t['slowest'],key=lambda row:(-row['wallMs'],row['frame']))
        for row in t['slowest']:
            assert 0<row['frame']<=t['frames'] and row['tick']==row['frame']
            assert abs(sum(row['phasesMs'].values())+row['unmarkedMs']-row['wallMs'])<1e-5
            assert row['startMs']>=0 and row['startMs']+row['wallMs']<=t['elapsedMs']+1e-5
            assert min(row[k] for k in ('allocatedBytes','gcPauseMs','jitMs','gen0','gen1','gen2'))>=0
            assert row['gpuScreenMs'] is None and row['reused'] is None
            if result['mode']=='headless':
                assert row['phasesMs']['render']==0 and row['gpuWorldMs'] is None
            else:
                assert row['phasesMs']['render']>0
                if result['gpuMs'] is not None:assert row['gpuWorldMs']>=0

    traced=call('profile',*profile,'--slow-frames',7)
    verify_trace(traced,7)
    assert traced['finalHash']==plain['finalHash']==cases['delivery']
    source=root/'profile.json'
    target=root/'timings.html'
    tool=[sys.executable,'-B',ROOT/'tools/timeline.py',source,'--out',target]
    # The report can contain user-defined labels. Even literal script tags stay data.
    label='</script><script>alert(1)</script>'
    for r in [traced['timeline'], *traced['timeline']['slowest']]:
        r['phasesMs'][label]=r['phasesMs'].pop('simulation')
    source.write_text(json.dumps(traced),encoding='utf-8')
    subprocess.run(tool,check=True,capture_output=True,timeout=10)
    html=target.read_text(encoding='utf-8')
    assert label not in html and 'alert(1)' in html and '{{TIMELINES}}' not in html
    assert subprocess.run(tool,capture_output=True,timeout=10).returncode
    target.unlink()
    w=traced['timeline']['work']
    first=w['ranges'][0]
    for obj,key,bad in [(w,'waitPhase','invalid'),(w,'workMs',-1),(w,'p50UpperMs',1001),
                        (first,'first',2),(first,'peakFrame',-1),(first,'peakMs',first['wallMs']+1),
                        (first,'allocatedBytes',first['allocatedBytes']+10)]:
        value=obj[key]
        obj[key]=bad
        source.write_text(json.dumps(traced),encoding='utf-8')
        assert subprocess.run(tool,capture_output=True,timeout=10).returncode and not target.exists()
        obj[key]=value
    traced['timeline']['slowest'][0]['wallMs']+=100
    source.write_text(json.dumps(traced),encoding='utf-8')
    assert subprocess.run(tool,capture_output=True,timeout=10).returncode and not target.exists()
    if render:
        verify_trace(call('benchmark','--project','depot','--scenario','delivery','--render',
                          '--width',1920,'--height',1080,'--frames',5,'--slow-frames',8),8)
    path=['--project','depot','--session','draw']
    flags=['command','route','--via']
    points=[[-5,-3],[-2,-3],[-1,0],[2,1],[5,3]]
    for data in ('[[0,1]]','[[1]]','[[1,2],[1,2]]','[[1,2.1]]'):
        call(*flags,data,*path,ok=False)
    assert call('inspect','world',*path)['revision']==0
    send=[*flags,json.dumps(points),'--id','drawn','--expected',0,*path]
    assert not call(*send)['receipt']['duplicate']
    assert call(*send)['receipt']['duplicate']
    call('simulate','--ticks',120,*path)
    source=call('context','depot.courier','--code',1,*path)
    assert source['active']=='code/SimulationNavigation.cs#Plan' and source['tick']==120
    assert source['location']['status']=='located' and source['workspace']=='current'
    offset=source['location']['line']-source['firstLine']
    assert 'Plan(' in source['lines'][offset]
    call('context',7,'--code',0,*path,ok=False)
    call('command','clear',*path)
    assert call('simulate','--ticks',200,*path)['hash']==cases['waypoints']
    packet=call('support','preview','--inputs',*path)['packet']
    assert packet['inputs'][0]['via']==points and 'via' not in packet['inputs'][1]
    report=root/'path.json'
    report.write_text(json.dumps(packet),encoding='utf-8')
    assert call('support','replay',report,*path)['matches']
    packet['inputs'][0]['via']=[{'note':'not a coordinate'}]
    report.write_text(json.dumps(packet),encoding='utf-8')
    call('support','replay',report,*path,ok=False)
    dest=['--project','line','--session','ferry']
    call('fork','market','--tick',99,*dest)
    for op,arg in [('simulate','1'),('command','board'),('simulate','120'),('command','pass'),('simulate','80')]:
        call(op,*(['--ticks'] if op=='simulate' else []),arg,*dest)
    branches=call('compare','A','market',*dest)
    assert branches['left']['score']==26 and branches['right']['score']==19 and branches['commonInputs']==1
    assert call('replay',*dest)['matchesHead']
    assert not (root/'line/.forge/sessions').exists()
    call('capture','--ui',*dest,ok=False)
    requests=[('initialize',{'protocolVersion':'2025-11-25'}),('tools/list',{}),
              ('tools/call',{'name':'forge_inspect_world','arguments':{}}),
              ('tools/call',{'name':'forge_context','arguments':{'entity':'line.tram'}})]
    if render:
        for opts in (dict(shading="deferred",view="light",bloom="on"),{}):
            requests.append(('tools/call',dict(name='forge_capture',arguments=opts)))
    lines=''.join(json.dumps(dict(jsonrpc='2.0',method=method,params=p,id=i))+'\n'
                  for i,(method,p) in enumerate(requests))
    replies=subprocess.run([*cli,'mcp',*dest],input=lines.encode(),capture_output=True,check=True,cwd=root,timeout=60)
    _,catalog,state,context,*frames=[json.loads(line)['result'] for line in replies.stdout.splitlines()]
    names={t['name'] for t in catalog['tools']}
    assert len(names)==15 and {'forge_capture','forge_inspect_region'}<=names and 'forge_capture_ui' not in names
    assert state['structuredContent']['branch']=='market'
    coverage=context['structuredContent']['coverage']
    assert coverage['workspace']=='current' and len(coverage['contract'])==64
    captures=[]
    assert '--shading' in call('design','--shading','unknown',*dest,ok=False)['error']
    assert '3D' in call('design','--shading','deferred','--project','orbit',ok=False)['error']
    assert '--layers' in call('capture','--layers','bad',*dest,ok=False)['error']
    assert '3D' in call('capture','--layers','all','--project','orbit',ok=False)['error']
    assert 'color' in call('capture','--layers','all','--view','normals',*dest,ok=False)['error']
    assert '3D' in call('reconstruct','--method','taa','--project','orbit',ok=False)['error']
    assert 'DLAA' in call('reconstruct','--method','dlaa','--preset','quality',*dest,ok=False)['error']
    for option in ('--ray-shadows','--reflections'):
        assert option in call('reconstruct','--method','off',option,'bad',*dest,ok=False)['error']
    assert 'forge_reconstruct' not in names
    if render:
        # A stock installation has no vendor SDK. Keep the requested method
        # distinct from the algorithm that produced each captured frame.
        probe=root/'no module.png'
        opts=['reconstruct','--method','fsr','--frames',3,'--output',probe,*dest]
        result=call(*opts)
        assert not result['enabled'] and result['modulePresent'] is False
        assert result['rayShadowsRequested']==result['rayShadowsActive']=='Off'
        assert not result['reflectionsRequested'] and not result['reflectionsActive']
        assert result['requested']=='fsr' and result['reason'] and result['fallbackFrames']==3
        assert result['frames']==[{'actual':'Taa','pass':'Disabled'}]*3
        assert (result['sourceWidth'],result['sourceHeight'])==(1920,1080)
        check_png(probe,1920,1080)
        assert 'PNG' in call(*opts,ok=False)['error']
        diagnostic,normal=[item['structuredContent'] for item in frames]
        assert diagnostic['design']['shading']=='deferred' and diagnostic['design']['view']=='light'
        assert not diagnostic['design']['bloom'] and normal['design']['bloom']
        assert normal['design']['shading']=='forward' and normal['design']['view']=='color'
        assert normal['pixels']==diagnostic['pixels'] and normal['worldHash']==diagnostic['worldHash']
        assert Path(normal['png']).read_bytes()!=Path(diagnostic['png']).read_bytes()
        for w,h in [(1920,1080),(2560,1440)]:
            shot=call('capture','--width',w,'--height',h,'--light','dusk',*dest)
            check_png(shot['png'],w,h)
            xy=shot['pixels']['71']
            pixel=call('inspect','pixel',xy['x'],xy['y'],'--frame',shot['frame'],*dest)
            assert pixel['id']==71 and pixel['tick']==300 and 0<pixel['depth']<1
            assert shot['design']['bloom'] and shot['streaming']['resident']<=7
            assert shot['design']['shading']=='forward' and shot['passesMs']['lighting']==-1
            alt=call('capture','--width',w,'--height',h,'--light','dusk','--shading','deferred','--layers','all',*dest)
            check_png(alt['png'],w,h)
            assert alt['design']['shading']=='deferred' and alt['design']['bloom']
            assert (alt['passesMs']['lighting']>=0)==(alt['gpuMs']>=0)
            assert alt['worldHash']==shot['worldHash'] and alt['pixels']==shot['pixels']
            again=call('inspect','pixel',xy['x'],xy['y'],'--frame',alt['frame'],*dest)
            assert again['id']==pixel['id'] and again['depth']==pixel['depth']
            assert again['position']==pixel['position'] and len(again['position'])==3
            assert not pixel['surface'] and 0 <= again['surface']['peak']
            for key in ('objects','depth','light','normals','sun','peak'):
                check_png(alt['layers'][key],w,h,4)
            captures.append(dict(device=shot['device'],width=w,height=h,triangles=shot['triangles'],
                                 forward=shot['passesMs'],deferred=alt['passesMs']))
        # A detached archive contains neither a project nor a compatible simulation.
        # Only immutable frame inspection should work, without creating a writer lock.
        archive=root/'archive'
        for item,expected in ((shot,pixel),(alt,again)):
            path=Path(item['png']).parent
            copy=archive/path.relative_to(root/'line')
            shutil.copytree(path,copy)
            args=['inspect','pixel',xy['x'],xy['y'],'--frame',item['frame'],'--session','ferry','--project',archive]
            assert call(*args)==expected
            query=['inspect','region',0,0,item['width'],item['height'],*args[4:]]
            area=call(*query)['selection']
            assert area['objectPixels']==sum(p['count'] for p in item['pixels'].values())
            assert area['totalObjects']==len(item['pixels'])
            assert call('inspect','region',xy['x'],xy['y'],1,1,*args[4:])['selection']['objects'][0]['id']==71
            assert 'branch' in call(*query,'--branch','A',ok=False)['error']
            call(*query,'--limit',0,ok=False)
            assert 'branch' in call(*args,'--branch','A',ok=False)['error']
            assert not (copy.parent.parent/'writer.lock').exists()
            if item['layers']:
                (copy/'layers.zip').write_bytes(b'truncated')
                call(*args,ok=False)
                call(*query,ok=False)
        call('inspect','world','--project',archive,'--session','ferry',ok=False)
    return dict(platform=doctor['platform'],worlds=cases,branches=[26,19],tools=len(names),captures=captures)


if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--render',action='store_true')
    parser.add_argument('--report',type=Path)
    args=parser.parse_args()
    if not __debug__:
        raise RuntimeError('Assertions required')
    with tempfile.TemporaryDirectory(prefix='Forge QA ') as d:
        result=exercise(Path(d),args.render)
    report=json.dumps(result,indent=2)
    if args.report:
        args.report.parent.mkdir(parents=True,exist_ok=True)
        args.report.write_text(report+'\n',encoding='utf-8')
    print(report)
