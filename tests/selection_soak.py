"""Long paused-selection test on an isolated Win32 desktop. Requires psutil."""
import argparse
import ctypes
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time
import uuid

from window_player_test import CLI, validate_timeline, wait, windows


def measure(work, resolution, seconds):
    import psutil

    def cli(*args):
        return json.loads(subprocess.check_output([*CLI, *args], cwd=work, timeout=120))

    width, height = map(int, resolution.split('x'))
    project = str(work / 'depot')
    cli('create', project, '--sample', 'depot')
    session = 'soak' + uuid.uuid4().hex[:12]
    opts = ['--project', project, '--session', session]
    args = [*CLI, 'play', *opts, '--width', str(width), '--height', str(height),
            '--locale', 'en', '--slow-frames', '256']
    with windows(args, resolution) as (send, title, finish):
        wait(lambda: ' 0   /  Forge' in title())
        player, = [p for p in psutil.Process().children() if session in p.cmdline()]
        player.nice(psutil.BELOW_NORMAL_PRIORITY_CLASS)
        send('q')
        send('d')
        wait(lambda: ' 40   /  Forge' in title())
        frame = clicks = retries = 0
        memory = []

        def pick(x, y):
            nonlocal frame, clicks, retries
            point = (round(x * width / 1920), round(y * height / 1080))
            # On the inactive desktop SDL can see mouse leave between posted
            # motion and down and put the click outside the viewport. Only
            # retry an idempotent selection on the same paused tick. A late
            # double delivery fails the final presented/superseded counts.
            for attempt in range(2):
                time.sleep(.025)
                send(point)
                deadline = time.monotonic() + 1
                while time.monotonic() < deadline:
                    current = title()
                    assert ' 40   /  Forge' in current, current
                    marker = re.search(r'\[#(\d+)\]', current)
                    if marker and int(marker[1]) > frame:
                        frame = int(marker[1])
                        clicks += 1
                        return
                    time.sleep(.005)
                if not attempt:
                    retries += 1
            raise TimeoutError(f'No selection response after click {clicks}')

        def sample():
            info = player.memory_info()
            row = dict(seconds=round(time.monotonic() - start, 3), clicks=clicks, frame=frame,
                       privateBytes=info.private, workingSetBytes=info.rss, handles=player.num_handles(),
                       threads=player.num_threads(), retries=retries)
            memory.append(row)
            print(json.dumps(row), flush=True)

        start = time.monotonic()
        sample()
        while time.monotonic() < start + seconds:
            pick(717, 513)
            pick(653, 477)
            if time.monotonic() >= start + len(memory) * 5:
                sample()
        if memory[-1]['clicks'] != clicks:
            sample()
        # A game action is sent exactly once, including after a long pause.
        send((round(width * 1250 / 1440), round(height * 605 / 810)))
        wait(lambda: ' 96   /  Forge' in title())
        result = finish()

    assert (result['width'], result['height']) == (width, height)
    trace = validate_timeline(result['timeline'])
    picks = trace['picks']
    assert trace['frames'] == result['frames']
    assert picks['presented'] == clicks == picks['hits']
    assert not picks['unpresented'] and not picks['superseded']
    assert len(picks['slowest']) == min(clicks, 256)
    assert all(p['tick'] == 40 and p['hit'] for p in picks['slowest'])
    assert result['commands'] == 2 and result['score'] == 1 and not result['audio']['enabled']
    replay = cli('replay', *opts)
    assert replay['matchesHead'] and replay['hash'] == result['hash']
    assert replay['hash'] == '87a685d9d440737d75b1e1042e9a891d840285f6ec1a686c0f8a3adfbdca2bcc'
    return dict(samples=memory, retries=retries, **result)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--resolution', choices=['1920x1080', '2560x1440'], default='2560x1440')
    parser.add_argument('--seconds', type=int, default=300)
    parser.add_argument('--out', type=Path, required=True)
    p = parser.parse_args()
    if not __debug__ or sys.platform != 'win32':
        parser.error('Expected Windows with assertions enabled')
    if not 1 <= p.seconds <= 86400 or p.out.exists():
        parser.error('Expected 1..86400 seconds and a fresh output file')
    os.environ.update(FORGE_QA_SILENT='1', SDL_AUDIODRIVER='dummy', SDL_RENDER_DRIVER='software')
    ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    with tempfile.TemporaryDirectory(prefix='Selection soak ') as tmp:
        report = measure(Path(tmp), p.resolution, p.seconds)
    p.out.parent.mkdir(parents=True, exist_ok=True)
    with p.out.open('x', encoding='utf-8') as output:
        json.dump(report, output)
    print('Selection replay passed', report['hash'], report['timeline']['picks']['presented'],
          'selections,', report['retries'], 'retries')
