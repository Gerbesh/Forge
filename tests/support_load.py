"""Replay 4096 unique, directly simulated timetables and malformed controls."""
import argparse
from contextlib import closing
import json
from pathlib import Path
import sqlite3
import subprocess
import sys
import tempfile
from time import perf_counter

ROOT=Path(__file__).resolve().parents[1]
sys.path.insert(0,str(ROOT/'tools'))
from triage import Inbox


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--report',type=Path)
    args=parser.parse_args()
    if not __debug__:
        raise RuntimeError('Assertions required')
    subprocess.run(['dotnet','build','tests/SupportLoad','-c','Release','--nologo','-v:q'],check=True,cwd=ROOT)
    direct=subprocess.check_output(['dotnet','tests/SupportLoad/bin/Release/net10.0/SupportLoad.dll'],cwd=ROOT)
    cli=['dotnet',ROOT/'out/runner/Forge.Runner.dll']
    with tempfile.TemporaryDirectory() as work:
        project=Path(work)/'depot'
        subprocess.run([*cli,'create',project],cwd=ROOT,check=True,stdout=subprocess.DEVNULL)
        info=json.loads(subprocess.check_output([*cli,'design','--project',project],cwd=ROOT))
        assert info['design']['navigation']=='bfs'
        database=Path(work)/'inbox.db'
        with closing(sqlite3.connect(database)) as connection:
            inbox=Inbox(connection)
            size=0
            start=perf_counter()
            with connection:
                for line in direct.splitlines():
                    row=json.loads(line)
                    cmds=[dict(action=a,x=0,z=0,issued=t,at=t)
                          for a,t in [('dispatch',row['start']),('clear',row['clear'])]]
                    base=dict(schema=1,project='depot',contract=info['contract'],navigation='bfs',
                              tick=240,hz=20,hash=row['hash'],inputs=cmds)
                    raw=json.dumps(base).encode()
                    inbox.add(raw)
                    size+=len(raw)
            intake=perf_counter()-start
            assert inbox.summary()['pending']['unique']==4096
            saved=database.stat().st_size
            with connection:
                inbox.add(json.dumps(dict(base,contract='a'*64)).encode())
                inbox.add(json.dumps(dict(base,hash='b'*64)).encode())
                inbox.add(json.dumps(dict(base,inputs=[cmds[0],cmds[0]])).encode())
                inbox.add(json.dumps(dict(base,project='line',inputs=[])).encode())
            start=perf_counter()
            with connection:
                batches=inbox.replay_runner(project)
            replay=perf_counter()-start
            results=inbox.summary()
            assert batches==17 and results['reproduced']['unique']==4096,results
            for status in ('different_build','different_world','rejected','pending'):
                assert results[status]['unique']==1,results
            command=[*cli,'support','batch','--project',project]
            for bad in [b'[]',b'['+b','.join([b'{}']*257)+b']',b'[{"a":1,"a":2}]']:
                assert subprocess.run(command,input=bad,capture_output=True,timeout=10).returncode==1
            mixed=json.loads(subprocess.check_output(command,input=b'[null,{},'+raw+b']'))
            assert mixed==dict(results=['rejected','rejected','reproduced'],sent=False)
    report=json.dumps(dict(synthetic=True,profiles=4096,unique=4096,bytes=size,dbBytes=saved,batches=batches,
                           intakeSec=round(intake,4),replaySec=round(replay,4),results=results),indent=2)
    if args.report:
        args.report.parent.mkdir(parents=True,exist_ok=True)
        args.report.write_text(report+'\n',encoding='utf-8')
    print(report)


if __name__=='__main__':
    main()
