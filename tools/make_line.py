"""Bake the 64 districts of Line 8 as fixed-size, individually verifiable pages."""
from hashlib import sha256
from pathlib import Path
import struct

PATH=Path(__file__).resolve().parents[1]/'samples/line/worlds/coast.fpg'


def bake():
    # 8 lots, 24 walkers, 12 promenade trees and 4 boat/awning variants per district.
    pages=[sha256(f'Line 8/{i}/block/{j}'.encode('ascii')).digest() for i in range(64) for j in range(6)]
    blocks=[b''.join(pages[i:i+6]) for i in range(0,len(pages),6)]
    return (struct.pack('<8sII',b'FORGEP01',len(blocks),len(blocks[0]))+
            b''.join(sha256(b).digest() for b in blocks)+b''.join(blocks))


if __name__=='__main__':
    PATH.parent.mkdir(exist_ok=True,parents=True)
    PATH.write_bytes(bake())
    print(PATH, PATH.stat().st_size)
