"""Run Line 8 without resetting the world on a private Windows desktop. Requires psutil."""
import argparse
import ctypes
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time
import uuid

from window_player_test import CLI, validate_timeline, wait, windows


def measure(work, resolution, trips):
    import psutil

    def cli(*args):
        return json.loads(subprocess.check_output([*CLI, *args], cwd=work, timeout=120))

    width, height = map(int, resolution.split('x'))
    project = work / 'line'
    cli('create', str(project), '--sample', 'line')
    schedule = [(0, 'd', 'depart'), (100, 'x', 'pass'), (180, 'g', 'board')]
    plan = dict(ticks=300 * trips,
                commands=[dict(at=i * 300 + tick, input=dict(action=action))
                          for i in range(trips) for tick, _, action in schedule])
    (project / 'scenarios' / 'repeated.json').write_text(json.dumps(plan), encoding='utf-8')
    path = ['--project', str(project)]
    reference = cli('scenario', 'repeated', *path, '--session', 'reference')
    assert reference['replay'] and reference['score'] == 26 and reference['tick'] == plan['ticks']
    session = 'active' + uuid.uuid4().hex[:12]
    opts = [*path, '--session', session]
    args = [*CLI, 'play', *opts, '--width', str(width), '--height', str(height),
            '--locale', 'en', '--slow-frames', '256']
    memory = []
    with windows(args, resolution) as (send, title, finish):
        def at(tick):
            wait(lambda: f' {tick}   /  Forge' in title())

        at(0)
        player, = [p for p in psutil.Process().children() if session in p.cmdline()]
        player.nice(psutil.BELOW_NORMAL_PRIORITY_CLASS)
        start = time.monotonic()

        def sample(tick):
            info = player.memory_info()
            row = dict(seconds=round(time.monotonic() - start, 3), tick=tick,
                       privateBytes=info.private, workingSetBytes=info.rss, handles=player.num_handles(),
                       threads=player.num_threads())
            memory.append(row)
            print(json.dumps(row), flush=True)

        for i in range(trips):
            for tick, key, _ in schedule:
                at(i * 300 + tick)
                sample(i * 300 + tick)
                send(key)
        at(plan['ticks'])
        sample(plan['ticks'])
        result = finish()

    assert (result['width'], result['height']) == (width, height)
    trace = validate_timeline(result['timeline'])
    assert trace['frames'] == result['frames'] and not result['audio']['enabled']
    series = trace['work']
    assert series['waitPhase'] == 'Wait' and trace['phasesMs']['Simulation'] > 0
    assert series['ranges'][-1]['last'] == result['frames'] and len(series['ranges']) <= 128
    assert result['commands'] == len(plan['commands']) == reference['commands']
    assert result['tick'] == plan['ticks'] and result['score'] == 26
    replay = cli('replay', *opts)
    assert replay['matchesHead'] and replay['hash'] == result['hash'] == reference['hash']
    assert replay['world'] == reference['world']
    return dict(samples=memory, trips=trips, referenceHash=reference['hash'], **result)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--resolution', choices=['1920x1080', '2560x1440'], default='2560x1440')
    parser.add_argument('--trips', type=int, default=20)
    parser.add_argument('--out', type=Path, required=True)
    p = parser.parse_args()
    if not __debug__ or sys.platform != 'win32':
        parser.error('Expected Windows with assertions enabled')
    if not 1 <= p.trips <= 1365 or p.out.exists():
        parser.error('Expected 1..1365 trips and a fresh output file')
    os.environ.update(FORGE_QA_SILENT='1', SDL_AUDIODRIVER='dummy', SDL_RENDER_DRIVER='software')
    ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    with tempfile.TemporaryDirectory(prefix='Active soak ') as tmp:
        report = measure(Path(tmp), p.resolution, p.trips)
    p.out.parent.mkdir(parents=True, exist_ok=True)
    with p.out.open('x', encoding='utf-8') as output:
        json.dump(report, output)
    print('Line 8 replay passed', report['hash'], report['tick'], 'ticks', report['frames'], 'frames')
