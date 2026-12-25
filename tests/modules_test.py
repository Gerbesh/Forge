"""Change drop solvers, score modules and rules without modifying game code."""
from integration import ROOT,REVIEW,invoke
from pathlib import Path
import tempfile
import json


def main():
    if not __debug__:
        raise RuntimeError("Run with assertions")
    report = {}
    with tempfile.TemporaryDirectory(dir=ROOT/'.work',prefix='Orbit modules ') as tmp:
        folder=Path(tmp)/'orbit'
        invoke('create',folder,'--2d')
        rules=folder/'mods/rules.json'
        version=0
        def call(*args,ok=True):
            return invoke(
                *args,'--session',f'mod{version}',project=folder,ok=ok)
        def trial(key,language,solver='rapier',abi=1,error=None,last='right'):
            nonlocal version
            version+=1
            rules.write_text(json.dumps(dict(abi=abi,language=language,solver=solver)),encoding='utf-8')
            if error:
                failure=call('validate',ok=False)
                assert error in failure['error'],failure
                assert not (folder/f'.forge/sessions/mod{version}/session.json').exists()
                report[key]=dict(rejected=True)
                return
            assert call('validate')['entities']==3
            call('command','center')
            at10=call('simulate','--ticks',10)
            call('snapshot','fall')
            assert call('replay','--point','fall')['hash']==at10['hash']
            call('simulate','--ticks',390)
            for tube in ('left',last):
                call('command',tube)
                state=call('simulate','--ticks',400)
            assert call('replay')['matchesHead']
            world=state['world']
            assert world['completed']==3 and world['state']=='Done'
            report[key]=dict(score=world['score'],language=world['mod'],hash=state['hash'],solver=world['solver'])
        trial('lua','lua')
        trial('wasm','wasm')
        assert report['lua']['score']==84 and report['lua']['hash']==report['wasm']['hash']
        trial('simple','lua','simple')
        trial('simpleWin','lua','simple',last='center')
        assert report['simpleWin']['score']==88
        trial('badABI','lua',abi=2,error='Unsupported scoring ABI')
        trial('badSolver','lua','other',error='Expected rapier')
        trial('off','off')
        assert report['off']['score']==60
        script=folder/'mods/bonus.lua'
        script.write_text('return base + 1',encoding='utf-8')
        trial('custom','lua')
        assert report['custom']['score']==63
        script.write_text('while true do end',encoding='utf-8')
        trial('loop','lua',error='resource budget')
        script.unlink()
        trial('missing','lua')
        assert report['missing']==report['off']
        wasm=folder/'mods/bonus.wat'
        wasm.write_text('(module (import "host" "set" (func)))',encoding='utf-8')
        trial('import','wasm',error='resource budget')
    REVIEW.mkdir(exist_ok=True,parents=True)
    (REVIEW/'modules.json').write_text(json.dumps(report,indent=2),encoding='utf-8')
    print({k:v.get('score','rejected') for k,v in report.items()})


if __name__=='__main__':
    main()
