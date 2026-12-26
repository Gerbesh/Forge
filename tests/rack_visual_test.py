"""Optional same-machine parity test for an unmodified seed-rack, never an art approval."""
import argparse
import json
from pathlib import Path
import shutil
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0,str(ROOT/'tools'))
import rack_studio as studio
from assets import check


def compare(review):
    import brotli
    import numpy as np
    from PIL import Image

    report = studio.verify(review)
    evidence = report['evidence']
    rows = []
    (ROOT/'.work').mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT/'.work') as folder:
        # Run only the locally built template. Copy the four data files, never load
        # plugins or an executable from the reviewed directory.
        reference, candidate = [Path(folder)/name for name in ('stock','blender')]
        for project in reference,candidate:
            studio.invoke('create',project,'--3d')
            if project==candidate:
                for name in studio.asset_review.FILES:
                    shutil.copyfile(review/'package'/name,project/name)
            studio.invoke('command','dispatch',project=project)
            blocked = studio.invoke('simulate','--ticks',40,project=project)
            check(blocked['hash']==evidence['worldHash'],'different simulation')

        for shot in evidence['shots']:
            w,h = shot['width'],shot['height']
            def render(root):
                frame = studio.invoke('capture','--light',shot['light'],'--zoom',shot['zoom'],'--angle',shot['angle'],
                                      '--width',w,'--height',h,project=root,size=f'{w}x{h}')
                check(frame['device']==shot['device'] and frame['worldHash']==blocked['hash'] and
                      frame['triangles']==shot['triangles'], 'different scene or GPU')
                png = Path(frame['png'])
                compressed = png.with_name('maps.br')
                if root==candidate:
                    check(studio.digest(png)==shot['sha256'] and studio.digest(compressed)==shot['maps'],
                          'could not reproduce the archived frame on this machine')
                data = brotli.decompress(compressed.read_bytes())
                check(len(data)==8*w*h, 'incorrect map size')
                with Image.open(png) as bitmap:
                    check(bitmap.size==(w,h), 'incorrect screenshot size')
                    rgb = np.asarray(bitmap.convert('RGB'),dtype=np.int16)
                return (rgb,np.frombuffer(data,dtype='<u4',count=w*h),
                        np.frombuffer(data,dtype='<f4',offset=4*w*h))
            rgb0,id0,z0 = render(reference)
            rgb1,id1,z1 = render(candidate)
            delta = np.abs(rgb0-rgb1)
            rows.append(dict(file=shot['file'],pixels=w*h,id_changes=int(np.count_nonzero(id0!=id1)),
                             peak_channel=int(delta.max()),mean_channel=float(delta.mean()),
                             peak_depth=float(np.max(np.abs(z0-z1)))))
    for row in rows:
        check(row['id_changes']==0 and row['peak_channel']<=2 and row['peak_depth']<=1e-6,
              'unexpected visual delta: '+str(row))
    return dict(review=report['fingerprint'],pixels=sum(row['pixels'] for row in rows),frames=rows)


if __name__=='__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--review',type=Path,default=ROOT/'out/rack-studio')
    print(json.dumps(compare(parser.parse_args().review),indent=2,allow_nan=False))
