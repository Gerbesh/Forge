"""Drive the order card through a real window on a private Windows desktop."""
import argparse
import ctypes as c
import shutil
import subprocess
import sys
from PIL import Image, ImageChops
from contextlib import ExitStack
from pathlib import Path
import tempfile
import time
import json

from isolated_player import Desktop, require
from ui_panel_test import ROOT, CLI, SIZES, call


def play(project,width,height,output_dir=None):
    name=f'input-{width}'
    flags=['--project',project,'--session',name]
    with ExitStack() as cleanup:
        desk=Desktop(cleanup,f'{width}x{height}')
        with desk.process([CLI,'run',*flags]) as (player,output):
            window=None
            try:
                for _ in range(300):
                    if desk.finished(player,100):
                        raise RuntimeError(desk.result(player,output))
                    window=desk.window(player)
                    if window:
                        break
                assert window and desk.size(window)==(width,height)
                def send(message,code,data):
                    assert desk.window(player)==window
                    require(desk.post(window,message,code,data))

                def key(vk):
                    send(0x100,vk,1)
                    send(0x101,vk,0xc0000001)

                def mouse(x,y):
                    send(0x201,1,x+(y<<16))
                    send(0x202,0,x+(y<<16))

                def world(**fields):
                    return desk.inspect(CLI,flags,fields,'A')

                def capture(*extra):
                    with desk.process([CLI,'capture','--ui','--live',*flags,*extra]) as (client,log):
                        if not desk.finished(client,30000):
                            raise TimeoutError('Live frame timed out')
                        frame=json.loads(desk.result(client,log))
                    assert (frame['width'],frame['height'])==(width,height)
                    return frame

                def card():
                    frame=capture()
                    return sorted([b for b in frame['ui'] if b['x']>width*.75
                                   and height*.5<b['y']<height*.9],key=lambda b:b['y'])

                buttons=card()
                assert len(buttons)==3,buttons
                first,second,third=buttons
                x,y=first['x'],first['y']
                a,b=second['x'],second['y']
                def drag(x1,y1,x2,y2):
                    send(0x201,1,x1+(y1<<16))
                    send(0x200,1,x2+(y2<<16))
                    send(0x202,0,x2+(y2<<16))

                def verify_area(frame):
                    assert frame['worldHash']==initial['worldHash'] and frame['tick']==0
                    area=frame['highlight']
                    box=area['bounds']
                    selection=call(project,'inspect','region',box['x'],box['y'],box['width'],box['height'],
                                   '--session',name,'--frame',frame['frame'])['selection']
                    for field in ('totalObjects','totalControls','objectPixels','uiPixels'):
                        assert area[field]==selection[field],field
                    hits=selection['objects']+selection['controls']
                    assert any(h['point']==area['point'] and h.get('id')==area['id']
                               and h.get('index')==area['control'] for h in hits)
                    png=Path(frame['png'])
                    annotated=png.with_name('selection.png')
                    with Image.open(annotated) as preview, Image.open(png) as plain:
                        assert preview.size==plain.size==(width,height)
                        assert ImageChops.difference(preview.convert('RGB'),plain.convert('RGB')).getbbox()
                    if output_dir and area['id']:
                        shutil.copyfile(annotated,output_dir/f'region-{width}.png')
                        target=output_dir/f'frame-{width}'
                        shutil.copytree(png.parent,target)
                        subprocess.run([sys.executable,'-B',ROOT/'tools/frame_inspector.py',target,
                                        '--output',output_dir/f'live-{width}.html'],check=True)
                    return hits

                initial=capture()
                assert initial.get('highlight') is None
                key(0x75)  # F6, then a repeat from a held key
                send(0x100,0x75,0x40000001)
                send(0x101,0x75,0xc0000001)
                drag(x+first['width']-1,y+first['height']-1,x,y)
                button=capture()
                assert verify_area(button)[0]['name']==first['name']
                assert button['highlight']['uiPixels']==first['width']*first['height']
                key(13)  # Inspecting a UI control must not press it.
                key(ord('D'))
                key(32)
                mouse(x,y)
                assert verify_area(capture())[0]['point']==dict(x=x,y=y,count=1)
                p=initial['pixels']['18']
                u,v=p['x'],p['y']
                radius=width//16
                drag(u+radius,v+radius,u-radius,v-radius)
                key(9)
                frame=capture('--layers','all')
                hits=verify_area(frame)
                assert frame['highlight']['id']==hits[1]['id']
                for _ in range((next(i for i,t in enumerate(hits) if t.get('id')==18)-1)%len(hits)):
                    key(9)
                key(13)
                chosen=capture()
                assert chosen['highlight'] is None and chosen['selected']==18
                assert chosen['worldHash']==initial['worldHash']
                key(0x75)
                send(0x201,1,u+(v<<16))
                key(27)
                send(0x202,0,x+(y<<16))
                assert capture()['highlight'] is None
                key(27)  # Return to the courier before submitting the order.
                print(width,height,'live region and archive agree; overlay did not mutate the world',flush=True)
                mouse(x+first['width'],y)
                mouse(x,y+first['height'])
                time.sleep(.2)
                world(state='Idle',tick=0)
                mouse(x,y)
                blocked=world(state='Blocked',blockedBy=18,delivered=0)
                assert card()[0]['name']=='disabled.dispatch'
                key(9)   # Skip dispatch, which cannot currently run.
                key(40)  # Down to block
                key(38)  # Up to clear
                key(13)
                send(0x100,13,0x40000001)  # a held Enter must not restart or submit another action
                send(0x101,13,0xc0000001)
                done=world(state='Delivered',delivered=1)
                # Recreate the obstacle and use the lower edge of the button on the next order.
                key(ord('B'))
                key(9)
                key(13)
                world(state='Blocked',delivered=1)
                x2=a+second['width']-1
                y2=b+second['height']-1
                mouse(x2,y2)
                # The return trip and the next delivery each take several seconds at 1x.
                world(state='Walking',carrying=True,blockedBy=None,delivered=1)
                finish=world(state='Delivered',delivered=2)
                assert desk.size(window)==(width,height)
                print(width,height,'mouse half-open bounds and keyboard focus',
                      [v['tick'] for v in (blocked,done,finish)],flush=True)
            finally:
                if window and not desk.finished(player,0):
                    desk.send(player,window)


if __name__=='__main__':
    if not __debug__:
        raise RuntimeError('Assertions required')
    parser=argparse.ArgumentParser()
    parser.add_argument('--output',type=Path)
    options=parser.parse_args()
    if options.output:
        options.output.mkdir(parents=True,exist_ok=False)
    c.windll.user32.SetProcessDpiAwarenessContext(c.c_void_p(-4))
    (ROOT/'.work').mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT/'.work') as path:
        root=Path(path)/'Depot'
        call(root,'create',root,'--3d')
        for size in SIZES:
            play(root,*size,options.output)
