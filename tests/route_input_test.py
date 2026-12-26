"""Draw in Studio on an inactive desktop and compare the committed command with the CLI."""
import argparse
from contextlib import ExitStack
import ctypes as c
import json
from pathlib import Path
import shutil
import tempfile

from PIL import Image, ImageChops

from isolated_player import Desktop, require
from ui_panel_test import ROOT, CLI, SIZES, call


def play(project, width, height, output):
    flags = ['--project', project, '--session', f'stroke-{width}']
    locale = 'ru' if width == 1920 else 'en'
    with ExitStack() as cleanup:
        desk = Desktop(cleanup, f'{width}x{height}')
        with desk.process([CLI, 'run', *flags, '--locale', locale]) as (player, log):
            window = None
            try:
                for _ in range(300):
                    if desk.finished(player, 100):
                        raise RuntimeError(desk.result(player, log))
                    window = desk.window(player)
                    if window:
                        break
                assert window and desk.size(window) == (width, height)

                def send(message, code, data):
                    assert desk.window(player) == window
                    require(desk.post(window, message, code, data))

                def key(vk):
                    send(0x100, vk, 1)
                    send(0x101, vk, 0xc0000001)

                def live(*args):
                    with desk.process([CLI, *args, '--live', *flags]) as (client, stdout):
                        if not desk.finished(client, 30000):
                            raise TimeoutError('Live route request timed out')
                        return json.loads(desk.result(client, stdout))

                def frame():
                    f = live('capture', '--ui')
                    assert (f['width'], f['height']) == (width, height)
                    return f

                def screen(f, x, z):
                    m = json.loads(Path(f['png']).with_name('frame.json').read_text(encoding='utf-8'))['matrix']
                    v = f['viewport']
                    u = m['m11']*x + m['m31']*z + m['m41']
                    t = m['m12']*x + m['m32']*z + m['m42']
                    return int(v['x']+(1+u)*v['width']/2) + (int(v['y']+(1-t)*v['height']/2) << 16)

                def draw(f, *cells):
                    pixels = [screen(f, *cell) for cell in cells]
                    send(0x201, 1, pixels[0])
                    for point in pixels[1:]:
                        send(0x200, 1, point)
                    send(0x202, 0, pixels[-1])

                def preview(f, label):
                    path = Path(f['png'])
                    annotated = path.with_name('route.png')
                    with Image.open(annotated) as a, Image.open(path) as b:
                        assert a.size == b.size == (width, height)
                        assert ImageChops.difference(a.convert('RGB'), b.convert('RGB')).getbbox()
                    if output:
                        shutil.copyfile(annotated, output/f'{label}-{width}.png')

                initial = frame()
                key(0x76)  # F7
                draw(initial, (-4, -1))  # rack
                key(13)
                bad = frame()
                assert bad['sketch']['rejected'] == dict(x=-4, z=-1) and not bad['sketch']['ready']
                assert initial['worldHash'] == bad['worldHash']
                preview(bad, 'invalid')
                key(27)
                assert frame()['sketch'] is None
                if width == 2560:
                    key(ord('Q'))
                    key(ord('Q'))
                    key(0x6B)  # zoom
                f = frame()
                if width == 2560:
                    assert f['angle'] != initial['angle'] and f['zoom'] != initial['zoom']
                key(0x76)
                send(0x100, 0x76, 0x40000001)  # auto repeat
                send(0x101, 0x76, 0xc0000001)
                draw(f, (-5, -3), (-4, -3), (-3, -3), (-2, -3))
                draw(f, (-1, 0))
                draw(f, (2, 1))
                draw(f, (3, 1))
                key(8)
                draw(f, (5, 3))
                wanted = [[-5,-3], [-2,-3], [-1,0], [2,1], [5,3]]
                draft = frame()
                info = draft['sketch']
                assert info['via'] == wanted and info['ready'], info
                assert info['preview']['blockedBy'] == dict(x=0,z=0)
                assert info['file'] is None and not (project/'authoring').exists()
                beyond = info['preview']['beyondObstacle']
                assert beyond[0] == dict(x=0,z=0) and beyond[-1] == dict(x=6,z=0)
                assert dict(x=5,z=3) in beyond
                preview(draft, 'path')
                key(ord('S'))
                saved = frame()['sketch']
                path = project/saved['file']
                assert path.parent == project/'authoring/routes'
                assert json.loads(path.read_text(encoding='utf-8')) == wanted
                assert live('inspect', 'world')['revision'] == 0
                assert draft['worldHash'] == initial['worldHash']
                key(27)
                # A mistyped source file must not mutate the simulation or prevent loading the next one.
                (path.parent/'!bad.json').write_text('[[1.5, 1]]')
                key(0x76)
                key(ord('L'))
                key(13)
                assert not frame()['sketch']['ready']
                key(ord('L'))
                loaded = frame()
                assert loaded['sketch']['via'] == wanted and loaded['sketch']['file'] == saved['file']
                assert loaded['worldHash'] == initial['worldHash']
                key(13)
                reached = live('simulate', '--ticks', '89')
                assert reached['world']['state'] == 'Blocked' and reached['world']['via'] == wanted[3:]
                assert reached['world']['history'][-1]['tick'] == 88
                assert frame()['sketch'] is None
                live('command', 'clear')
                final = live('simulate', '--ticks', '140')
                assert final['world']['delivered'] == 1 and live('replay')['matchesHead']
                # Reuse the saved bytes in a different process and compare the full game state.
                opts = ['--session', 'agent-'+str(width)]
                call(project, 'command', 'route', '--via', path.read_text().strip(), *opts)
                agent = call(project, 'simulate', '--ticks', reached['tick'], *opts)
                assert agent['hash'] == reached['hash']
                call(project, 'command', 'clear', *opts)
                assert call(project, 'simulate', '--ticks', 140, *opts)['hash'] == final['hash']
                key(0x25)  # go back one second, then change only the new branch
                old = frame()
                assert old['tick'] == final['tick']-20
                key(0x76)
                draw(old, (5, 2))
                key(0x2E)  # reset to automatic routing
                reset = frame()['sketch']
                assert reset['ready'] and reset['via'] == [] and reset['reset']
                key(13)
                assert live('inspect', 'world')['branch'] != 'A'
                assert live('inspect', 'world', '--branch', 'A')['hash'] == final['hash']
                desk.send(player, window)
                if not desk.finished(player, 10000):
                    raise TimeoutError('Studio did not close the recording')
                desk.result(player, log)
                journal = call(project, 'support', 'preview', '--inputs', '--session', flags[-1],
                               '--branch', 'A')['packet']['inputs']
                assert journal[0]['via'] == wanted and len(journal) == 2
                print(width, height, locale, 'path input, preview, export, branch and CLI hashes match', flush=True)
            finally:
                if window and not desk.finished(player, 0):
                    desk.send(player, window)


if __name__ == '__main__':
    if not __debug__:
        raise RuntimeError('Assertions required')
    parser = argparse.ArgumentParser()
    parser.add_argument('--output', type=Path)
    args = parser.parse_args()
    if args.output:
        args.output.mkdir(parents=True, exist_ok=False)
    c.windll.user32.SetProcessDpiAwarenessContext(c.c_void_p(-4))
    (ROOT/'.work').mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT/'.work') as path:
        for w,h in SIZES:
            root = Path(path)/f'Depot{w}'
            call(root,'create',root,'--3d')
            play(root,w,h,args.output)
