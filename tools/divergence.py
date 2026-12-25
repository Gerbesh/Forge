"""Find the first different world tick, including transient differences which later disappear."""
import argparse
import json
from pathlib import Path
import tempfile

from migrate import ROOT, Studio, project_copy, check
from triage import LIMIT, validate

MAX_STEPS=4096


def packet(file):
    with file.open('rb') as stream:
        return json.loads(validate(stream.read(LIMIT+1)))


def timeline(bundle,report,project,limit,strict):
    source=bundle.resolve(strict=True)
    check(source.is_relative_to(ROOT/'out'),'Use a trusted local Forge kit under out')
    game=source/report['project'].title()
    manifest=json.loads((game/'build.json').read_bytes())
    if strict:
        check(manifest['contract']==report['contract'],'Journal requires another build')
    config=project_copy(game,project)
    check(config['id']==report['project'] and config['ticks_per_second']==report['hz'],'Different game or clock')
    studio=Studio(source/'Studio/forge.exe',project,'diagnostic',report['navigation'])
    # Sample the world after all commands issued on a tick, even when a command executes later.
    # No binary search: games can diverge and return to the same state within this interval.
    sum_ticks=0
    calls=[('design',{}),('inspect_world',{})]
    for event in report['inputs']:
        if event['issued']>limit:
            break
        calls.extend(('simulate',{'ticks':1}) for _ in range(event['issued']-sum_ticks))
        sum_ticks=event['issued']
        action=event['action']
        args=dict(action=action,at=event['at'])
        if action=='move':
            args.update(x=event['x'],z=event['z'])
        calls.append(('command',args))
    calls.extend(('simulate',{'ticks':1}) for _ in range(limit-sum_ticks))
    output=studio.run(calls)
    design=next(output)
    check(design['contract']==manifest['contract'],'Installed game changed after packaging')
    previous=None
    for (op,_),response in zip(calls[1:],output,strict=True):
        current=response['result'] if op=='command' else response
        if previous is not None and current['tick']!=previous['tick']:
            check(current['tick']==previous['tick']+1,'Missing replay step')
            yield previous
        previous=current
    check(previous is not None and previous['tick']==limit,'Replay did not reach requested tick')
    if strict and limit==report['tick']:
        check(previous['hash']==report['hash'],'Replay does not reproduce its recorded final hash')
    yield previous


def compare(left_build,left_file,right_build,right_file=None):
    left=packet(left_file)
    right=packet(right_file) if right_file else left
    check(left['project']==right['project'],'Different projects')
    limit=min(left['tick'],right['tick'])
    check(limit<=MAX_STEPS,'Diagnostic range exceeds 4096 ticks')
    first=None
    joined=None
    count=0
    (ROOT/'.work').mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT/'.work',prefix='Compare ') as work:
        a=timeline(left_build,left,Path(work)/'a',limit,True)
        b=timeline(right_build,right,Path(work)/'b',limit,right_file is not None)
        for t,(one,two) in enumerate(zip(a,b,strict=True)):
            check(t==one['tick']==two['tick'],'Time bases disagree')
            if one['hash']==two['hash']:
                if first and joined is None:
                    joined=t
                continue
            count+=1
            if first is None:
                before,after=one['world'],two['world']
                fields=sorted(k for k in set(before)|set(after) if (k in before)!=(k in after) or before.get(k)!=after.get(k))
                first=dict(tick=t,leftHash=one['hash'],rightHash=two['hash'],fields=fields,
                           leftActions=[c['action'] for c in left['inputs'] if t in (c['issued'],c['at'])],
                           rightActions=[c['action'] for c in right['inputs'] if t in (c['issued'],c['at'])])
    return dict(project=left['project'],checked=limit+1,truncated=left['tick']!=right['tick'],
                differentTicks=count,firstDifference=first,firstRejoin=joined,
                mode='two-recordings' if right_file else 'same-input')


if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('reference',type=Path)
    parser.add_argument('packet',type=Path)
    parser.add_argument('candidate',type=Path)
    parser.add_argument('--other',type=Path)
    args=parser.parse_args()
    print(json.dumps(compare(args.reference,args.packet,args.candidate,args.other),indent=2))
