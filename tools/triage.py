"""Local support queue for the four shipped projects. No external service or uploads."""
import argparse
from contextlib import closing
import hashlib
import json
from pathlib import Path
import re
import shutil
import sqlite3
import subprocess
import tempfile
import tomllib

ROOT=Path(__file__).resolve().parents[1]
GAMES={'depot':{'dispatch','clear','block','move'},'cleanup':{'call','cafe','exit'},'line':{'depart','board','pass'},
       'orbit':{'left','center','right'}}
AREAS=('entities','worlds','materials','assets','shaders','localization','ui','scenarios','mods','animations')
LIMIT=8*1024*1024


def unique(entries):
    d=dict(entries)
    if len(d)!=len(entries):
        raise ValueError('duplicate field')
    return d


def check(ok,reason):
    if not ok:
        raise ValueError(reason)


def validate(raw):
    check(len(raw)<=LIMIT,'report too large')
    p=json.loads(raw,object_pairs_hook=unique)
    check(type(p) is dict and set(p)=={'schema','project','contract','hz','navigation','tick','hash','inputs'},'unexpected fields')
    check(type(p['schema']) is int and p['schema']==1 and p['hz']==20 and type(p['hz']) is int,'incompatible schema or clock')
    for name in ('contract','hash'):
        check(type(p[name]) is str and re.fullmatch('[a-fA-F0-9]{64}',p[name]),'invalid digest')
    check(type(p['project']) is str and p['project'] in GAMES and p['navigation'] in ('bfs','astar'),'unknown project or solver')
    check(type(p['tick']) is int and 0<=p['tick']<=10_000_000,'invalid tick')
    check(type(p['inputs']) is list and len(p['inputs'])<=4096,'input journal missing or too long')
    last=0
    for cmd in p['inputs']:
        check(type(cmd) is dict and set(cmd)=={'action','issued','at','x','z'},'invalid event fields')
        check(all(type(cmd[k]) is int for k in ['issued','at','x','z']),'invalid event number')
        check(type(cmd['action']) is str and cmd['action'] in GAMES[p['project']],'unknown action')
        check(last<=cmd['issued']<=p['tick'] and cmd['issued']<=cmd['at']<=10_000_000,'invalid order')
        last=cmd['issued']
        check(max(abs(cmd['x']),abs(cmd['z']))<=(8 if cmd['action']=='move' else 0),'invalid coordinates')
    return json.dumps(p,sort_keys=True,separators=(',',':')).encode()


class Inbox:
    def __init__(self,db):
        self.db=db
        db.execute("""CREATE TABLE IF NOT EXISTS reports (
            fingerprint TEXT PRIMARY KEY, packet BLOB NOT NULL,
            copies INTEGER NOT NULL, result TEXT NOT NULL)""")

    def add(self,raw):
        packet=validate(raw)
        key=hashlib.sha256(packet).hexdigest()
        self.db.execute("""INSERT INTO reports VALUES(?,?,1,'pending')
            ON CONFLICT(fingerprint) DO UPDATE SET copies=copies+1""",(key,packet))
        return key

    def summary(self):
        rows=self.db.execute('SELECT result,count(*),sum(copies),sum(length(packet)) FROM reports GROUP BY result')
        return {key:dict(unique=n,reports=count,storedBytes=size) for key,n,count,size in rows}

    def replay_runner(self,project):
        project=project.resolve(strict=True)
        game=tomllib.loads((project/'game.toml').read_text('utf-8-sig'))['game']['id']
        check(game in GAMES,'select a trusted sample project')
        exe=ROOT/'out/runner/Forge.Runner.dll'
        check(exe.is_file(),'build Forge.Runner first')
        buffers={'astar':[],'bfs':[]}
        sizes=dict.fromkeys(buffers,2)
        batches=0

        def flush(mode):
            nonlocal batches
            items=buffers[mode]
            if not items:
                return
            cmd=['dotnet',exe,'support','batch','--project',project,'--navigation',mode]
            payload=b'['+b','.join(raw for key,raw in items)+b']'
            try:
                child=subprocess.run(cmd,cwd=ROOT,capture_output=True,input=payload,timeout=90,check=True)
                response=json.loads(child.stdout)
                outcomes=response['results']
                check(response['sent'] is False and len(outcomes)==len(items) and
                      all(s in ('reproduced','different_world','different_build','rejected') for s in outcomes),
                      'unexpected batch reply')
            except (subprocess.TimeoutExpired,subprocess.CalledProcessError,json.JSONDecodeError):
                outcomes=['unavailable']*len(items)
            self.db.executemany('UPDATE reports SET result=? WHERE fingerprint=?',
                                [(s,row[0]) for s,row in zip(outcomes,items,strict=True)])
            items.clear()
            sizes[mode]=2
            batches+=1

        for key,raw in self.db.execute('SELECT fingerprint,packet FROM reports ORDER BY fingerprint'):
            check(validate(raw)==raw and hashlib.sha256(raw).hexdigest()==key,'damaged packet')
            data=json.loads(raw)
            if data['project']!=game:
                continue
            mode=data['navigation']
            if len(buffers[mode])>=256 or sizes[mode]+len(raw)+1>LIMIT:
                flush(mode)
            check(len(raw)+2<=LIMIT,'single report exceeds batch capacity')
            buffers[mode].append((key,raw))
            sizes[mode]+=len(raw)+1
        for mode in buffers:
            flush(mode)
        return batches

    def replay(self,bundle):
        # The executable and target projects come only from the operator-selected local build.
        # A report supplies no file names, commands, module paths or executable code.
        base=bundle.resolve(strict=True)
        check(base.is_relative_to(ROOT/'out'),'expected a trusted local build under out')
        studio=base/'Studio'
        exe=studio/'forge.exe'
        check(exe.is_file(),'missing Studio runtime')
        (ROOT/'.work').mkdir(exist_ok=True)
        with tempfile.TemporaryDirectory(dir=ROOT/'.work',prefix='Triage ') as path:
            temp=Path(path)
            packet=temp/'input.json'
            for key,raw in self.db.execute('SELECT fingerprint,packet FROM reports ORDER BY fingerprint'):
                check(validate(raw)==raw and hashlib.sha256(raw).hexdigest()==key,'damaged packet')
                data=json.loads(raw)
                game=data['project']
                player=base/game.title()
                installed=json.loads((player/'build.json').read_bytes())
                if installed['contract']!=data['contract']:
                    status='different_build'
                else:
                    project=temp/game
                    if not project.exists():
                        project.mkdir()
                        for f in ('game.toml','Game.dll'):
                            shutil.copyfile(player/f,project/f)
                        for area in AREAS:
                            if (player/area).is_dir():
                                shutil.copytree(player/area,project/area)
                    packet.write_bytes(raw)
                    try:
                        child=subprocess.run([exe,'support','replay',packet,'--project',project,'--session','triage',
                                              '--navigation',data['navigation']],cwd=temp,capture_output=True,
                                              timeout=35,creationflags=subprocess.CREATE_NO_WINDOW)
                        result=json.loads(child.stdout)
                        if child.returncode==0 and result.get('matches') and result.get('hash')==data['hash']:
                            status='reproduced'
                        elif 'Playback mismatch' in result.get('error',''):
                            status='different_world'
                        else:
                            status='rejected'
                    except (subprocess.TimeoutExpired,json.JSONDecodeError):
                        status='unavailable'
                self.db.execute('UPDATE reports SET result=? WHERE fingerprint=?',(status,key))


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('database',type=Path)
    parser.add_argument('files',type=Path,nargs='*')
    replay=parser.add_mutually_exclusive_group()
    replay.add_argument('--replay',type=Path)
    replay.add_argument('--runner-project',type=Path,help='Batch replay for one trusted local Runner project')
    args=parser.parse_args()
    args.database.parent.mkdir(exist_ok=True,parents=True)
    with closing(sqlite3.connect(args.database)) as db,db:
        inbox=Inbox(db)
        errors=[]
        for i,path in enumerate(args.files):
            try:
                with path.open('rb') as f:
                    inbox.add(f.read(LIMIT+1))
            except (ValueError,OSError,RecursionError):
                errors.append(i+1)
        if args.replay:
            inbox.replay(args.replay)
        if args.runner_project:
            inbox.replay_runner(args.runner_project)
        print(json.dumps(dict(queue=inbox.summary(),rejectedIndexes=errors),indent=2))
    if errors:
        raise SystemExit(2)


if __name__=='__main__':
    main()
