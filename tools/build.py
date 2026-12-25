"""Independent, repeatable CLI and optional standalone player build."""
from pathlib import Path
import os, shutil, subprocess, sys
import json
root = Path(__file__).resolve().parents[1]
os.chdir(root)
env = dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT='1', DOTNET_NOLOGO='1')
def run(*args, cwd=root):
    print(">", *args, file=sys.stderr)
    subprocess.run(args,cwd=cwd,env=env,stdout=sys.stderr,check=True)
def current(target, files):
    return target.is_file() and all(f.stat().st_mtime_ns <= target.stat().st_mtime_ns for f in files if f.is_file())
def compile_native(name):
    crate = root/'native'/name
    dll=crate/'target/release'/('forge_'+name+'.dll')
    inputs=[*(f for f in (crate/'src').rglob('*') if f.name!='tests.rs'),crate/'Cargo.toml',crate/'Cargo.lock']
    if not current(dll,inputs) or '--rebuild' in sys.argv:
        run('cargo','build','--release','--locked',cwd=crate)
    return dll
def main():
    dlls=[compile_native(name) for name in ('core','renderer','modules')]
    managed=root/'managed'
    sources=[p for p in managed.rglob('*') if p.suffix in ('.cs','.csproj','.props') and 'obj' not in p.parts and 'bin' not in p.parts]+dlls+[root/'global.json',root/'LICENSE', Path(__file__),root/'tools/notices.py']
    sources.extend(p for folder in ('ui','localization','materials') for p in (root/'samples/depot'/folder).glob('*.json'))
    for only in (False,True):
        if only and '--player' not in sys.argv: break
        folder=root/'out'/('player' if only else 'cli')
        exe=folder/('ForgePlayer.exe' if only else 'forge.exe')
        stamp=folder/'.built'
        if '--rebuild' in sys.argv or not exe.exists() or not current(stamp,sources):
            run('dotnet','publish', str(managed/'Forge.Cli'),'-c','Release','-r','win-x64','--self-contained','true',
                '-p:PlayerOnly='+str(only).lower(),'-p:NuGetAudit=false','--nologo','-v:q','-o',str(folder))
            import notices
            notice_dir = folder/'notices'
            notices.generate(notice_dir)
            shutil.copy2(root/'LICENSE',notice_dir/'Forge-LICENSE.txt')
            packages=Path(os.environ.get('NUGET_PACKAGES',Path.home()/'.nuget/packages'))
            deps=json.loads(exe.with_suffix('.deps.json').read_text('utf-8-sig'))
            for entry in deps['libraries']:
                package,version=entry.lower().split('/')
                if not package.startswith('runtimepack.'): continue
                package=package.removeprefix('runtimepack.')
                for src in (packages/package/version).glob('*'):
                    if src.name.lower().startswith(('license','third-party-notices')):
                        shutil.copy2(src,notice_dir/(package+'-'+src.name))
            stamp.touch()
    for name in ('depot','cleanup','orbit','line'):
        copy_template(name)
def copy_template(name, destination=root/'out/cli/templates'):
    template=destination/name
    sample=root/'samples'/name
    for folder,dirs,files in os.walk(sample):
        dirs[:]=[d for d in dirs if d not in {'bin','obj','.forge','dist','.git'}]
        for name in files:
            f=Path(folder)/name
            dest=template/f.relative_to(sample)
            if not current(dest,[f]):
                dest.parent.mkdir(parents=True,exist_ok=True)
                shutil.copy2(f,dest)
    for f in template.rglob('*'):
        if f.is_file() and not (sample/f.relative_to(template)).is_file():
            f.unlink()
if __name__=='__main__':
    try: main()
    except (OSError,subprocess.CalledProcessError) as error:
        print(error,file=sys.stderr)
        sys.exit(1)
