"""Build the portable terminal host, native libraries and four templates."""
import os
from pathlib import Path
import subprocess
import sys
import build

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT/'out/runner'


def main():
    if sys.platform not in ('win32','darwin','linux'):
        raise SystemExit('Expected Windows, Linux or macOS.')
    env=dict(os.environ,DOTNET_NOLOGO='1',DOTNET_CLI_TELEMETRY_OPTOUT='1')
    for crate in ('core','modules','renderer'):
        directory=ROOT/'native'/crate
        subprocess.run(['cargo','build','--release','--locked','--target-dir',directory/'target'],
                       cwd=directory,env=env,check=True)
    subprocess.run(['dotnet','publish','managed/Forge.Runner','--nologo','-c','Release',
                    '--no-self-contained','-o',OUT],cwd=ROOT,env=env,check=True)
    if '--player' in sys.argv:
        from linux_player import publish
        publish(OUT, env)
    for name in ('depot','cleanup','orbit','line'):
        build.copy_template(name,OUT/'templates')
    subprocess.run(['dotnet',OUT/'Forge.Runner.dll','doctor'],check=True,cwd=ROOT,env=env)


if __name__=='__main__':
    main()
