"""Compare reflections, ambient visibility and indirect lighting. Exercise F1, F3 and F4 only on an isolated Win32 desktop."""
import argparse
import ctypes
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

from window_player_test import CLI, check_png, region, wait, windows


def run(work, require, sizes, captures_only):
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
        def still(reflect, ambient=False, indirect=False):
            mode="on" if reflect else "off"
            suffix=("-ambient" if ambient else "")+("-indirect" if indirect else "")
            path=work/f"{h}-capture-{mode}{suffix}.png"
            result=cli("reconstruct","--project",project,"--method","off","--frames",1,
                       "--shading","deferred","--width",w,"--height",h,"--output",path,
                       "--ray-shadows","hard","--reflections",mode,"--ray-ao","on" if ambient else "off",
                       "--ray-gi","on" if indirect else "off")
            check_png(path,w,h)
            assert result["reflectionsRequested"]==reflect and result["reflectorCount"]==1
            assert result["rayShadowsRequested"]=="Hard" and result["tick"]==0
            supported=result["rayShadowsActive"]=="Hard"
            assert result["reflectionsActive"]==(reflect and supported) and (supported or not require)
            assert result["rayAmbientRequested"]==ambient and result["rayAmbientActive"]==(ambient and supported)
            assert result["rayIndirectRequested"]==indirect and result["rayIndirectActive"]==(indirect and supported)
            return supported,region(path,w,(40,715,1850,1040))

        supported,base=still(False)
        other,reflected=still(True)
        active,occluded=still(True,True)
        traced,bounced=still(True,True,True)
        assert supported==other==active==traced
        indirect=sum(abs(x-y)>4 for x,y in zip(occluded,bounced))
        assert (indirect>1000 if supported else occluded==bounced),indirect
        occlusion=sum(abs(x-y)>4 for x,y in zip(reflected,occluded))
        assert (occlusion>1000 if supported else reflected==occluded),occlusion
        difference=sum(abs(x-y)>4 for x,y in zip(base,reflected))
        assert (difference>1000 if supported else base==reflected),difference
        print(size,"capture reflections",supported,"changed channels",difference,flush=True)
        if captures_only:
            continue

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
            assert enabled==supported and (enabled or "Reflections unavailable" in title()),title()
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
            label="RTAO" if supported else "AO fallback"
            send("F3")
            wait(lambda:label in title())
            shaded=shot("ambient")
            assert region(first,w,panel)==region(shaded,w,panel)
            comparison=region(shaded,w,water)
            assert (sum(abs(x-y)>4 for x,y in zip(a,comparison))>1000 if enabled else a==comparison)
            send("F3")
            wait(lambda:label not in title())
            assert region(shot("ambient-restored"),w,water)==a
            send("F3")
            wait(lambda:label in title())
            gi="RTGI" if supported else "GI unavailable"
            send("F1")
            wait(lambda:gi in title())
            bounced=shot("indirect")
            assert region(first,w,panel)==region(bounced,w,panel)
            bounce=region(bounced,w,water)
            assert (sum(abs(x-y)>4 for x,y in zip(comparison,bounce))>1000 if enabled else bounce==comparison)
            send("F1")
            wait(lambda:gi not in title())
            assert region(shot("indirect-restored"),w,water)==comparison
            send("F1")
            wait(lambda:gi in title())
            send("q")
            turned=shot("turn")
            assert region(turned,w,water)!=a
            send("d")
            wait(lambda:" TICK 100 " in title(),timeout=20)
            report=finish()
        direct=report["reconstruction"]
        assert direct["rayIndirectRequested"] and direct["rayIndirectActive"]==supported
        assert direct["rayAmbientRequested"] and direct["rayAmbientActive"]==supported
        assert direct["reflectorCount"]==1 and direct["reflectionsRequested"]
        assert direct["reflectionsActive"]==enabled and report["width"]==w and report["height"]==h
        assert report["commands"]==1 and report["tick"]==100
        assert cli("replay","--project",project,"--session",session)["matchesHead"]
        (work/f"{h}.json").write_text(json.dumps(report,indent=2),encoding="utf-8")
        print(size,report["device"],"reflections",enabled,"changed channels",changed,flush=True)


if __name__=="__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--require-rays",action="store_true")
    parser.add_argument("--captures-only",action="store_true")
    parser.add_argument("--size",choices=["1920x1080","2560x1440"])
    parser.add_argument("--output",type=Path)
    a=parser.parse_args()
    if not __debug__ or (os.name!="nt" and not a.captures_only):
        raise RuntimeError("Enable assertions and use --captures-only outside Windows")
    if not a.captures_only:
        ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    if a.output:
        a.output.mkdir(parents=True,exist_ok=False)
    with tempfile.TemporaryDirectory(prefix="Forge mirrors ") as d:
        run(a.output.resolve() if a.output else Path(d),a.require_rays,
            [a.size] if a.size else ["1920x1080","2560x1440"],a.captures_only)
