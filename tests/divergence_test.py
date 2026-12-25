"""Replay across a build upgrade, two route forks and a truncated interval."""
from pathlib import Path
import json
import sys
import tempfile

ROOT=Path(__file__).resolve().parents[1]
sys.path.insert(0,str(ROOT/'tools'))
from divergence import compare


def main():
    if not __debug__:
        raise RuntimeError('Assertions required')
    old,new=(ROOT/'out'/f'Forge-{v}.0' for v in ('0.3','0.4'))
    replays=new/'Replays'
    same=compare(old,old/'Replays/depot-B.json',new)
    assert same['checked']==97 and same['firstDifference'] is None
    line=compare(new,replays/'line-A.json',new,replays/'line-B.json')
    first=line['firstDifference']
    assert first['tick']==100 and first['leftActions']==['pass'] and first['rightActions']==['board']
    assert 'state' in first['fields'] and line['checked']==301 and not line['truncated']
    early=compare(new,replays/'depot-A.json',new,replays/'depot-B.json')
    assert early['truncated'] and early['checked']==41 and early['firstDifference']['tick']==23
    with tempfile.TemporaryDirectory(dir=ROOT/'.work') as folder:
        path=Path(folder)/'bad.json'
        data=json.loads((replays/'line-A.json').read_bytes())
        for key,value,error in [('contract','a'*64,'another build'),('tick',4097,'4096')]:
            path.write_text(json.dumps({**data,key:value}),'utf-8')
            try:
                compare(new,path,new)
                raise AssertionError('Expected rejection')
            except ValueError as ex:
                assert error in str(ex)
    where=ROOT/'out/review-0.4.0/divergence.json'
    where.parent.mkdir(exist_ok=True,parents=True)
    where.write_text(json.dumps(dict(same=same,line=line,partial=early),indent=2),'utf-8')
    print('Upgrade, 301 tram states, partial trace and incompatible inputs verified')


if __name__=='__main__':
    main()
