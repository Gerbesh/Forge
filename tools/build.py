"""Independent, repeatable CLI and optional standalone player build."""
from pathlib import Path
import os, shutil, subprocess, sys
if __package__:
    from .local_reports import is_local_report
else:
    from local_reports import is_local_report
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
    import distribution_notices as distribution
    packages=Path(os.environ.get('NUGET_PACKAGES',Path.home()/'.nuget/packages'))
    rust_source=None
    dlls=[compile_native(name) for name in ('core','renderer','modules')]
    managed=root/'managed'
    sources=[p for p in managed.rglob('*') if p.suffix in ('.cs','.csproj','.props') and 'obj' not in p.parts and 'bin' not in p.parts]+dlls+[root/'global.json',root/'LICENSE', Path(__file__),root/'tools/notices.py',root/'tools/distribution_notices.py']
    sources.extend(p for folder in ('ui','localization','materials') for p in (root/'samples/depot'/folder).glob('*.json'))
    for only in (False,True):
        if only and '--player' not in sys.argv: break
        folder=root/'out'/('player' if only else 'cli')
        exe=folder/('ForgePlayer.exe' if only else 'forge.exe')
        stamp=folder/'.built'
        deps=exe.with_suffix('.deps.json')
        rebuild='--rebuild' in sys.argv or not exe.exists() or not deps.exists() or not current(stamp,sources)
        if rebuild:
            run('dotnet','publish', str(managed/'Forge.Cli'),'-c','Release','-r','win-x64','--self-contained','true',
                '-p:PlayerOnly='+str(only).lower(),'-p:NuGetAudit=false','--nologo','-v:q','-o',str(folder))
        else:
            try:
                distribution.verify(deps)
                rust_source=folder/'notices'
                continue
            except (OSError,ValueError):
                pass  # Reconstruct a missing or damaged index from the build inputs.
        rust_source=distribution.install(deps,packages,rust_source)
        stamp.touch()
    for name in ('depot','cleanup','orbit','line'):
        copy_template(name)
def copy_template(name, destination=root/'out/cli/templates'):
    template=destination/name
    sample=root/'samples'/name
    for folder,dirs,files in os.walk(sample):
        dirs[:]=[d for d in dirs if d not in {'bin','obj','.forge','dist','.git'}]
        for name in files:
            if is_local_report(name):
                continue
            f=Path(folder)/name
            dest=template/f.relative_to(sample)
            if not current(dest,[f]):
                dest.parent.mkdir(parents=True,exist_ok=True)
                shutil.copy2(f,dest)
    for f in template.rglob('*'):
        if is_local_report(f) and f.is_file():
            raise ValueError(f"Move local reports out of generated template {template.name} before building")
        if f.is_file() and not (sample/f.relative_to(template)).is_file():
            f.unlink()
if __name__=='__main__':
    try: main()
    except (OSError,ValueError,subprocess.CalledProcessError) as error:
        print(error,file=sys.stderr)
        sys.exit(1)
