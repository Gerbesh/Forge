"""Compile and run the C host against a local Rust release library on Windows x64."""
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
CORE = ROOT/'native/core'
LIB = CORE/'target/release'


def toolchain():
    env = dict(os.environ)
    if shutil.which("cl.exe") and env.get("VSCMD_ARG_TGT_ARCH") == "x64":
        return env
    finder = Path(env['PROGRAMFILES(X86)'])/'Microsoft Visual Studio/Installer/vswhere.exe'
    vs = subprocess.check_output([finder,'-latest','-products','*','-requires',
             'Microsoft.VisualStudio.Component.VC.Tools.x86.x64','-property','installationPath','-utf8'],
             encoding='utf-8').strip()
    if not vs:
        raise RuntimeError("Visual Studio C++ x64 tools not found")
    config = Path(vs)/'VC/Auxiliary/Build/vcvars64.bat'
    output = subprocess.check_output(f'cmd.exe /d /u /c call "{config}" >nul && set',
                                     encoding='utf-16le', creationflags=subprocess.CREATE_NO_WINDOW)
    for line in output.splitlines():
        key, sep, value = line.partition('=')
        if sep and key:
            env[key.upper()] = value
    return env


def main():
    if not __debug__:
        raise ValueError('Run without -O')
    env = toolchain()
    (ROOT/'.work').mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT/'.work', prefix='C host ') as d:
        folder = Path(d)
        shutil.copyfile(LIB/'forge_core.dll', folder/'forge_core.dll')
        def run(abi):
            exe = folder/f'host{abi}.exe'
            subprocess.run([shutil.which('cl.exe', path=env['PATH']),'/nologo','/std:c17','/W4','/WX','/O2','/MT','/I'+str(CORE),
                            '/DREQUIRED_FORGE_ABI='+str(abi), ROOT/'samples/native/timeline.c',
                            LIB/'forge_core.dll.lib','/Fe:'+str(exe)],cwd=d,env=env,check=True)
            return subprocess.run([exe],cwd=d,env=env,capture_output=True,encoding='utf-8',timeout=10)
        good = run(1)
        good.check_returncode()
        data = [json.loads(row)['data'] for row in good.stdout.splitlines()]
        assert len(data)==9 and data[0] is True
        assert not data[1]['duplicate'] and data[2]['duplicate']
        assert data[3]['tick']==2 and not data[3]['commands']
        assert data[6]==data[8] and data[6]['tick']==3
        assert [x['input']['action'] for x in data[6]['commands']]==['dispatch']
        assert data[7]['tick']==2 and data[7]['pending']==1
        incompatible=run(2)
        assert incompatible.returncode==2 and not incompatible.stdout and 'expected 2, loaded 1' in incompatible.stderr
        print(json.dumps(dict(abi=1,requests=len(data),branchesEqual=True,duplicateIgnored=True,abi2Rejected=True)))


if __name__ == '__main__':
    main()
