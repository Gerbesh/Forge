"""Reproduce the two demo routes and capture verifiable frames, clips and reports."""
import argparse
import hashlib
import json
import os
from unittest.mock import patch
from pathlib import Path
import shutil
import subprocess
import tempfile
from integration import invoke, REVIEW, ROOT


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--video',action='store_true')
    video=parser.parse_args().video
    if not __debug__:
        raise RuntimeError('Assertions required')
    REVIEW.mkdir(exist_ok=True,parents=True)
    (ROOT/'.work').mkdir(exist_ok=True)
    record={}
    with tempfile.TemporaryDirectory(dir=ROOT/'.work',prefix='Forge scenes ') as temp:
        for sample in ['line','orbit','cleanup','depot']:
            project=Path(temp)/sample
            invoke('create',project,'--sample',sample,'--2d' if sample=='orbit' else '--3d')
            def do(*args,ok=True):
                return invoke(*args,project=project,ok=ok)
            result=record[sample]={'captures':[]}
            def capture(name,*args,w=1920):
                f=do('capture','--ui','--width',w,'--height',w*9//16,*args)
                file=Path(f['png'])
                target=REVIEW/(name+'.png')
                shutil.copyfile(file,target)
                maps=hashlib.sha256(file.with_name('maps.br').read_bytes()).hexdigest()
                image=hashlib.sha256(file.read_bytes()).hexdigest()
                result['captures'].append(dict(file=target.name,sha256=image,maps=maps,
                    **{k:f[k] for k in ['contract','worldHash','branch','tick','lod','design','triangles','width','height','gpuMs']}))
                return f
            def clip(branch,end):
                if not video:return
                report=do('video','--branch',branch,'--ui','--to',end)
                clip=REVIEW/(sample+'.mp4')
                shutil.copyfile(report['file'],clip)
                probe=subprocess.run(['ffprobe','-v','error','-of','json','-show_entries',
                      'stream=codec_type,width,height,nb_frames,avg_frame_rate',clip],check=True,capture_output=True)
                streams=json.loads(probe.stdout)['streams']
                assert len(streams)==1 and streams[0]['codec_type']=='video'
                assert (streams[0]['width'],streams[0]['height'])==(1920,1080)
                assert int(streams[0]['nb_frames'])==end+1 and streams[0]['avg_frame_rate']=='20/1'
                result['clip']=dict(file=clip.name,**streams[0])
            assert do('ui-check')['ok']
            if sample=='line':
                do('command','depart','--id','do_not_export_sentinel')
                do('simulate','--ticks',60)
                do('snapshot','crossing')
                bright=capture('line-crossing','--light','dusk','--bloom','on')
                calm=capture('line-no-bloom','--light','dusk','--bloom','off')
                assert bright['design']['bloom'] and not calm['design']['bloom']
                assert bright['streaming']['sectors']==64 and bright['streaming']['decks']==2
                assert bright['streaming']['proxies']>=1 and bright['streaming']['near']>=1
                assert bright['worldHash']==calm['worldHash'] and bright['pixels']==calm['pixels']
                a,b=result['captures']
                assert a['maps']==b['maps'] and a['sha256']!=b['sha256']
                result['effects']=dict(on=bright['passesMs'],off=calm['passesMs'])
                assert all(calm['passesMs'][k]==-1 for k in ('bloomExtract','bloomHorizontal','bloomVertical'))
                wide=capture('line-wide','--zoom',68,'--locale','en','--light','night',w=2560)
                assert wide['streaming']['near']==0 and wide['lod']==1
                do('simulate','--ticks',40)
                do('snapshot','market')
                do('command','pass')
                choice=do('simulate','--ticks',80)
                assert choice['world']['queued']==14
                capture('line-park','--route')
                do('command','board')
                park=do('simulate','--ticks',120)
                capture('line-pier','--light','dusk')
                point=next(p for n,p in bright['pixels'].items() if int(n)>=10000)
                obs=do('inspect','pixel',point['x'],point['y'],'--frame',bright['frame'])['observation']
                assert obs['kind']=='traveler' and obs['tick']==60
                result['traveler']=obs
                do('fork','B','--point','market')
                do('command','board')
                do('simulate','--ticks',120)
                do('command','pass')
                market=do('simulate','--ticks',80)
                result['scores']=[park['world']['score'],market['world']['score']]
                assert result['scores']==[26,19]
                capture('line-compare','--compare','--branch','A','--locale','en',w=2560)
                clip('A',300)
            elif sample=='orbit':
                do('command','center','--id','do_not_export_sentinel')
                do('simulate','--ticks',34)
                do('snapshot','flight')
                frame=capture('orbit-flight')
                assert frame['renderer']=='2d' and frame['passesMs']['shadow']==-1
                assert all(str(tube) in frame['pixels'] for tube in (60,61,62))
                capture('orbit-trail','--route','--locale','en',w=2560)
                do('simulate','--ticks',46)
                def launch(actions):
                    for tube in actions:
                        do('command',tube)
                        status=do('simulate','--ticks',80)
                    return status
                win=launch(['left','right'])
                assert do('replay','--point','flight')['tick']==34
                do('fork','B','--point','origin')
                other=launch(['left','center','right'])
                result['scores']=[win['world']['score'],other['world']['score']]
                assert result['scores']==[84,64] and win['world']['won'] and not other['world']['won']
                capture('orbit-compare','--compare','--branch','A')
                clip('A',239)
            elif sample=='cleanup':
                do('command','exit',ok=False)
                do('command','call','--id','do_not_export_sentinel')
                pickup=do('simulate','--ticks',56)
                assert pickup['world']['hasBrush'] and pickup['world']['state']=='Choose'
                do('snapshot','ready')
                capture('cleanup-choice')
                do('command','exit')
                walk=do('simulate','--ticks',48)
                assert walk['world']['state']=='Moving'
                capture('cleanup-route','--route','--locale','en',w=2560)
                wash=do('simulate','--ticks',60)
                assert wash['world']['state']=='Washing' and 0<wash['world']['exit']<1
                capture('cleanup-washing')
                success=do('simulate','--ticks',156)
                assert success['tick']==320 and success['world']['cleaned']==2
                assert success['world']['satisfaction']==75 and success['world']['rushPenalty']==0
                assert do('replay','--navigation','bfs')['matchesHead']
                do('fork','B','--point','ready')
                do('command','cafe')
                alternate=do('simulate','--ticks',264)
                assert alternate['world']['cleaned']==2 and alternate['world']['satisfaction']==56
                assert alternate['world']['rushPenalty']==20
                result['scores']=[success['world']['satisfaction'],alternate['world']['satisfaction']]
                assert do('compare','A','B')['commonInputs']==1
                capture('cleanup-compare','--compare','--branch','A')
                clip('A',319)
            else:
                do('command','dispatch','--id','do_not_export_sentinel')
                do('simulate','--ticks',23)
                do('snapshot','carrying')
                blocked=do('simulate','--ticks',17)
                for preset in ['day','dusk','night']:
                    f=capture('depot-'+preset,'--light',preset,'--route')
                    assert f['worldHash']==blocked['hash']
                assert len({c['maps'] for c in result['captures']})==1
                assert len({c['sha256'] for c in result['captures']})==3
                for layer in ['normals','ao','depth','light']:
                    f=capture('depot-'+layer,'--view',layer,'--route')
                    assert f['design']['view']==layer
                assert len({c['sha256'] for c in result['captures']})==7
                assert len({c['maps'] for c in result['captures']})==1
                f=capture('depot-pose','--pose','--zoom',198,'--light','dusk')
                pt=f['pixels']['7']
                actor=do('inspect','pixel',pt['x'],pt['y'],'--frame',f['frame'])['observation']
                assert actor['pose']['tick']==40 and all(v['contact'] for v in actor['pose']['arms'].values())
                result['pose']=actor['pose']
                for zoom in [75,135]:
                    f=capture('depot-zoom-'+str(zoom),'--zoom',zoom)
                    assert f['lod']==(1 if zoom==75 else 0)
                    location=f['pixels']['197']
                    hit=do('inspect','pixel',location['x'],location['y'],'--frame',f['frame'])
                    assert hit['id']==197 and hit['observation']['model']['levelCount']==2
                assert result['captures'][-2]['triangles']<result['captures'][-1]['triangles']
                meta=do('context','depot.rack')
                result['model']=meta['instance']['model']
                assert any(x['free'] for x in meta['instance']['access'])
                do('fork','B','--point','carrying')
                do('command','clear')
                success=do('simulate','--ticks',97)
                assert success['world']['delivered']==1
                capture('depot-compare','--compare','--branch','A','--navigation','astar','--light','dusk')
                capture('depot-english','--compare','--locale','en','--light','night',w=2560)
                clip('B',119)
            for branch in ['A','B']:
                assert do('replay','--branch',branch)['matchesHead']
            assert do('support','preview','--branch','A')['packet']['inputs'] is None
            minimal=do('support','save','--branch','A')
            assert not minimal['sent'] and 'not included' in do('support','replay',minimal['file'],ok=False)['error']
            report=do('support','save','--branch','A','--inputs')
            data=Path(report['file'])
            assert 'do_not_export_sentinel' not in data.read_text('utf-8')
            parsed=json.loads(data.read_bytes())
            assert do('support','replay',data)['matches']
            # A separate build of the same game at another absolute path must
            # accept the recording without access to the first module cache.
            second = Path(temp)/'other checkout'/sample
            invoke('create',second,'--sample',sample,'--2d' if sample=='orbit' else '--3d')
            def binary(folder):
                return next((folder/'.forge/modules').glob('*/Game.dll')).read_bytes()
            with patch.dict(os.environ, {'SourceRevisionId':'d' * 40}):
                remote=invoke('support','replay',data,project=second)
            assert remote['matches'] and remote['hash']==parsed['hash']
            assert binary(project)==binary(second) and bytes(str(project),'utf-8') not in binary(project)
            assert b'd'*40 not in binary(second)
            assert invoke('support','replay',data,'--session','check'+data.stem,project=ROOT/'samples'/sample)['matches']
            # Deliberately corrupt the expected state in a local test fixture.
            parsed['hash']='bad'
            data.write_text(json.dumps(parsed),encoding='utf-8')
            assert 'mismatch' in do('support','replay',data,ok=False)['error']
            result['diagnostics']=dict(recreated=True,separateBuild=True,sourceMatches=True,containedRequestIds=False,bytes=report['bytes'])
            print(sample, len(result['captures']),result['diagnostics'],result.get('scores'),flush=True)
    (REVIEW/'showcase.json').write_text(json.dumps(record,ensure_ascii=False,indent=2),encoding='utf-8')


if __name__=='__main__':
    main()
