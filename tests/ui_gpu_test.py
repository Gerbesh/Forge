"""Read back exact coverage, stacking, strokes and a non-aligned row across the UI C ABI."""
import argparse
import ctypes as c
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[1]
NAME = {'win32':'forge_renderer.dll','linux':'libforge_renderer.so','darwin':'libforge_renderer.dylib'}
gpu = c.CDLL(str(ROOT/'native/renderer/target/release'/NAME[sys.platform]))
u32 = c.c_uint32
gpu.forge_renderer_error.restype = gpu.forge_renderer_info.restype = c.c_char_p
gpu.forge_renderer_prepare.argtypes = [c.c_void_p,u32,c.c_void_p,u32,c.POINTER(u32)]
gpu.forge_render_ui.argtypes = [u32,u32,c.POINTER(c.c_float),u32,c.c_void_p,u32,u32,c.c_void_p]
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument('--size',choices=['107x67','1920x1080','2560x1440'],default='107x67')
size = parser.parse_args().size if __name__ == '__main__' else '107x67'
w, h = map(int,size.split('x'))
clip = [0,0,w,h]
mask = bytes([0,64,128,255,255,128,64,0])
pixels = (c.c_uint8*(w*h*4+1))()
pixels[-1] = 23


def draw(items, ok=True):
    data = (c.c_float*(20*len(items)))(*sum(items, []))
    code = gpu.forge_render_ui(w,h,data,len(items),mask,4,2,pixels)
    if (code==0) != ok or pixels[-1]!=23:
        raise AssertionError((code,gpu.forge_renderer_error(),pixels[-1]))


def expect(x,y,bgra):
    index = (x+y*w)*4
    got = pixels[index:index+4]
    if max(abs(a-b) for a,b in zip(got,bgra))>1:
        raise AssertionError((x,y,got,bgra))


def test():
    created = u32()
    if gpu.forge_renderer_prepare(None,0,None,0,c.byref(created))!=0:
        raise RuntimeError(gpu.forge_renderer_error())
    blank = [0]*4
    red = [0,0,70,50]+clip+[1,0,0,1]+blank+[0,12,0,0]
    blue = [0,0,80,40]+[35,0,78,40]+[0,0,1,.5]+blank*2
    glyph = [91,41,4,2]+clip+[1,1,1,1]+[0,0,4,2]+[1,0,0,0]
    line = [40,51,67,16]+clip+[1,1,0,1]+[45,58.5,102,58.5]+[2,0,3,0]
    ring = [80,5,26,26]+clip+[0,1,0,1]+blank+[0,13,3,0]
    draw([red,blue,glyph,line,ring])
    expect(0,0,blank)
    expect(34,20,[0,0,255,255])
    expect(35,20,[128,0,127,255])
    expect(76,20,[128,0,0,128])
    expect(78,20,blank)
    expect(93,18,blank)
    expect(93,6,[0,255,0,255])
    expect(62,58,[0,255,255,255])
    expect(62,61,blank)
    for y in range(2):
        for x in range(4):
            expect(91+x,41+y,[mask[y*4+x]]*4)
    # The last instance must be validated and rasterized with the same stride.
    corner = [w-6,h-6,6,6]+clip+[1,0,1,1]+blank*2
    draw([red,blue,corner])
    expect(w-3,h-3,[255,0,255,255])
    draw([red,blue,corner[:-1]+[1]],False)
    draw([glyph[:-6]+[5,2,1,0,0,0]],False)
    draw([[float('nan')]+red[1:]],False)
    draw([line])
    expect(35,20,blank)
    expect(62,58,[0,255,255,255])
    print(gpu.forge_renderer_info().decode(), f'{w}x{h}', 'UI coverage, clipping, alpha, row alignment and recovery passed')


if __name__ == '__main__':
    try:
        test()
    finally:
        gpu.forge_renderer_shutdown()
