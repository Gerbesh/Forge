"""Cross-check a local Forge 0.3.0 build, journals, visual evidence and timing reports."""
import hashlib
import json
from pathlib import Path
import struct
import zipfile

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / 'out'
REVIEW = OUT / 'review-0.3.0'
VERSION = '0.3.0'


def read(path):
    return json.loads(path.read_bytes())


def digest(path):
    with path.open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def main():
    if not __debug__:
        raise RuntimeError('Assertions required')
    build = OUT / ('Forge-' + VERSION)
    archive = build.with_name(build.name+'.zip')
    sha = digest(archive)
    portable = read(REVIEW/'portable.json')
    assert sha == portable['sha256'] == archive.with_suffix('.zip.sha256').read_text('ascii').split()[0]
    assert portable['reports']==6 and not portable['sdkOnPath']
    needed = {(mode, w, w*9//16) for mode in ('Studio','StudioCleanup','Depot','Cleanup','StudioOrbit','Orbit') for w in (1920,2560)}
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
    summary = dict(version=VERSION, sha256=sha, archiveBytes=archive.stat().st_size,
                   sourceTest=source['revision'], windows=len(portable['runs']), games={}, performance={})
    with zipfile.ZipFile(archive) as z:
        def packed(relative):
            path = build/relative
            binary = z.read(build.name+'/'+relative)
            assert binary==path.read_bytes(), relative
            return hashlib.sha256(binary).hexdigest()

        binaries={key:packed('Studio/'+key) for key in
                  ['forge.dll','Forge.SDK.dll','forge_core.dll','forge_renderer.dll','forge_modules.dll']}
        for name, folder, module in [('depot','Depot','Studio'),('cleanup','Cleanup','Studio/cleanup'),('orbit','Orbit','Studio/orbit')]:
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
            video=REVIEW/data['clip']['file']
            summary['games'][name]=dict(contract=contract,module=game,captures=len(data['captures']),
                                        clip=video.name,clipSha256=digest(video))
            for scenario in (['delivery'] if name=='depot' else ['orbit'] if name=='orbit' else ['exit','cafe']):
                result = read(REVIEW/f'benchmark-{scenario}.json')
                assert result['project']==name and result['scenario']==scenario
                assert result['binaries']==binaries, 'Outdated benchmark binary'
                combinations={(w,mode,i) for w in (1920,2560) for mode in ['color','record','inspect'] for i in [1,2,3]}
                for row in result['runs']:
                    assert row['contract']==contract and row['steps']==330 and row['loops']>0
                    combinations.remove((row['width'],row['setting'],row['repeat']))
                assert not combinations
                summary['performance'][scenario]=result['stats']
    updates=read(REVIEW/'channel.json')
    assert updates['apply']['verified'] and updates['rollback']['verified']
    assert updates['apply']['version']==VERSION and updates['rollback']['version']=='0.2.0'
    assert digest(Path(updates['apply']['bundle'])/'verification.json')==digest(build/'verification.json')
    summary['updateBytes']=updates['payloadBytes']
    editions=read(REVIEW/'editions.json')
    assert editions['version']==VERSION and editions['rollbackVerified']
    assert editions['sequence']==['Demo','Full','Full+aurora','Full','Demo']
    assert len(editions['smoke'])==6 and editions['sessionReplay']==revision['A']['hash']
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
    assert support['synthetic'] and passed['unique']==support['distinct']==6
    assert passed['reports']==support['received']==6000 and support['rejected']==5
    assert all(support['outcomes'][key]['reports']==1 for key in ('different_world','different_build'))
    mods=read(REVIEW/'modules.json')
    # These trials allow 400 ticks per shot. Packaged replays use 80 per shot.
    assert mods['lua']['hash']==mods['wasm']['hash']
    assert mods['lua']['score']==84 and mods['simpleWin']['score']==88
    assert mods['missing']['hash']==mods['off']['hash'] and mods['off']['score']==60
    assert all(mods[k]['rejected'] for k in ('loop','badABI','badSolver','import'))
    assert read(REVIEW/'reload.json')['shaderRollback']
    summary.update(editions=sums,triage=passed,modules={k:v['score'] for k,v in mods.items() if 'score' in v})
    target=REVIEW/'release-0.3.0.json'
    target.write_text(json.dumps(summary,indent=2),encoding='utf-8')
    print(target)


if __name__ == '__main__':
    main()
