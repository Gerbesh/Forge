"""Hold a newly staged template without FILE_SHARE_DELETE, then release or claim its final name."""
from ctypes import WinDLL, c_wchar_p, c_uint, c_void_p, get_last_error
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import time

ROOT=Path(__file__).resolve().parents[1]
kernel=WinDLL("kernel32",use_last_error=True)
open_dir=kernel.CreateFileW
open_dir.argtypes=[c_wchar_p,c_uint,c_uint,c_void_p,c_uint,c_uint,c_void_p]
open_dir.restype=c_void_p
kernel.CloseHandle.argtypes=[c_void_p]
kernel.CloseHandle.restype=c_uint


def run(cli,base,race):
    game=base/("collision" if race else "release")
    with subprocess.Popen([cli,'create',game,'--3d'],cwd=base,stdout=subprocess.PIPE,stderr=subprocess.PIPE,
                          creationflags=subprocess.CREATE_NO_WINDOW) as child:
        start=time.monotonic()
        while child.poll() is None and time.monotonic()-start<15:
            staged=next(base.glob(game.name+'-*'),None)
            if staged:
                break
        else:
            raise RuntimeError("Missed the staging window")
        handle=open_dir(str(staged),0x80000000,3,None,3,0x02000000,None)
        if handle==c_void_p(-1).value:
            raise OSError(get_last_error(),"Failed to hold staging directory")
        try:
            while not (staged/'game.toml').exists() or not (staged/'staging/119').exists():
                if child.poll() is not None or time.monotonic()-start>20:
                    raise RuntimeError(f"Staging did not finish: {child.communicate(timeout=3)}")
                time.sleep(.005)
            time.sleep(.16)
            if child.poll() is not None:
                raise RuntimeError(f"Child exited with an open handle: {child.communicate()}")
            if race:
                game.mkdir()
                (game/'owner.txt').write_text('keep')
        finally:
            kernel.CloseHandle(handle)
        out,errors=child.communicate(timeout=10)
        data=json.loads(out)
        if race:
            assert child.returncode!=0 and 'error' in data
            assert list(game.iterdir())==[game/'owner.txt'] and (game/'owner.txt').read_text()=='keep'
        else:
            assert child.returncode==0 and data['id']==game.name and not staged.exists(),errors
            assert (game/'game.toml').is_file() and (game/'code/World.cs').is_file()


def main():
    if not __debug__:
        raise RuntimeError('Assertions required')
    (ROOT/'.work').mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT/'.work',prefix='Lock QA ') as temp:
        path=Path(temp)
        studio=path/'test-cli'
        shutil.copytree(os.environ.get('FORGE_LOCK_CLI',ROOT/'out/cli'),studio)
        # Keep the copy phase long enough to reliably acquire the handle even on a fast SSD.
        slow=studio/'templates/depot/staging'
        slow.mkdir()
        for i in range(120):
            (slow/str(i)).write_bytes(b'qa')
        for race in (False,True):
            run(studio/'forge.exe',path,race)
        print('Transient lock recovered and competing destination preserved')


if __name__=='__main__':
    main()
