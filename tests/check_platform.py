"""Verify the same Rust/C# simulation on a clean Windows, macOS or Linux host."""
import argparse
import json
import os
from pathlib import Path
import platform
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
CORE = ROOT/'native/core'
ENV = dict(os.environ, DOTNET_NOLOGO='1', DOTNET_CLI_TELEMETRY_OPTOUT='1', PYTHONUTF8='1')
WORLD = 'f579546a402b21d66cf2f9261c4424bc7c1c5aad36661fe885d1199604dedf88'


def run(*cmd, report=False):
    print('>', *cmd, flush=True)
    job = subprocess.run(cmd, cwd=ROOT, env=ENV, check=True, timeout=600,
                         stdout=subprocess.PIPE if report else None)
    if report:
        return json.loads(job.stdout.splitlines()[-1])


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--report',type=Path)
    args = parser.parse_args()
    if not __debug__:
        raise RuntimeError('Assertions required')
    env = dict(system=platform.system(),machine=platform.machine())
    for action in ('test','build'):
        run('cargo',action,'--locked','--release','--manifest-path',CORE/'Cargo.toml',
            '--target-dir',CORE/'target')
    results={}
    for suite in ('Replay','Pose','Streaming'):
        results[suite]=run('dotnet','run','--project','tests/'+suite,'-c','Release',report=True)
    replay=results['Replay']
    assert replay['ok'] and replay['ticks']==1043 and replay['final']['world']==WORLD
    assert replay['final']['score']==2 and replay['firstBranchDifference']==250
    assert replay['navigation']['crossSolverReplay'] and replay['navigation']['cases']==250
    assert results['Pose']['deliveries']==2 and results['Pose']['samples']==323
    assert results['Streaming']['sectors']==64 and results['Streaming']['coldSeek']
    assert results['Streaming']['highWater']==7
    results['Server']=run(sys.executable,'-B','tests/server_test.py',report=True)
    server=results['Server']
    assert server['ok'] and server['restartTick']==200 and server['restartDeliveries']==1
    assert server['world']['tick']==96 and server['world']['delivered']==1
    assert server['coldReplay'] and server['standaloneReplay'] and server['automaticClock']
    with tempfile.TemporaryDirectory() as work:
        deploy=Path(work)/'Forge Server'
        run('dotnet','publish','managed/Forge.Server','-c','Release','--no-restore',
            '--no-self-contained','-p:UseAppHost=false','-o',deploy)
        # Reuse the full protocol tests with no project-relative library paths.
        import server_test
        server_test.OPTIONS['cwd']=work
        server_test.APP=['dotnet',str(deploy/'Forge.Server.dll')]
        assert server_test.check_manual()==server['world']
    summary=dict(host=env,checks=results,publishedServer=True)
    output=json.dumps(summary,indent=2)
    if args.report:
        args.report.parent.mkdir(parents=True,exist_ok=True)
        args.report.write_text(output+'\n',encoding='utf-8')
    print(output)


if __name__=='__main__':
    main()
