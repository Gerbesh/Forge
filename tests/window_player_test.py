"""Use desktop input only on a private Win32 desktop or a new Xvfb server."""
from contextlib import contextmanager, ExitStack
from pathlib import Path
import argparse
import ctypes
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import time
import zlib

from runner_test import check_png

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
from timeline import validate as validate_timeline

ROOT = Path(__file__).resolve().parents[1]
RUNNER = ROOT / 'out/runner/Forge.Runner.dll'
CLI = [shutil.which("dotnet"), str(RUNNER)]


def wait(check, timeout=60):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if result := check():
            return result
        time.sleep(.045)
    raise TimeoutError(str(check))


@contextmanager
def windows(args, resolution, *, audio_file=None):
    from isolated_player import Desktop, require
    with ExitStack() as stack:
        desktop = Desktop(stack, resolution, audio_file=audio_file)
        proc, output = stack.enter_context(desktop.process(args))

        def window():
            if desktop.finished(proc, 0):
                raise RuntimeError(desktop.result(proc, output))
            return desktop.window(proc)
        hwnd = wait(window)
        assert desktop.size(hwnd) == tuple(map(int, resolution.split('x'))), desktop.size(hwnd)

        def post(message, key, value):
            assert window() == hwnd
            require(desktop.post(hwnd, message, key, value))

        def send(key):
            if isinstance(key, tuple) and key[0] == 'size':
                from isolated_player import api, w
                user = ctypes.WinDLL("user32", use_last_error=True)
                outer = api(user, "GetWindowRect", w.BOOL, w.HWND, ctypes.POINTER(w.RECT))
                resize = api(user, "SetWindowPos", w.BOOL, w.HWND, w.HWND,
                             ctypes.c_int, ctypes.c_int, ctypes.c_int, ctypes.c_int, w.UINT)
                assert window() == hwnd
                rect = w.RECT()
                require(outer(hwnd, ctypes.byref(rect)))
                cw, ch = desktop.size(hwnd)
                # Keep position, Z order and focus unchanged. Skip the desktop's
                # WM_GETMINMAXINFO clamp for a QHD client plus title and borders.
                require(resize(hwnd, None, 0, 0, key[1]+rect.right-rect.left-cw,
                               key[2]+rect.bottom-rect.top-ch, 0x4416))
                try:
                    wait(lambda: window() == hwnd and desktop.size(hwnd) == key[1:], timeout=10)
                except TimeoutError:
                    raise AssertionError((key, desktop.size(hwnd))) from None
            elif isinstance(key, tuple):
                xy = key[0] | key[1] << 16
                assert window() == hwnd
                desktop.click(proc, hwnd, xy)
            else:
                vk, scan = {'d': (68, 0x20), 'g': (71, 0x22), 'x': (88, 0x2d),
                            'z': (90, 0x2c), 'c': (67, 0x2e), 'r': (82, 0x13),
                            'q': (81, 0x10), 'Tab': (9, 15), 'Return': (13, 28), 'Escape': (27, 1), 'F1': (112, 59), 'F2': (113, 60),
                            'F3': (114, 61), 'F4': (115, 62), 'F6': (117, 64), 'F7': (118, 65), 'F8': (119, 66),
                            'F9': (120, 67), 'F12': (123, 88)}[key]
                post(0x100, vk, 1 | (scan << 16))
                post(0x101, vk, 0xc0000001 | (scan << 16))

        def title():
            buf = ctypes.create_unicode_buffer(256)
            require(desktop.title(window(), buf, len(buf)))
            return buf.value

        def finish():
            desktop.send(proc, hwnd)
            assert desktop.finished(proc, 15000)
            return json.loads(desktop.result(proc, output).splitlines()[-1])

        yield send, title, finish


@contextmanager
def linux(args, resolution, player_env=None, *, audio_file=None):
    # Start our own X server, never issue input to an inherited DISPLAY.
    # Each xdotool search can be the last client before SDL opens its display.
    # Keep this per-launch server alive across those disconnects until finally.
    with subprocess.Popen(['Xvfb', '-displayfd', '1', '-noreset', '-screen', '0', '3200x1800x24', '-nolisten', 'tcp'],
                          stdout=subprocess.PIPE) as xvfb:
        try:
            display = xvfb.stdout.readline().strip()
            assert display.isdigit()
            env = dict(os.environ, DISPLAY=':' + display.decode(), SDL_VIDEODRIVER='x11')
            env.pop('WAYLAND_DISPLAY', None)
            env.pop('XAUTHORITY', None)

            def tool(*cmd):
                assert xvfb.poll() is None
                return subprocess.run(['xdotool', *map(str, cmd)], env=env, text=True,
                                      capture_output=True, timeout=6)
            # Verify that clients can connect before launching the player.
            def ready():
                result = tool('getdisplaygeometry')
                return result.stdout.strip() if not result.returncode else None

            assert wait(ready, timeout=6) == '3200 1800'
            child = {**env, **(player_env or {})}
            if audio_file is not None:
                # The only audio-enabled subprocess is forced onto SDL's file driver.
                assert audio_file.is_absolute() and not audio_file.exists()
                child.update(SDL_AUDIODRIVER="disk", SDL_DISKAUDIOFILE=str(audio_file))
                child.pop("FORGE_QA_SILENT", None)
            with subprocess.Popen(args, env=child, stdout=subprocess.PIPE, stderr=subprocess.STDOUT) as proc:
                try:
                    def window():
                        if proc.poll() is not None:
                            raise RuntimeError(proc.stdout.read()[-1500:])
                        result = tool('search', '--onlyvisible', '--all', '--pid', proc.pid, '--name', '/  Forge$')
                        return result.stdout.strip().splitlines()[0] if not result.returncode else None

                    hwnd = wait(window)
                    tool('windowfocus', '--sync', hwnd).check_returncode()
                    dims = tool('getwindowgeometry', '--shell', hwnd).stdout
                    w, h = resolution.split('x')
                    assert 'WIDTH='+w+'\n' in dims and 'HEIGHT='+h+'\n' in dims, dims

                    def title():
                        if proc.poll() is not None:
                            raise RuntimeError(proc.stdout.read()[-1500:])
                        return tool('getwindowname', hwnd).stdout.strip()

                    def send(key):
                        assert tool('getwindowfocus').stdout.strip() == hwnd
                        if isinstance(key, tuple):
                            tool('mousemove', '--window', hwnd, *key, 'click', '1').check_returncode()
                        else:
                            tool('key', '--delay', '25', key).check_returncode()

                    def finish():
                        send('ctrl+q')
                        data = proc.communicate(timeout=20)[0]
                        assert not proc.returncode, data[-1500:]
                        return json.loads(data.strip().splitlines()[-1])

                    yield send, title, finish
                finally:
                    if proc.poll() is None:
                        proc.kill()
        finally:
            xvfb.terminate()


def await_audio_tail(raw):
    # Closing the game cancels the device queue. Let the final delivery cue play
    # completely, even when the last frame is captured immediately after input.
    start = raw.stat().st_size
    wait(lambda: raw.stat().st_size >= start + 24_000 * 4 // 2, timeout=10)


def check_effects(raw, result, sample):
    audio = result["audio"]
    assert audio["driver"] == "disk" and audio["enabled"] and not audio["dropped"], audio
    assert audio["cues"] == (4 if sample == "depot" else 2), audio
    assert audio["bytes"] == (56160 if sample == "depot" else 24960), audio
    data = raw.read_bytes()
    # Both samples finish with the same 165 ms delivery effect. Its final
    # quantized samples are silent. Check the full envelope and a quiet tail.
    end = len(data.rstrip(b'\0'))
    assert end > 0 and len(data) - end >= 1920
    assert all(any(data[end-i-960:end-i]) for i in range(0, 14400, 960)), "Clipped delivery cue"


def region(path, width, box):
    # check_png has already validated the single IDAT and the zero scanline filters.
    png = path.read_bytes()
    length = int.from_bytes(png[33:37], 'big')
    raw = zlib.decompress(png[41:41+length])
    left, top, right, bottom = (round(n * width / 1920) for n in box)
    stride = 4 * width + 1
    return b''.join(raw[y*stride+1+4*left:y*stride+1+4*right] for y in range(top,bottom))


def check_pick_validation(trace):
    picks = trace["picks"]
    samples = picks["slowest"]
    first = samples[0]
    for changes in ({"hits": picks["presented"] + 1}, {"meanToPresentMs": first["toPresentMs"] + 1},
                    {"slowest": samples[:-1]}, {"slowest": [first, *samples[:-1]]},
                    *({"slowest": [{**first, **fields}, *samples[1:]]}
                      for fields in ({"queueMs": -1}, {"lookupMs": first["toPresentMs"] + 1},
                                     {"toPresentMs": first["wallMs"] + 1}, {"frame": 0}, {"hit": 1}))):
        try:
            validate_timeline({**trace, "picks": {**picks, **changes}})
        except ValueError:
            continue
        raise AssertionError("Corrupt pick sample accepted")


def exercise(work, sample, size, locale, frames, capture_audio, pick_pairs=1):
    project = work / sample
    width, height = map(int, size.split('x'))
    os.environ['FORGE_QA_RESOLUTION'] = size

    def cli(*words):
        p = subprocess.run([*CLI, *map(str, words)], capture_output=True, cwd=work, timeout=120)
        assert not p.returncode, (p.stdout[-800:], p.stderr[-500:])
        return json.loads(p.stdout)

    platform = cli('doctor')['platform']
    name = locale + str(width)
    if not project.exists():
        cli('create', project, '--sample', sample)
    opts = ['--project', str(project), '--session', name]
    command = [*CLI, 'play', *opts, '--width', str(width), '--height', str(height), '--locale', locale]
    root = project / '.forge/runner' / platform / name
    desktop = windows if os.name == 'nt' else linux

    raw = work/f"{sample}-{size}.raw" if capture_audio else None
    with desktop([*command, "--slow-frames", "256"], size, audio_file=raw) as (send, title, finish):
        def at(tick):
            wait(lambda: (' ' + str(tick) + '   /  Forge') in title())

        def shot(tick):
            before = set((root/'screens').glob('*.png'))
            send('F12')
            def inspect():
                title()
                for path in set((root/'screens').glob('*.png')) - before:
                    try:
                        if not path.read_bytes().endswith(b'IEND\xaeB\x60\x82'):
                            continue
                    except PermissionError:
                        continue
                    assert f'-{tick}-' in path.name, path.name
                    check_png(path, width, height)
                    return path
            return wait(inspect)

        at(0)
        first = shot(0)
        if sample == 'depot':
            send('q')
            turned = shot(0)
            view, card = (100, 160, 1380, 900), (1440, 118, 1885, 930)
            assert region(first, width, view) != region(turned, width, view)
            assert region(first, width, card) == region(turned, width, card)
            send('d')
            at(40)
            blocked = shot(40)
            # Wait for each presentation before capturing. A simultaneous F12
            # readback would otherwise dominate the response under test.
            responses = []
            def pick(x, y):
                def presented():
                    marker = re.search(r'\[#(\d+)\]', title())
                    if marker and (not responses or int(marker[1]) > responses[-1]):
                        return int(marker[1])
                send((round(width*x/1920), round(height*y/1080)))
                responses.append(wait(presented))

            entity = (1468, 320, 1862, 370)
            pick(100, 160)  # empty background
            for index in range(pick_pairs):
                pick(717, 513)  # rotated crate
                if index == 0:
                    selected = shot(40)
                    assert region(selected, width, entity) != region(blocked, width, entity)
                pick(653, 477)  # courier
            restored = shot(40)
            assert region(restored, width, entity) == region(blocked, width, entity)
            # Selecting the crate adds geometry, then returning to the courier
            # restores the previous scene as well as the card.
            assert region(selected, width, view) != region(blocked, width, view)
            assert region(restored, width, view) == region(blocked, width, view)
            send('d')  # Disabled while waiting. Must not append a second dispatch.
            # Click the centre of "clear" in the declarative order card.
            send((round(width*1250/1440), round(height*605/810)))
            at(96)
            delivered = shot(96)
            assert delivered.read_bytes() != blocked.read_bytes()
        else:
            send('Tab')
            buttons = (1460, 666, 1875, 908)
            assert region(shot(0), width, buttons) != region(first, width, buttons)
            send('Return')
            at(74)
            assert shot(74).read_bytes() != first.read_bytes()
        if capture_audio:
            await_audio_tail(raw)
        result = finish()
    assert (result['width'], result['height']) == (width, height)
    trace = validate_timeline(result["timeline"])
    assert trace["frames"] == result["frames"]
    series = trace["work"]
    assert series["waitPhase"] == "Wait" and series["workMs"] < trace["elapsedMs"]
    assert series["overBudget"] <= trace["overBudget"]
    assert series["ranges"][-1]["last"] == result["frames"]
    if sample == 'depot':
        picks = trace["picks"]
        assert picks["presented"] == len(responses) and picks["hits"] == 2 * pick_pairs
        assert picks["unpresented"] == picks["superseded"] == 0
        assert sorted(p["frame"] for p in picks["slowest"]) == responses
        check_pick_validation(trace)
        by_frame = {r["frame"]: r for r in trace["slowest"]}
        for sample_pick in picks["slowest"]:
            assert sample_pick["tick"] == 40 and sample_pick["hit"] == (sample_pick["frame"] != responses[0])
            assert sample_pick["queueMs"] is not None
            if row := by_frame.get(sample_pick["frame"]):
                # The first crate selection changes the geometry. Later
                # switches on the paused world can reuse both texture and IDs.
                assert row["reused"] == (sample_pick["frame"] != responses[1])
                assert row["phasesMs"]["Screenshot"] == 0 and row["phasesMs"]["Events"] >= sample_pick["lookupMs"]
                assert row["phasesMs"]["Present"] <= sample_pick["toPresentMs"] <= row["wallMs"]
    else:
        assert trace.get("picks") is None
    assert len(trace["slowest"]) == min(256, result["frames"])
    assert all(0 <= row["tick"] <= result["tick"] for row in trace["slowest"])
    for phase in ("Events", "Simulation", "World", "Upload", "Interface", "Composite", "Screenshot", "Present"):
        assert trace["phasesMs"][phase] > 0, (phase, trace["phasesMs"])
    if trace["frames"] <= 256:
        shots = [r for r in trace["slowest"] if r["phasesMs"]["Screenshot"] > 0]
        assert len(shots) == len(result["screenshots"])
        assert min(r["tick"] for r in shots) == 0 and max(r["tick"] for r in shots) == result["tick"]
    audio = result["audio"]
    if capture_audio:
        check_effects(raw, result, sample)
    else:
        assert not audio["enabled"] and audio["driver"] is None and not audio["cues"]
    replay = cli('replay', *opts)
    assert replay['matchesHead'] and replay['hash'] == result['hash']
    if sample == 'depot':
        assert result['score'] == 1 and result['commands'] == 2 and result['tick'] == 96, result
        assert replay['hash'] == '87a685d9d440737d75b1e1042e9a891d840285f6ec1a686c0f8a3adfbdca2bcc'
        assert replay['world']['delivered'] == 1
        resume = work/f"resume-{size}.raw" if capture_audio else None
        with desktop([*command, "--sound", "off"], size, audio_file=resume) as (send, title, finish):
            at(96)
            send('F9')
            send('r')
            at(0)
            restarted = finish()
        assert restarted.get("timeline") is None
        assert restarted['branch'] == 'run1' and restarted['score'] == 0
        assert restarted["audio"]["enabled"] == capture_audio and restarted["audio"]["cues"] == 0
        if capture_audio:
            assert restarted["audio"]["driver"] == "disk" and not any(resume.read_bytes())
        assert cli('replay', *opts, '--branch', 'A')['hash'] == result['hash']
    else:
        assert result['commands'] == 1 and result['tick'] == 74 and result['score'] == 20
        assert replay['hash'] == 'ED98A085537F8C623008A64D3F4FF9B445792BFE8699DFF14264F55394F26EBF'
        assert replay['world']['completed'] == 1 and replay['world']['solver'] == 'Rapier 2D'
    if frames:
        (frames / f'{sample}-{size}-{locale}-timeline.json').write_text(json.dumps(trace), encoding='utf-8')
        for index, file in enumerate(result['screenshots']):
            shutil.copyfile(file, frames / f'{sample}-{size}-{locale}-{index}.png')
    print(json.dumps(dict(project=sample, size=size, locale=locale, tick=result['tick'],
                          score=result['score'], device=result['device'], shots=len(result['screenshots']), audio=audio,
                          replay=replay['hash'])), flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--output', type=Path)
    parser.add_argument('--frames', type=Path)
    parser.add_argument('--audio', action='store_true', help='Check effects with the SDL disk driver only')
    parser.add_argument('--pick-pairs', type=int, default=1, metavar='N',
                        help='Alternate crate and courier selection N times per resolution (1..127)')
    p = parser.parse_args()
    if not 1 <= p.pick_pairs <= 127:
        parser.error('Expected 1..127 pick pairs')
    if p.frames:
        p.frames.mkdir(parents=True, exist_ok=False)
    if not __debug__ or sys.platform not in ('win32','linux'):
        raise RuntimeError('Expected Windows or Linux, with assertions enabled')
    os.environ.update(FORGE_QA_SILENT='1', SDL_AUDIODRIVER='dummy', SDL_RENDER_DRIVER='software')
    if os.name == 'nt':
        ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    with ExitStack() as stack:
        if p.output:
            work = p.output.resolve()
            work.mkdir(parents=True, exist_ok=False)
        else:
            work = Path(stack.enter_context(tempfile.TemporaryDirectory(prefix='Window play ')))
        for size, locale in [('1920x1080','ru'), ('2560x1440','en')]:
            for sample in ['depot','orbit']:
                exercise(work, sample, size, locale, p.frames, p.audio, p.pick_pairs)
