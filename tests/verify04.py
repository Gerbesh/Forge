"""Reproduce Forge 0.4.0 QA in a clean checkout, or audit the local reference release."""
import argparse
import json
import os
from pathlib import Path
import subprocess
import sys

ROOT=Path(__file__).resolve().parents[1]
OUT=ROOT/'out'
REVIEW=OUT/'review-0.4.0'
PREVIOUS=OUT/'Forge-0.3.0'
CURRENT=OUT/'Forge-0.4.0'
STUDIO=CURRENT/'Studio'
CLI=OUT/'cli/forge.exe'
PY=[sys.executable,'-B']


def steps():
    yield [*PY,'tools/build.py','--player'],None
    if not CURRENT.exists():
        yield [*PY,'tools/bundle.py','--name',CURRENT.name],None
    for crate in ('core','renderer','modules'):
        yield ['cargo','test','--release','--offline','--locked','--manifest-path',f'native/{crate}/Cargo.toml'],None
    for test in ('Replay','Pose','Audio','Streaming'):
        yield ['dotnet','run','--project','tests/'+test,'-c','Release'],test+'.txt'
    for test in ('native_host','server_test','integration','graph_test','impact_test','impact_mcp_test',
                 'mcp_test','assets_test','reload','modules_test','channel_test','editions_test','triage_test',
                 'scaffold_lock','divergence_test','source_build'):
        yield [*PY,f'tests/{test}.py'],None
    for test in ('workspace_test','workspace_jobs_test'):
        yield [*PY,f'tests/{test}.py','--cli',CLI],None
    yield [*PY,'tests/migration_test.py','--project','samples/depot','--cli',CLI],'migration_test.txt'
    yield [*PY,'tests/showcase.py','--video'],None
    yield [*PY,'tools/asset_review.py'],None
    yield [*PY,'tests/asset_review_test.py'],None
    yield [*PY,'tests/portable.py'],None
    yield [*PY,'tools/channel.py','rehearse',PREVIOUS,CURRENT],'channel.json'
    yield [*PY,'tools/editions.py','rehearse',CURRENT,'--smoke'],'editions.json'
    yield [*PY,'tests/aurora_test.py'],None
    yield [*PY,'tools/export_editions.py',REVIEW/'editions.json'],'exports.json'
    yield [*PY,'tests/scheduler_test.py','--studio',STUDIO],None
    yield [*PY,'tools/scheduler.py','--studio',STUDIO,'--frames','150','--repeats','2','--out',REVIEW/'mixed.json'],None
    for scenario in ('ferry','delivery','exit','cafe','orbit','repeat-orbit'):
        label='benchmark-'+scenario if scenario!='repeat-orbit' else scenario
        yield [*PY,'tests/perf.py','--frames','330','--repeats','3','--scenario',scenario.removeprefix('repeat-'),
               '--output',REVIEW/(label+'.json')],None
    yield [*PY,'tests/release_check.py'],None


def run(cmd, target=None):
    cmd=list(map(str,cmd))
    print(subprocess.list2cmdline(cmd),flush=True)
    env=dict(os.environ,PYTHONUTF8='1',DOTNET_NOLOGO='1',DOTNET_CLI_TELEMETRY_OPTOUT='1')
    result=subprocess.run(cmd,cwd=ROOT,env=env,stdout=subprocess.PIPE if target else None,check=True)
    if target:
        raw=result.stdout.decode('utf-8-sig').strip()
        if target=='Streaming.txt':
            raw=raw.splitlines()[-1]
        if target.endswith('.json') or target in ('Streaming.txt','migration_test.txt'):
            json.loads(raw)
        (REVIEW/target).write_text(raw+'\n',encoding='utf-8')


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('action',choices=['plan','collect','audit','audit-zip'],nargs='?',default='plan')
    args=parser.parse_args()
    if args.action in ('audit','audit-zip'):
        flags=['--from-zip'] if args.action=='audit-zip' else []
        run([*PY,'tests/release_check.py','--reference','docs/RELEASE-0.4.sha256',*flags])
        return
    jobs=list(steps())
    if args.action=='plan':
        for i,(cmd,target) in enumerate(jobs,1):
            print(i,subprocess.list2cmdline(list(map(str,cmd))),('-> '+target) if target else '')
        return
    if not (PREVIOUS/'Studio/forge.exe').is_file():
        parser.error('Extract the previous Forge-0.3.0 bundle to out first')
    if CURRENT.exists() != (OUT/'Forge-0.4.0.zip').is_file():
        parser.error('Expected both the extracted folder and its ZIP or neither')
    if REVIEW.exists() or (OUT/'Editions-0.4.0').exists():
        parser.error('Use a clean checkout. Existing QA and edition directories are preserved.')
    REVIEW.mkdir(parents=True)
    for i,(cmd,target) in enumerate(jobs,1):
        print(f'[{i}/{len(jobs)}]',end=' ')
        run(cmd,target)


if __name__=='__main__':
    main()
