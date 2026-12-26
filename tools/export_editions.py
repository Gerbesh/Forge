"""Export tested local player editions as portable ZIPs. No external publication."""
import argparse
import hashlib
import json
from pathlib import Path
import tempfile
import zipfile

import channel as ch
from editions import verify_package
import distribution_notices


def export(report):
    data=ch.read(report)
    root=ch.safe_folder(ch.CHANNELS/ch.token(data['channel']))
    version=data['version']
    ch.require(ch.VERSION.fullmatch(version) and data['rollbackVerified'], 'Expected a successful local rehearsal')
    target=ch.ROOT/'out'/('Editions-'+version)
    ch.require(not target.exists(), 'Export already exists')
    summary={}
    with tempfile.TemporaryDirectory(dir=ch.ROOT/'.work',prefix='Edition ZIP ') as work:
        staging=Path(work)/'export'
        staging.mkdir()
        for kind in ['Demo','Full','Playtest','aurora']:
            package=verify_package(root,data,kind)
            archive=staging/f'Forge-{version}-{kind}.zip'
            source=root/'packages'/kind
            for mount in package["players"]:
                distribution_notices.verify_package(source/'players'/mount, "ForgePlayer.exe")
            files=ch.files(source)
            with zipfile.ZipFile(archive,'x',zipfile.ZIP_DEFLATED,compresslevel=2) as z:
                for name in files:
                    z.write(source/name,kind+'/'+name)
            with zipfile.ZipFile(archive) as z:
                ch.require(z.namelist()==[kind+'/'+name for name in files],'Unexpected ZIP contents')
                for name in files:
                    with z.open(kind+'/'+name) as stream:
                        ch.require(hashlib.file_digest(stream,'sha256').hexdigest()==ch.digest(source/name),'ZIP mismatch')
            verify_package(root,data,kind)
            summary[archive.name]=dict(bytes=archive.stat().st_size,sha256=ch.digest(archive),files=len(files))
        (staging/'SHA256SUMS.txt').write_text(''.join(f"{r['sha256']}  {name}\n" for name,r in summary.items()),encoding='ascii')
        staging.rename(target)
    return dict(directory=str(target),packages=summary)


if __name__=='__main__':
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument('report',type=Path)
    print(json.dumps(export(parser.parse_args().report),indent=2))
