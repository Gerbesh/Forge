"""Black-box checks and reproducible before/after captures, all offscreen."""
import json
import os
from pathlib import Path
import shutil
import struct
import subprocess
import tempfile

ROOT=Path(__file__).resolve().parents[1]
CLI=ROOT/'out/cli/forge.exe'
REVIEW=ROOT/'out/review-0.4.0'

def invoke(*args,project=None,ok=True):
    command=[CLI,*map(str,args)]
    if project: command.extend(['--project',project])
    result=subprocess.run(command,cwd=ROOT,encoding='utf-8',capture_output=True,timeout=60)
    if (result.returncode==0)!=ok:
        raise AssertionError((args,result.returncode,result.stdout[:1200],result.stderr[:500]))
    return json.loads(result.stdout)

def main():
    if not __debug__:raise RuntimeError('Assertions must be enabled')
    REVIEW.mkdir(exist_ok=True,parents=True)
    (ROOT/'.work').mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT/'.work',prefix='Forge QA с пробелами ') as temp:
        a,b=[Path(temp)/name for name in ['depot_a','depot_b']]
        for path in a,b:
            assert Path(invoke('create',path,'--3d')['project'])==path
            assert invoke('validate',project=path)['entities']==5
            assert 'exists' in invoke('create',path,'--3d',ok=False)['error']
        def do(*args,ok=True):return invoke(*args,project=a,ok=ok)
        file=b/'game.toml'
        original=file.read_bytes()
        file.write_bytes(original.replace(b'schema = 1',b'schema = 7'))
        assert 'incompatible' in invoke('inspect','world',project=b,ok=False)['error']
        file.write_bytes(original)
        assert do('context','depot.courier')['tests']
        do('command','dispatch','--expected',0,'--id','send1')
        do('simulate','--ticks',23)
        do('snapshot','carrying')
        blocked=do('simulate','--ticks',17)
        assert blocked['world']['state']=='Blocked' and blocked['world']['blockedBy']==18
        assert do('command','dispatch','--expected',0,'--id','send1')['receipt']['duplicate']
        do('command','clear','--expected',0,ok=False)
        oldhash=blocked['hash']
        assert do('inspect','world')['hash']==oldhash
        assert invoke('inspect','world',project=b)['world']['state']=='Idle'
        old={}
        def capture(tag,w,h):
            f=do('capture','--ui','--width',w,'--height',h)
            image=Path(f['png'])
            assert struct.unpack('>II',image.read_bytes()[16:24])==(w,h)
            shutil.copyfile(image,REVIEW/f'{tag}-{w}.png')
            return f
        for width,height in [(1920,1080),(2560,1440)]:
            old[width]=capture('blocked',width,height)
        do('fork','B','--point','carrying')
        do('command','clear')
        success=do('simulate','--ticks',73)
        assert success['tick']==96 and success['world']['delivered']==1
        assert do('replay')['matchesHead']
        assert do('replay','--branch','A')['hash']==oldhash
        for width,height in [(1920,1080),(2560,1440)]:
            new=capture('delivered',width,height)
            assert new['branch']=='B'
            before=old[width]
            def inspect(x,y,**kwargs):return do('inspect','pixel',x,y,'--frame',before['frame'])
            for item in (7,18):
                hit=inspect(**before['pixels'][str(item)])
                assert hit['id']==item and hit['branch']=='A' and hit['tick']==40
                assert hit['observation']['entity']==('depot.courier' if item==7 else 'depot.crate')
                if item==7:assert hit['observation']['blockedBy']==18
            btn=before['ui'][0]
            assert inspect(btn['x']+8,btn['y']+8)['observation']['kind']=='ui'
        assert do('simulate','--days',30)['world']['delivered']==1
        assert do('replay')['matchesHead']
        branches=do('branches')
        assert len([p for p in branches[1]['points'] if p['name'].startswith('_checkpoint_')])==8
        assert do('switch','A')['hash']==oldhash
        assert do('inspect','world')['world']['blockedBy']==18
        assert 'error' in do('inspect','pixel',0,0,'--frame','other',ok=False)
        report={'ok':True,'blocked':blocked,'delivered':success,'checkpoints':8,'resolutions':list(old)}
        (REVIEW/'delivery.json').write_text(json.dumps(report,indent=2),encoding='utf-8')
        print(json.dumps({k:v if not isinstance(v,dict) else v['world']['state'] for k,v in report.items()}))

if __name__=='__main__':main()
