"""Render the standalone panel without game code and compare it with real Depot sessions."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
from PIL import Image, ImageChops

ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT/'out/cli/forge.exe'
SIZES = [(1920,1080),(2560,1440)]


def call(root, *args, fail=None):
    task = subprocess.run([CLI,*map(str,args),'--project',root], cwd=ROOT, timeout=90,
                          capture_output=True, creationflags=getattr(subprocess,'CREATE_NO_WINDOW',0))
    data = json.loads(task.stdout)
    if fail:
        assert task.returncode and fail in data['error'],data
    elif task.returncode:
        raise AssertionError((args,data))
    return data


def closeup(frame, origin):
    with Image.open(frame['png']) as image:
        w,h = image.size
        assert (w,h) == (frame['width'],frame['height']) and (w,h) in SIZES
        x,y = origin
        return image.crop((x,y,x+round(344*w/1440),y+round(619*h/810))).convert('RGB')


def compare(project, isolated, folder):
    checked = {}
    for locale in ('ru','en'):
        def game(*args):
            return call(project,*args,'--session',locale,'--locale',locale)
        for state,focus in [('idle','dispatch'),('blocked','clear'),('carrying','block'),('delivered','dispatch')]:
            if state=='blocked':
                game('command','dispatch')
                game('simulate','--ticks',40)
            elif state=='carrying':
                game('command','clear')
                game('simulate','--ticks',6)
            elif state=='delivered':
                assert game('simulate','--ticks',50)['world']['delivered']==1
            for w,h in SIZES:
                os.environ.update(FORGE_QA_RESOLUTION=f'{w}x{h}')
                tag=f'{locale}-{state}-{w}'
                flags=['--width',w,'--height',h,'--focus',focus]
                single=call(isolated,'ui-preview','--locale',locale,'--state',state,*flags,
                            '--output',folder/(tag+'.png'))
                live=game('capture','--ui',*flags)
                assert single['state']==state and single['locale']==locale
                assert single['order']==(['dispatch'] if state in ('idle','delivered') else [])+['clear','block']
                assert not (isolated/'.forge').exists() and not (isolated/'bin').exists()
                pos=single['origin']
                left,top=round(1078*w/1440),round(85*h/810)
                shutil.copyfile(live['png'],folder/(tag+'-game.png'))
                actual=closeup(live,(left,top))
                preview=closeup(single,(pos['x'],pos['y']))
                delta=ImageChops.difference(actual,preview)
                assert delta.getbbox() is None,(tag,delta.getbbox())
                buttons=[e for e in single['elements'] if e.get('action')]
                assert len(buttons)==3
                for element in buttons:
                    label=element['text'] if element['enabled'] else 'disabled.'+element['action']
                    hit=next(b for b in live['ui'] if b['name']==label)
                    bounds=element['bounds']
                    assert hit['x']-left==bounds['x']-pos['x'] and hit['y']-top==bounds['y']-pos['y']
                    assert (hit['width'],hit['height'])==(bounds['width'],bounds['height'])
                checked[tag]=dict(pixels=actual.width*actual.height,device=live['device'],tick=live['tick'],
                                  hash=live['worldHash'],buttons=len(buttons))
    return checked


def faults(isolated):
    def edit(file,mutate,reason):
        path=isolated/file
        before=path.read_bytes()
        data=json.loads(before)
        mutate(data)
        path.write_text(json.dumps(data),encoding='utf-8')
        try:
            call(isolated,'ui-preview','--state','../escape' if file.startswith('fixtures/') else 'blocked',fail=reason)
        finally:
            path.write_bytes(before)
    edit('ui/order.json',lambda d:d.update(focus=['clear','clear','block']),'focus')
    edit('ui/panel.json',lambda d:d['root'].update(gap=40),'overflow')
    edit('ui/panel.json',lambda d:d['root']['children'][1].update(text='$missing'),'binding')
    edit('localization/ru.json',lambda d:d.update(goal='Длинная строка '*45),'text overflow')
    edit('fixtures/order.json',lambda d:d['states'].update({'../escape':d['states']['blocked']}),'Expected letters')
    call(isolated,'ui-preview','--state','blocked','--focus','dispatch',fail='focus')


def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output',type=Path,required=True)
    args=parser.parse_args()
    if not __debug__:
        raise RuntimeError('Assertions required')
    os.environ.update(FORGE_QA_SILENT='1',FORGE_QA_RESOLUTION='1920x1080')
    folder=args.output.resolve()
    folder.mkdir(parents=True,exist_ok=False)
    with tempfile.TemporaryDirectory(dir=folder) as temp:
        temp=Path(temp)
        project,isolated=temp/'Depot',temp/'Card'
        call(project,'create',project,'--3d')
        for area in ('localization','ui','fixtures','materials'):
            shutil.copytree(project/area,isolated/area)
        faults(isolated)
        checked=compare(project,isolated,folder)
    (folder/'report.json').write_text(json.dumps(checked,indent=2),encoding='utf-8')
    template=Path(__file__).with_name('ui_panel_review.html').read_text(encoding='utf-8')
    data=json.dumps(checked).replace('<','\\u003c')
    (folder/'index.html').write_text(template.replace('/*REPORT*/{}',data),encoding='utf-8')
    print(len(checked),'identical panels,',sum(v['pixels'] for v in checked.values()),'pixels,',
          sum(v['buttons'] for v in checked.values()),'button bounds, six negative checks')


if __name__=='__main__':
    main()
