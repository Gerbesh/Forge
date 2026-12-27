"""Drive the DX12/Vulkan Runner window on a private Win32 desktop, never the active desktop."""
import argparse
import ctypes
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile

from window_player_test import CLI, check_png, region, wait, windows


def exercise_loading(args,size,height):
    # These are separate sessions. Exercise input before completion and teardown
    # without waiting for the module to reach its first frame.
    for action in ("resize","close","presets"):
        launch=list(args)
        launch[launch.index("--session")+1]=action+str(height)
        with windows(launch,size) as (send,title,finish):
            wait(lambda:"/  Forge" in title())
            starting=title()
            if action=="resize":
                new=(2560,1440) if height==1080 else (1920,1080)
                send(("size",*new))
                send("F7")
                wait(lambda:"DLSS Quality" in title())
            elif action=="presets":
                wait(lambda:"/   DLAA " in title())
                send("F7")
                wait(lambda:"loading DLSS" in title() or "DLSS Quality" in title())
                send("F7")
                send("F7")
                wait(lambda:"DLSS Performance" in title())
                send("F7")
                send("F7")
                wait(lambda:"/   DLAA " in title())
            report=finish()
        direct=report["reconstruction"]
        print(action,starting,report["frames"],direct["preparingFrames"],flush=True)
        assert not direct["fallback"] and direct["backgroundDlss"]
        if action=="resize":
            assert (report["width"],report["height"])==new
            assert direct["applied"]>0 and direct["preset"]=="Quality"
            assert direct["sourceWidth"]<direct["viewportWidth"] and not direct["preparingDlss"]
        elif action=="presets":
            assert direct["applied"]>=3 and direct["preset"]=="Native"
            assert direct["sourceWidth"]==direct["viewportWidth"] and not direct["preparingDlss"]
            # Rapid F7 events may arrive together in the same SDL poll.
            assert direct["preparingFrames"]>=2
        elif direct["preparingDlss"]:
            assert direct["actual"]=="Taa" and direct["applied"]==0


def exercise(work, size, method, module, app_id, resize, reflex, unavailable, generation, rays, background, render_ahead, budget, require_reduction, require_increase):
    os.environ["FORGE_QA_RESOLUTION"]=size
    width, height = map(int, size.split("x"))
    project = work / "depot"
    def cli(*args):
        return json.loads(subprocess.check_output([*CLI, *map(str,args)], cwd=work, timeout=120))
    if not project.exists():
        cli("create",project,"--sample","depot")
    session="direct"+str(height)
    options=["--project",str(project),"--session",session]
    images=project/".forge"/"runner"/cli("doctor")["platform"]/session/"screens"
    args=[*CLI,"play",*options,"--width",str(width),"--height",str(height),"--sound","off",
          "--method",method,"--locale","en","--slow-frames","256"]
    if budget is not None:
        args.extend(["--gpu-budget-ms",str(budget)])
    if render_ahead:
        args.extend(["--render-ahead",render_ahead])
    if background:
        args.extend(["--background-dlss","on"])
    if rays:
        args.extend(["--ray-shadows",rays])
    if module:
        args.extend(["--module",str(module.resolve())])
    if app_id:
        args.extend(["--app-id",app_id])
    if generation:
        args.extend(["--frame-generation","on"])
    if reflex or unavailable:
        args.extend(["--vsync","off","--reflex","on","--reflex-limit","120"])
        if reflex:
            args.extend(["--reflex-module", str(reflex.resolve())])
    if background and method=="dlaa" and resize and module:
        exercise_loading(args,size,height)
    def box(*coords):
        return tuple(round(v*width/1920) for v in coords)
    # region() takes reference coordinates, send() takes physical pixels.
    panel=(1440,118,1885,930)
    viewport=(100,160,1380,900)
    entity=(1468,320,1862,370)
    with windows(args,size) as (send,title,finish):
        def at(tick):
            wait(lambda: f" {tick}   /  Forge" in title())
        def shot(name,w=width,h=height):
            prior=set(images.glob("*.png"))
            send("F12")
            def complete():
                title()
                for path in set(images.glob("*.png"))-prior:
                    try:
                        if path.read_bytes().endswith(b"IEND\xaeB`\x82"):
                            return path
                    except PermissionError:
                        continue
            path=wait(complete)
            check_png(path,w,h)
            return Path(shutil.copyfile(path,work/f"{height}-{name}.png"))
        def pick(x,y):
            old=re.search(r"\[#(\d+)\]",title())
            send(box(x,y))
            wait(lambda:(m:=re.search(r"\[#(\d+)\]",title())) and (not old or int(m[1])>int(old[1])))
        at(0)
        if background and module:
            # Even a paused window must wake up and present the ready feature.
            wait(lambda:"/   DLAA " in title() or "/   DLSS " in title())
        if reflex and not unavailable:
            wait(lambda:"Reflex On" in title())
        print(size,title(),flush=True)
        if module:
            assert "fallback" not in title(),title()
        if unavailable:
            assert "Reflex unavailable" in title(),title()
        elif reflex:
            assert "Reflex On" in title(),title()
            def switch_latency():
                send("F8")
                wait(lambda:"Reflex Off" in title())
                send("F8")
                wait(lambda:"Reflex On" in title())
            switch_latency()
        first=shot("start")
        if generation=="on":
            assert "FG 0 " in title(),title()
        elif generation=="unavailable":
            assert "FG unavailable" in title(),title()
        send("q")
        turned=shot("turned")
        assert region(first,width,panel)==region(turned,width,panel)
        assert region(first,width,viewport)!=region(turned,width,viewport)
        send("d")
        at(40)
        blocked=shot("blocked")
        pick(100,160)
        pick(717,513)
        crate=shot("crate")
        assert region(blocked,width,entity)!=region(crate,width,entity),"Missed crate"
        pick(653,477)
        courier=shot("courier")
        assert region(blocked,width,entity)==region(courier,width,entity),"Missed courier"
        if module:
            send("F6")
            wait(lambda:"/   TAA   /" in title())
            send("F6")
            wait(lambda:"/   Off   /" in title())
            send("F6")
            wait(lambda:"/   TAA" not in title() and "/   Off" not in title())
            send("F7")
            wait(lambda:("Quality" if method=="dlaa" else "Balanced") in title())
            changed=shot("quality")
            assert region(changed,width,panel)==region(courier,width,panel)
            pick(717,513)
            pick(653,477)
        send((round(width*1250/1440),round(height*605/810)))
        at(96)
        delivered=shot("delivered")
        if generation=="on":
            count=re.search(r"FG (\d+)",title())
            assert count and int(count[1])>0,title()
        if resize:
            nw,nh=(2560,1440) if height==1080 else (1920,1080)
            send(("size",nw,nh))
            shot("resized",nw,nh)
            if background and module:
                wait(lambda:"/   DLSS " in title())
            send(("size",width,height))
            restored=shot("restored")
            if background and module:
                wait(lambda:"/   DLSS " in title())
            assert region(delivered,width,panel)==region(restored,width,panel)
            if generation=="on":
                # A resize invalidates the pair. Settling, taking screenshots,
                # and the static HUD must never replay an old intermediate.
                assert re.search(r"FG (\d+)",title())[1]==count[1],title()
        if reflex and not unavailable:
            # Close as soon as the paused title reports On. No screenshot or
            # gameplay event should be necessary to apply the driver's mode.
            switch_latency()
        report=finish()
    (work/f"{height}.json").write_text(json.dumps(report,indent=2),encoding="utf-8")
    direct=report["reconstruction"]
    if rays:
        assert direct["rayShadowsActive"].lower()==rays,direct
    assert direct["renderAhead"]==(render_ahead or "auto")
    assert 0<=direct["queueWaits"]<=report["frames"] and direct["queueEvents"]>=0
    queue=report["timeline"]["phasesMs"]["QueueWait"]
    limited=direct["queueLimitedFrames"]
    assert 0<=limited<=report["frames"] and direct["longestPumpMs"]>=0
    if render_ahead=="0":
        assert queue>0 and limited==report["frames"]
    elif render_ahead=="adaptive":
        assert limited<report["frames"]
        if limited>1:
            assert queue>0
    else:
        assert queue==limited==direct["queueWaits"]==direct["queueEvents"]==direct["longestPumpMs"]==0
    times=direct["timings"]
    assert times["firstConfigureMs"]>=0 and times["maxReconfigureMs"]>=0
    assert 0<=times["gpuResolved"]<=times["gpuRequests"]<=report["frames"]
    assert times["gpuRequests"]-times["gpuResolved"]<=1
    drs=direct["resolutionBudget"]
    if budget is None:
        assert drs is None
    else:
        assert drs["targetMs"]==budget and 0<=drs["samples"]<=times["gpuResolved"],direct
        assert 67<=drs["lowestPercent"]<=drs["percent"]<=drs["highestPercent"]<=150
        assert 0<=drs["changes"]<=drs["samples"]//5
        if require_reduction:
            assert drs["changes"]>0 and drs["lowestPercent"]<100,direct
        if require_increase:
            assert drs["changes"]>0 and drs["highestPercent"]>100,direct
        if drs["active"]:
            if direct["active"]=="Taa":
                for axis in ("Width","Height"):
                    assert direct["source"+axis]==direct["viewport"+axis]*drs["percent"]//100
            else:
                bounds=drs["limits"]
                assert direct["active"] in ("Dlss","Xess","Fsr")
                assert bounds["canReduce"] or bounds["canIncrease"]
                for axis in ("Width","Height"):
                    assert bounds["min"+axis]<=direct["source"+axis]<=bounds["max"+axis]
        else:
            assert drs["percent"]==100
    rows=report["timeline"]["slowest"]
    for row in rows:
        cost=row["presentationMs"]
        assert all(v>=0 for v in cost.values()) and sum(cost.values())<=row["phasesMs"]["Composite"]+.001,row
        assert cost["Submit"]>0 and cost["Acquire"]>0 and cost["Present"]>0,row
        assert direct["generator"] or cost["Pace"]==0,row
    if len(rows)==report["frames"] and direct["applied"]:
        assert any(row["presentationMs"]["Handoff"]>0 and row["presentationMs"]["Native"]>0 for row in rows)
    if times["gpuRequests"]:
        measured=[row for row in rows if row["gpuScreenMs"] is not None]
        assert measured and all(row["reused"]==(row["gpuWorldMs"] is None) for row in measured)
        if len(rows)==report["frames"]:
            assert len(measured)==times["gpuResolved"]
    assert report["width"]==width and report["height"]==height and report["tick"]==96
    assert report["score"]==1 and report["commands"]==2
    assert cli("replay",*options)["matchesHead"]
    assert direct["picks"]==(5 if module else 3) and direct["hits"]>=direct["picks"]-1
    assert direct["animatedFrames"]>1 and direct["movedVertices"]>0,direct
    expected=(5 if module else 1)+(2 if resize else 0)
    assert direct["backgroundDlss"]==background and not direct["preparingDlss"]
    if background and module:
        # Each active quality or size change first presents TAA. The two cold
        # starts can finish before the first poll on a fast provider.
        rebuilds=1+(2 if resize else 0)
        # A busy GPU can add one fence handoff per rebuild before NGX starts.
        assert expected+rebuilds<=direct["changes"]<=expected+2*rebuilds+2,direct
        assert times["maxDlssPollMs"]>=0
        assert direct["preparingFrames"]>=rebuilds,direct
        assert times["firstAppliedMs"] is not None and times["firstAppliedMs"]>=times["firstConfigureMs"]
        assert direct["preparingFrames"]+direct["applied"]+direct["fallback"]<=report["frames"]
    else:
        assert direct["changes"]==expected and direct["preparingFrames"]==0,direct
    if module:
        assert direct["applied"]>0 and not direct["reason"],direct
        assert direct["actual"].lower()==("dlss" if method=="dlaa" else method),direct
        assert direct["sourceWidth"]<direct["viewportWidth"]
    elif method not in ("taa","off"):
        assert direct["reason"] and direct["active"]=="Taa"
    assert direct["generationRequested"]==bool(generation)
    assert 0<=direct["transitionPairs"]<=direct["intermediates"]
    assert 0<=direct["scaledPairs"]<=direct["intermediates"]
    if budget is None or generation!="on":
        assert direct["transitionPairs"]==direct["scaledPairs"]==0
    if generation=="on":
        if require_reduction:
            assert 0<direct["transitionPairs"]<=drs["changes"],direct
            assert direct["scaledPairs"]>0,direct
        assert direct["generator"] and 0<direct["intermediates"]<=direct["applied"],direct
        intervals=direct["pairIntervals"]
        assert 0<intervals["count"]<=direct["intermediates"]
        assert 25000<=intervals["minimumUs"]<=intervals["meanUs"]<=intervals["maximumUs"],intervals
        print(size,report["frames"],"source frames",direct["intermediates"],"extra presents",flush=True)
    else:
        assert direct["generator"] is None and direct["intermediates"]==0 and direct["pairIntervals"] is None
    assert direct["vsyncRequested"]==bool(not reflex and not unavailable)
    if unavailable:
        assert report["reflex"]["reason"] and report["reflex"]["driver"] is None
    elif reflex:
        status=report["reflex"]
        driver=status["driver"]
        assert status["active"]=="On" and not status["reason"]
        assert driver["frames"]==driver["sleeps"]==report["frames"]
        assert driver["markers"]==6*driver["frames"] and driver["stage"]==driver["error"]==0
        assert driver["driverEnabled"] and driver["gameSleep"]
        # The adaptive interval may increase above the configured 120 FPS limit.
        assert driver["minimumIntervalUs"]==8334 and driver["driverIntervalUs"]>=8334
        assert driver["timings"] and all(t["ordered"] for t in driver["timings"])
        periods=[*status["previous"],status["current"]]
        assert [p["mode"] for p in periods]==["On","Off","On","Off","On"],periods
        assert all(p["confirmed"] for p in periods),periods
        samples=[p["simulationToGpu"] for p in periods]
        assert sum(d["frames"] for d in samples)==driver["frames"]
        assert any(d["samples"] for d in samples),samples
        for d in samples:
            assert 0<=d["samples"]<=d["measured"]<=d["frames"] and d["frames"]>0
            if d["samples"]:
                assert 0<d["medianMs"]<=d["p95Ms"]<=d["p99Ms"]
            else:
                assert d["medianMs"] is None and d["p95Ms"] is None and d["p99Ms"] is None
        print(size,driver["frames"],"Reflex frames",driver["markers"],"markers",flush=True)
    else:
        assert report["reflex"] is None
    print(size,json.dumps(direct),flush=True)


if __name__=="__main__":
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--method",choices=["off","taa","dlss","dlaa","xess","fsr"],default="fsr")
    parser.add_argument("--app-id")
    parser.add_argument("--resize",action="store_true")
    parser.add_argument("--render-ahead",choices=["auto","0","adaptive"])
    parser.add_argument("--background-dlss",action="store_true")
    parser.add_argument("--gpu-budget-ms",type=float)
    parser.add_argument("--require-reduction",action="store_true")
    parser.add_argument("--require-increase",action="store_true")
    parser.add_argument("--ray-shadows",choices=["hard","soft"])
    parser.add_argument("--generation",choices=["on","unavailable"])
    parser.add_argument("--reflex-module",type=Path)
    parser.add_argument("--expect-reflex-unavailable",action="store_true")
    parser.add_argument("--module",type=Path)
    parser.add_argument("--output",type=Path)
    parser.add_argument("--size",choices=["1920x1080","2560x1440"])
    a=parser.parse_args()
    if (a.require_reduction or a.require_increase) and a.gpu_budget_ms is None:
        parser.error("A required resolution change needs --gpu-budget-ms")
    if not __debug__ or os.name!="nt":
        raise RuntimeError("Requires Windows and enabled assertions")
    ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))
    if a.output:
        a.output.mkdir(parents=True,exist_ok=False)
    with tempfile.TemporaryDirectory(prefix="Forge direct ") as d:
        for size in ([a.size] if a.size else ["1920x1080","2560x1440"]):
            exercise(a.output.resolve() if a.output else Path(d),size,a.method,a.module,a.app_id,a.resize,
                     a.reflex_module,a.expect_reflex_unavailable,a.generation,a.ray_shadows,a.background_dlss,a.render_ahead,
                     a.gpu_budget_ms,a.require_reduction,a.require_increase)
