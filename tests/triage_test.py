"""Synthetic local intake load. No player accounts, user files or network required."""
from contextlib import closing
import json
from pathlib import Path
import sqlite3
import sys
import tempfile
from time import perf_counter

ROOT=Path(__file__).resolve().parents[1]
sys.path.insert(0,str(ROOT/'tools'))
from triage import Inbox


def main():
    if not __debug__:
        raise RuntimeError('Assertions required')
    build=ROOT/'out/Forge-0.4.0'
    packets=[f.read_bytes() for f in sorted((build/'Replays').glob('*.json'))]
    assert len(packets)==8
    (ROOT/'.work').mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT/'.work',prefix='Inbox ') as tmp:
        target=Path(tmp)/'support.db'
        with closing(sqlite3.connect(target)) as db:
            queue=Inbox(db)
            example=json.loads(packets[0])
            invalid=[b'not-json',packets[0].replace(b'"hz":',b'"hz":20,"hz":'),
                     json.dumps(dict(example,token='excluded')).encode(),
                     json.dumps(dict(example,inputs=None)).encode(),
                     json.dumps(dict(example,tick=-1)).encode()]
            for raw in invalid:
                try:
                    queue.add(raw)
                    raise AssertionError('Malformed packet saved')
                except ValueError:
                    pass
            assert not queue.summary()
            with db:
                start=perf_counter()
                for _ in range(1000):
                    for raw in packets:
                        queue.add(raw)
            elapsed=perf_counter()-start
            saved=target.stat().st_size
            before=queue.summary()['pending']
            assert before['reports']==8000 and before['unique']==8
            with db:
                queue.add(json.dumps(dict(example,hash='0'*64)).encode())
                queue.add(json.dumps(dict(example,contract='0'*64)).encode())
        with closing(sqlite3.connect(target)) as db,db:
            start=perf_counter()
            queue=Inbox(db)
            queue.replay(build)
            result=queue.summary()
            replay=perf_counter()-start
            assert result['reproduced']['reports']==8000 and result['reproduced']['unique']==8,result
            assert result['different_world']['reports']==result['different_build']['reports']==1
            stats=dict(synthetic=True,received=8000,distinct=8,totalBytes=1000*sum(map(len,packets)),
                       databaseBytes=saved,intakeSeconds=round(elapsed,4),replaySeconds=round(replay,3),
                       rejected=len(invalid),outcomes=result)
    where=ROOT/'out/review-0.4.0/triage.json'
    where.parent.mkdir(exist_ok=True,parents=True)
    where.write_text(json.dumps(stats,indent=2),encoding='utf-8')
    print(stats)


if __name__=='__main__':
    main()
