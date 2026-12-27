"""Exercise water, material validation and F4 only on an isolated Win32 desktop."""
import argparse
import ctypes
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

from window_player_test import CLI, check_png, region, wait, windows


def run(work, require, sizes):
    def cli(*args, invalid=False):
        result=subprocess.run([*CLI,*map(str,args)], cwd=work, capture_output=True, timeout=120)
        if invalid:
            assert result.returncode and b"materials/reflections.json" in result.stdout+result.stderr
            return
        assert result.returncode==0,(result.stdout[-300:],result.stderr[-300:])
        return json.loads(result.stdout)

    platform=cli("doctor")["platform"]
    project=work/"canal"
    cli("create",project,"--sample","line")
    material=project/"materials"/"reflections.json"
    initial=material.read_bytes()
    for data in [[{"reflectance":.5}],[{"id":74,"reflectance":2}],
                 [{"id":74,"reflectance":.2}]*2, [{"id":74,"reflectance":.6,"rang":12}]]:
        material.write_text(json.dumps(data),encoding="utf-8")
        cli("design","--project",project,invalid=True)
    material.write_bytes(initial)

    for size in sizes:
        os.environ["FORGE_QA_RESOLUTION"]=size
        w,h=map(int,size.split("x"))
        session="water"+str(h)
        folder=project/".forge"/"runner"/platform/session/"screens"
        args=[*CLI,"play","--project",str(project),"--session",session,"--locale","en",
              "--width",str(w),"--height",str(h),"--sound","off","--method","off",
              "--shading","deferred","--reflections","on","--ray-shadows","hard"]
        with windows(args,size) as (send,title,finish):
            def shot(stage):
                prior=set(folder.glob("*.png"))
                send("F12")
                def snapshot():
                    title()
                    for path in set(folder.glob("*.png"))-prior:
                        try:
                            if path.read_bytes().endswith(b"IEND\xaeB`\x82"):
                                return path
                        except PermissionError:
                            continue
                path=wait(snapshot)
                check_png(path,w,h)
                return Path(shutil.copyfile(path,work/f"{h}-{stage}.png"))

            wait(lambda:"/  Forge" in title())
            enabled="RT reflections" in title()
            assert enabled or (not require and "Reflections unavailable" in title()),title()
            first=shot("on")
            send("F4")
            wait(lambda:"reflections" not in title().lower())
            plain=shot("off")
            send("F4")
            wait(lambda:"reflections" in title().lower())
            again=shot("restored")
            water=(120,635,1260,880)
            panel=(1440,118,1885,930)
            a,b,c=(region(path,w,water) for path in (first,plain,again))
            assert a==c and region(first,w,panel)==region(plain,w,panel)
            changed=sum(abs(x-y)>4 for x,y in zip(a,b))
            assert (changed>1000 if enabled else a==b),changed
            send("q")
            turned=shot("turn")
            assert region(turned,w,water)!=a
            send("d")
            wait(lambda:" TICK 100 " in title(),timeout=20)
            report=finish()
        direct=report["reconstruction"]
        assert direct["reflectorCount"]==1 and direct["reflectionsRequested"]
        assert direct["reflectionsActive"]==enabled and report["width"]==w and report["height"]==h
        assert report["commands"]==1 and report["tick"]==100
        assert cli("replay","--project",project,"--session",session)["matchesHead"]
        (work/f"{h}.json").write_text(json.dumps(report,indent=2),encoding="utf-8")
        print(size,report["device"],"reflections",enabled,"changed channels",changed,flush=True)


if __name__=="__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--require-rays",action="store_true")
    parser.add_argument("--size",choices=["1920x1080","2560x1440"])
    parser.add_argument("--output",type=Path)
    a=parser.parse_args()
    if not __debug__ or os.name!="nt":
        raise RuntimeError("Requires Windows and enabled assertions")
    ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    if a.output:
        a.output.mkdir(parents=True,exist_ok=False)
    with tempfile.TemporaryDirectory(prefix="Forge mirrors ") as d:
        run(a.output.resolve() if a.output else Path(d),a.require_rays,
            [a.size] if a.size else ["1920x1080","2560x1440"])
