"""Inspect pinned game logic without dispatching gameplay inputs on a private Windows desktop."""
import argparse
from contextlib import ExitStack
import ctypes as c
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import zipfile

from PIL import Image, ImageChops

from isolated_player import Desktop, require
from ui_panel_test import ROOT, CLI, SIZES, call


def play(project,width,height,output,packaged=False):
    cli=project/'forge.exe' if packaged else CLI
    flags=['--project',project,'--session',f'source-{width}']
    locale='ru' if width==1920 else 'en'
    with ExitStack() as stack:
        desk=Desktop(stack,f'{width}x{height}')
        with desk.process([cli,'run',*flags,'--locale',locale]) as (player,log):
            window=None
            try:
                for _ in range(300):
                    if desk.finished(player,100):
                        raise RuntimeError(desk.result(player,log))
                    window=desk.window(player)
                    if window: break
                assert window and desk.size(window)==(width,height)

                def send(msg,key,data):
                    assert desk.window(player)==window
                    require(desk.post(window,msg,key,data))

                def key(vk):
                    send(0x100,vk,1)
                    send(0x101,vk,0xc0000001)

                def click(x,y):
                    send(0x201,1,x+(y<<16))
                    send(0x202,0,x+(y<<16))

                def live(*args):
                    with desk.process([cli,*args,'--live',*flags]) as (client,stdout):
                        if not desk.finished(client,60000): raise TimeoutError('Live source request')
                        return json.loads(desk.result(client,stdout))

                def frame():
                    f=live('capture','--ui')
                    assert (f['width'],f['height'])==(width,height)
                    return f

                def check(label,entity=7):
                    f=frame()
                    view=f['sourceView']
                    page=live('context',str(entity),'--code',str(view['number']))
                    for name in ('location','workspace','version','digest','id','key','active'):
                        assert view[name]==page[name],(name,view,page)
                    assert page['tick']==f['tick'] and page['branch']==f['branch'] and page['contract']==f['contract']
                    assert page['location']['status']==('archived' if packaged else 'located')
                    png=Path(f['png'])
                    annotated=png.with_name('source.png')
                    with Image.open(annotated) as a, Image.open(png) as b:
                        assert a.size==b.size==(width,height)
                        assert ImageChops.difference(a.convert('RGB'),b.convert('RGB')).getbbox()
                    assert 'lines' not in view
                    if output: shutil.copyfile(annotated,output/f'{label}-{width}.png')
                    return f,page

                initial=frame()
                assert initial['sourceView'] is None
                button=next(b for b in initial['ui'] if b['name'].endswith('F8'))
                click(button['x']+8,button['y']+8)
                send(0x100,0x77,0x40000001)  # ignore F8 auto-repeat
                first,order=check('order')
                assert order['active']=='code/World.cs#Command'
                key(ord('D'))
                key(32)
                key(0x76)
                key(9)
                second=frame()
                assert second['sourceView']['number']==2
                assert second['worldHash']==initial['worldHash'] and second['sketch'] is None
                click(width*135//1440,height*181//810)
                key(0x22)
                assert frame()['sourceView']['firstLine']>first['sourceView']['firstLine']
                key(0x24)
                assert frame()['sourceView']==first['sourceView']
                key(27)
                key(0x75)
                crate=initial['pixels']['18']
                click(crate['x'],crate['y'])
                assert frame()['highlight']['id']==18
                key(0x77)
                selected,box=check('box',18)
                assert box['key']=='depot.crate' and box['location']['symbol']=='Plan'
                assert selected['worldHash']==first['worldHash']
                key(27)
                assert frame()['highlight']['id']==18
                key(27)
                live('command','dispatch')
                state=live('simulate','--ticks','40')
                assert state['world']['blockedBy']==18
                key(0x77)
                blocked,plan=check('blocked')
                assert plan['active']=='code/SimulationNavigation.cs#Plan'
                assert blocked['worldHash']==state['hash']
                key(27)
                key(0x25)  # historical world
                key(0x77)
                past,previous=check('past')
                assert past['tick']==20 and previous['tick']==20
                key(27)
                key(0x27)
                if not packaged:
                    path=project/plan['location']['path']
                    original=path.read_bytes()
                    try:
                        edit=original.replace(b'Too many waypoints.',b'Too many waypoints for a route.')
                        assert edit!=original
                        path.write_bytes(b'// edited in a different process\n'+edit)
                        key(0x77)
                        warning,old=check('modified')
                        assert old=={**plan,'workspace':'modified'}
                        assert warning['worldHash']==blocked['worldHash']
                        live('reload','--locale',locale)
                        assert frame()['sourceView'] is None
                        key(0x77)
                        updated,new=check('updated')
                        assert new['workspace']=='current'
                        assert new['location']['line']==plan['location']['line']+1
                        assert new['digest']!=old['digest'] and updated['worldHash']==state['hash']
                        assert updated['contract']!=blocked['contract']
                        live('reload','--undo')
                        key(0x77)
                        restored,undo=check('undo')
                        assert undo==old and restored['worldHash']==blocked['worldHash']
                    finally:
                        path.write_bytes(original)
                live('command','clear')
                assert frame()['sourceView'] is None
                assert live('simulate','--ticks','100')['world']['delivered']==1
                print(width,height,locale,'code navigation, history, CLI and resumption passed',flush=True)
            finally:
                if window and not desk.finished(player,0):
                    desk.send(player,window)
                    assert desk.finished(player,10000)
                    desk.result(player,log)


def kit(archive,root,output):
    # This test runs the Windows binaries from our local tools/bundle.py output.
    # Work in a fresh extraction. Never write into a developer's Studio profile.
    with zipfile.ZipFile(archive) as z:
        prefix=archive.stem+'/Studio/'
        members=[p for p in z.namelist() if p.startswith(prefix)]
        assert members and all(not Path(p).anchor and '..' not in Path(p).parts for p in members)
        assert all(p.startswith(prefix) for p in z.namelist() if p.lower().endswith('.cs'))
        z.extractall(root,members)
    project=root/prefix
    os.environ.update(PATH=str(Path(os.environ['SYSTEMROOT'])/'System32'),DOTNET_ROOT=str(root/'missing'),
                      DOTNET_MULTILEVEL_LOOKUP='0')
    for sample,folder,actor in [('depot','.',7),('line','line',71),('cleanup','cleanup',31),('orbit','orbit',41)]:
        raw=subprocess.check_output([project/'forge.exe','context',str(actor),'--code','1',
            '--session','comparison','--branch','A','--project',project/folder],
            cwd=root,timeout=60,creationflags=subprocess.CREATE_NO_WINDOW)
        page=json.loads(raw)
        assert page['declarations']
        module=hashlib.sha256((project/folder/'Game.dll').read_bytes()).hexdigest().upper()
        for link in page['declarations']:
            assert link['status']=='archived'
            path=Path(link['path'])
            assert path.parts[0]=='code' and '..' not in path.parts
            text=(ROOT/'samples'/sample/path).read_bytes()
            assert (project/folder/'authoring/sources'/module/path).read_bytes()==text
            lines=text.decode('utf-8-sig').splitlines()
            assert link['symbol'] in lines[link['line']-1]
        print(sample,len(page['declarations']),'packaged source links verified',flush=True)
    for w,h in SIZES:
        play(project,w,h,output,packaged=True)


if __name__=='__main__':
    if not __debug__: raise RuntimeError('Assertions required')
    arg=argparse.ArgumentParser()
    arg.add_argument('--output',type=Path)
    arg.add_argument('--archive',type=Path,help='Run the trusted local ZIP built from this checkout')
    opt=arg.parse_args()
    if opt.output: opt.output.mkdir(parents=True,exist_ok=False)
    c.windll.user32.SetProcessDpiAwarenessContext(c.c_void_p(-4))
    (ROOT/'.work').mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT/'.work') as d:
        if opt.archive:
            kit(opt.archive,Path(d),opt.output)
        else:
            for w,h in SIZES:
                p=Path(d)/f'Depot{w}'
                call(p,'create',p,'--3d')
                play(p,w,h,opt.output)
