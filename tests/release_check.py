"""Cross-check a local Forge 0.4.0 build, journals, visual evidence and timing reports."""
import argparse
import hashlib
import json
from pathlib import Path
import statistics
import struct
import subprocess
import sys
import tempfile
import zipfile

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / 'out'
REVIEW = OUT / 'review-0.4.0'
VERSION = '0.4.0'
sys.path.insert(0, str(ROOT/'tools'))
import asset_review


def read(path):
    return json.loads(path.read_bytes())


def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def compare_tree(archive, build):
    # Enumerate the local tree first. Never construct file paths from ZIP entries.
    paths={p.relative_to(build.parent).as_posix():p for p in build.rglob('*') if p.is_file()}
    assert len(archive.infolist())==len(paths) and set(archive.namelist())==set(paths), (
        'Archive inventory differs. To verify the original ZIP independently of local sessions, '
        'run python -B tests/verify04.py audit-zip')
    verified={}
    for name,path in paths.items():
        assert path.resolve().is_relative_to(build.resolve()) and not path.is_symlink(), name
        with archive.open(name) as stream:
            checksum=hashlib.file_digest(stream,'sha256').hexdigest()
        assert checksum==digest(path), name
        verified[path.relative_to(build).as_posix()]=checksum
    return verified


def verify_clip(name, info):
    assert info['file']==name+'.mp4'
    path=REVIEW/info['file']
    cmd=['ffprobe','-v','error','-count_frames','-of','json','-show_entries',
         'stream=codec_name,codec_type,width,height,nb_frames,nb_read_frames,avg_frame_rate',path]
    check=subprocess.run(cmd,capture_output=True,check=True,timeout=90)
    assert not check.stderr, check.stderr[:300]
    stream,=json.loads(check.stdout)['streams']
    assert stream.pop('codec_name')=='h264'
    assert stream.pop('nb_read_frames')==stream['nb_frames']
    assert stream['nb_frames']==dict(depot='120',cleanup='320',orbit='240',line='301')[name]
    assert (stream['width'],stream['height'],stream['avg_frame_rate'])==(1920,1080,'20/1')
    assert stream['codec_type']=='video' and dict(file=path.name,**stream)==info
    return digest(path)


def measure(data, contract, binaries, baseline):
    assert data['binaries']==binaries, 'Outdated benchmark binary'
    groups={(w,m):[] for w in (1920,2560) for m in ('color','record','inspect')}
    for row in data['runs']:
        assert row['contract']==contract and row['steps']==330 and row['loops']>0
        assert row['scenario']==data['scenario'] and row['project']==data['project']
        assert row['height']==row['width']*9//16 and row['mode']=='render'
        assert row['record']==(row['setting']!='color') and row['inspect']==(row['setting']=='inspect')
        assert all(row[k]==baseline[k] for k in ('device','cycleHash','finalHash'))
        groups[row['width'],row['setting']].append(row)
    stats=[]
    for (width,setting), rows in groups.items():
        assert sorted(row['repeat'] for row in rows)==[1,2,3]
        fps=[row['fps'] for row in rows]
        gpu=[row['gpuMs']['median'] for row in rows if row['gpuMs'] is not None]
        stats.append(dict(width=width,setting=setting,fps=round(statistics.median(fps),2),
                          frameMs=round(statistics.median(r['wallMs']['median'] for r in rows),3),
                          p95FrameMs=round(statistics.median(r['wallMs']['p95'] for r in rows),3),
                          gpuMs=round(statistics.median(gpu),3) if gpu else None))
    assert stats==data['stats'], 'Summary differs from raw timings'
    for item, rows in zip(stats,groups.values()):
        item.update(minFps=round(min(r['fps'] for r in rows),2),maxFps=round(max(r['fps'] for r in rows),2))
    return stats


def main():
    if not __debug__:
        raise RuntimeError('Assertions required')
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--reference',type=Path,help='Compare ZIPs and videos to a trusted checksum list')
    parser.add_argument('--from-zip',action='store_true',help='Use a fresh extraction of the pinned release')
    args=parser.parse_args()
    build = OUT / ('Forge-' + VERSION)
    archive = build.with_name(build.name+'.zip')
    sha = digest(archive)
    if not args.from_zip:
        return verify(args,build,archive,sha)
    if not args.reference:
        parser.error('--from-zip requires a trusted --reference')
    entries=[line.split() for line in args.reference.read_text('ascii').splitlines()]
    assert [checksum for checksum,name in entries if name==archive.name]==[sha], 'Unexpected release ZIP'
    (ROOT/'.work').mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT/'.work',prefix='Audit ') as scratch:
        clean=Path(scratch)/build.name
        with zipfile.ZipFile(archive) as z:
            assert all((Path(scratch)/n).resolve().is_relative_to(clean) for n in z.namelist())
            z.extractall(scratch)
        verify(args,clean,archive,sha)


def verify(args,build,archive,sha):
    portable = read(REVIEW/'portable.json')
    assert sha == portable['sha256'] == archive.with_suffix('.zip.sha256').read_text('ascii').split()[0]
    assert portable['reports']==8 and not portable['sdkOnPath']
    needed = {(mode, w, w*9//16) for mode in ('Studio','StudioCleanup','Depot','Cleanup','StudioOrbit','Orbit','StudioLine','Line') for w in (1920,2560)}
    for run in portable['runs']:
        assert run['ok'] and run['isolated'] and not run['exitCode']
        assert run['liveVerified'] == run['mode'].startswith('Studio')
        needed.remove((run['mode'], *run['client']))
    assert not needed
    films = read(REVIEW/'showcase.json')
    revision = read(build/'verification.json')
    source = read(REVIEW/'source-build.json')
    hashes = {item['name']: item['hash'] for item in source['projects']}
    assert source['doctor']['engine']==VERSION and source['playerRender']
    assert hashes['depot_a']==hashes['depot_b']==revision['A']['hash']
    assert hashes['hall']==revision['cleanup']['A']['hash']
    assert hashes['pins']==revision['orbit']['A']['hash']
    assert hashes['tram']==revision['line']['A']['hash']
    summary = dict(version=VERSION, sha256=sha, archiveBytes=archive.stat().st_size,
                   sourceTest=source['revision'], windows=len(portable['runs']), games={}, performance={})
    with zipfile.ZipFile(archive) as z:
        tree=compare_tree(z,build)
        summary['verifiedFiles']=len(tree)
        def packed(relative):
            return tree[relative]

        binaries={key:packed('Studio/'+key) for key in
                  ['forge.dll','Forge.SDK.dll','forge_core.dll','forge_renderer.dll','forge_modules.dll']}
        packed('Depot/assets/rack/manifest.json')
        packed('Depot/assets/rack/geometry.bin')
        audit = asset_review.report(asset_review.evidence(ROOT/'samples/depot', build/'Depot', REVIEW))
        assert audit == read(REVIEW/'rack-review.json')
        summary['rackFingerprint'] = audit['fingerprint']
        for name, folder, module in [('depot','Depot','Studio'),('cleanup','Cleanup','Studio/cleanup'),('orbit','Orbit','Studio/orbit'),('line','Line','Studio/line')]:
            data = films[name]
            game = packed(folder+'/Game.dll')
            assert game==packed(module+'/Game.dll')
            packed(folder+'/ForgePlayer.exe')
            contract=read(build/folder/'build.json')['contract']
            assert data['diagnostics']['sourceMatches'] and data['diagnostics']['separateBuild']
            for branch in 'AB':
                filename = f'Replays/{name}-{branch}.json'
                packed(filename)
                record=read(build/filename)
                state=(revision if name=='depot' else revision[name])[branch]
                prefix='' if name=='depot' else name
                assert record['hash']==state['hash']==portable[prefix+branch]
                assert record['contract']==contract and record['tick']==state['tick']
            for capture in data['captures']:
                frame=REVIEW/capture['file']
                assert capture['contract']==contract and digest(frame)==capture['sha256']
                with frame.open('rb') as f:
                    header=f.read(24)
                assert header.startswith(b'\x89PNG\r\n\x1a\n')
                assert struct.unpack('>II',header[16:])==(capture['width'],capture['height'])
            clip_sha=verify_clip(name,data['clip'])
            summary['games'][name]=dict(contract=contract,module=game,captures=len(data['captures']),
                                        clip=data['clip']['file'],clipSha256=clip_sha)
            for scenario in (['delivery'] if name=='depot' else ['orbit'] if name=='orbit' else ['ferry'] if name=='line' else ['exit','cafe']):
                result = read(REVIEW/f'benchmark-{scenario}.json')
                assert result['project']==name and result['scenario']==scenario
                baseline=result['runs'][0]
                summary['performance'][scenario]=measure(result,contract,binaries,baseline)
                if scenario=='orbit':
                    repeat=read(REVIEW/'repeat-orbit.json')
                    assert repeat['project']==name and repeat['scenario']==scenario
                    summary['orbitRepeat']=measure(repeat,contract,binaries,baseline)
    stream=read(REVIEW/'Streaming.txt')
    assert stream['sectors']==64 and stream['highWater']==7 and stream['coldSeek']
    assert stream['fetch'] and stream['evict'] and stream['peakPeople']>0
    tram=films['line']
    assert tram['scores']==[26,19] and tram['traveler']['kind']=='traveler'
    assert tram['traveler']['tick']==60 and tram['traveler']['deck']==2
    a,b=tram['captures'][:2]
    assert a['maps']==b['maps'] and a['worldHash']==b['worldHash'] and a['sha256']!=b['sha256']
    for key in ('bloomExtract','bloomHorizontal','bloomVertical'):
        assert tram['effects']['off'][key]==-1 and tram['effects']['on'][key]>=0
    migration=read(REVIEW/'migration_test.txt')
    assert migration['sourceEngine']=='0.3.0' and migration['targetEngine']==VERSION
    assert not migration['fixtureOnly'] and migration['delayedDelivery']==116
    assert all(migration[k] for k in ('ok','crashRecovery','rollback','incompatibleRejected','divergenceRejected'))
    divergence=read(REVIEW/'divergence.json')
    assert divergence['same']['checked']==97 and divergence['same']['differentTicks']==0
    assert divergence['line']['firstDifference']['tick']==100 and divergence['partial']['firstDifference']['tick']==23
    impact=read(REVIEW/'impact.json')
    mcp=read(REVIEW/'impact-mcp.json')
    assert set(impact)==set(summary['games']) and mcp['source']==impact['line']['version']
    assert mcp['staleRejected'] and mcp['refresh'] and mcp['noGameExecution']
    mixed=read(REVIEW/'mixed.json')
    assert mixed['status']=='ok' and mixed['binaries']==binaries
    assert sorted(b['mode'] for b in mixed['batches'])==['mixed','mixed','solo','solo']
    assert all(b['status']=='ok' and len(b['tasks'])==(4 if b['mode']=='mixed' else 2) for b in mixed['batches'])
    summary.update(streaming=stream, migration=migration, impact=mcp, mixed=mixed['comparison'],
                   divergence={k:v['firstDifference']['tick'] for k,v in divergence.items() if v['firstDifference']})
    updates=read(REVIEW/'channel.json')
    assert updates['apply']['verified'] and updates['rollback']['verified']
    assert updates['apply']['version']==VERSION and updates['rollback']['version']=='0.3.0'
    assert digest(Path(updates['apply']['bundle'])/'verification.json')==digest(build/'verification.json')
    summary['updateBytes']=updates['payloadBytes']
    editions=read(REVIEW/'editions.json')
    assert editions['version']==VERSION and editions['rollbackVerified']
    assert editions['sequence']==['Demo','Full','Full+aurora','Full','Demo']
    assert len(editions['smoke'])==7 and editions['sessionReplay']==revision['A']['hash']
    exports=OUT/('Editions-'+VERSION)
    lines=(exports/'SHA256SUMS.txt').read_text('ascii').splitlines()
    sums={line.split()[1]:line.split()[0] for line in lines}
    assert len(lines)==4 and set(sums)=={f'Forge-{VERSION}-{kind}.zip' for kind in ('Demo','Full','Playtest','aurora')}
    for kind in ('Demo','Full','Playtest','aurora'):
        filename=f'Forge-{VERSION}-{kind}.zip'
        assert digest(exports/filename)==sums[filename], filename
        with zipfile.ZipFile(exports/filename) as z:
            data=z.read(kind+'/manifest.json')
            assert hashlib.sha256(data).hexdigest()==editions['manifests'][kind], filename
            manifest=json.loads(data)
            if kind=='Full':
                assert {n.lower() for n in manifest['players']}==set(summary['games'])
            for name,player in manifest['players'].items():
                if kind=='aurora':
                    assert manifest['dlcVersion']==read(ROOT/'samples/editions/aurora.json')['version']
                    assert manifest['baseContract']==summary['games']['depot']['contract']
                    assert player['contract']!=manifest['baseContract']
                else:
                    assert player['contract']==summary['games'][name.lower()]['contract']
                for path,entry in player['files'].items():
                    with z.open(f'{kind}/players/{name}/{path}') as stream:
                        assert hashlib.file_digest(stream,'sha256').hexdigest()==entry['sha256'], (filename,path)
    support=read(REVIEW/'triage.json')
    passed=support['outcomes']['reproduced']
    assert support['synthetic'] and passed['unique']==support['distinct']==8
    assert passed['reports']==support['received']==8000 and support['rejected']==5
    assert all(support['outcomes'][key]['reports']==1 for key in ('different_world','different_build'))
    mods=read(REVIEW/'modules.json')
    # These trials allow 400 ticks per shot. Packaged replays use 80 per shot.
    assert mods['lua']['hash']==mods['wasm']['hash']
    assert mods['lua']['score']==84 and mods['simpleWin']['score']==88
    assert mods['missing']['hash']==mods['off']['hash'] and mods['off']['score']==60
    assert all(mods[k]['rejected'] for k in ('loop','badABI','badSolver','import'))
    assert read(REVIEW/'reload.json')['shaderRollback']
    summary.update(editions=sums,triage=passed,modules={k:v['score'] for k,v in mods.items() if 'score' in v})
    artifacts={archive.name:sha,**sums,**{v['clip']:v['clipSha256'] for v in summary['games'].values()}}
    if args.reference:
        items=[line.split() for line in args.reference.read_text('ascii').splitlines()]
        assert len(items)==len(artifacts) and {name:value for value,name in items}==artifacts, 'Release checksum mismatch'
    target=REVIEW/('release-0.4.0-zip.json' if args.from_zip else 'release-0.4.0.json')
    target.write_text(json.dumps(summary,indent=2),encoding='utf-8')
    print(target)


if __name__ == '__main__':
    main()
