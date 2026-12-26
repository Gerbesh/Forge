"""Change code, lighting, language and navigation in one isolated Windows session."""
import json
import hashlib
import os
from pathlib import Path
import tempfile
import time
from contextlib import ExitStack
from concurrent.futures import ThreadPoolExecutor

from integration import CLI, REVIEW, ROOT, invoke
from isolated_player import Desktop, require


def digest(frame, name="color.png"):
    return hashlib.sha256(Path(frame["png"]).with_name(name).read_bytes()).hexdigest()


def main():
    if not __debug__:
        raise RuntimeError("Run without -O")
    REVIEW.mkdir(parents=True,exist_ok=True)
    (ROOT/".work").mkdir(exist_ok=True)
    evidence={}
    with tempfile.TemporaryDirectory(dir=ROOT/".work",prefix="Hot swap ") as path:
        root=Path(path)/"depot"
        invoke("create",root,"--3d")
        def call(*args,ok=True):
            return invoke(*args,project=root,ok=ok)

        # A fresh project's module must only be compiled once, with both readers succeeding.
        with ThreadPoolExecutor(2) as pool:
            jobs=list(pool.map(lambda name:call("design","--session",name), ["main","second"]))
            assert jobs[0]["contract"]==jobs[1]["contract"]
        call("command","dispatch")
        call("command","clear","--at",48)
        carried=call("simulate","--ticks",23)
        assert carried["world"]["carrying"]
        call("snapshot","held")
        evidence["initialHash"]=carried["hash"]
        with ExitStack() as cleanup:
            resolution=os.environ.get("FORGE_QA_RESOLUTION","1920x1080")
            assert resolution in ("1920x1080","2560x1440")
            desktop=Desktop(cleanup,resolution)
            def live(*args,ok=True):
                return call(*args,"--live",ok=ok)
            def stable():
                status=live("design")
                assert status["tick"]==23 and status["hash"]==carried["hash"]
                return status
            with desktop.process([CLI,"run","--project",root]) as (player,output):
                window=None
                try:
                    for _ in range(300):
                        if desktop.finished(player,100):
                            raise RuntimeError(desktop.result(player,output))
                        window=desktop.window(player)
                        if window:
                            break
                    assert window and desktop.size(window)==tuple(map(int,resolution.split("x")))
                    assert stable()["contract"]==jobs[0]["contract"]
                    def key(vk):
                        require(desktop.post(window,0x100,vk,1))
                        require(desktop.post(window,0x101,vk,0xC0000001))
                        time.sleep(.15)
                    key(0x71)  # F2
                    assert stable()["design"]["locale"]=="en"
                    key(ord("N"))
                    assert stable()["design"]["navigation"]=="astar"
                    assert live("inspect","entity",7)["search"]["algorithm"]=="astar"
                    key(ord("T"))
                    key(ord("V"))
                    before=live("capture","--ui")
                    assert "comparison" in [item["name"] for item in before["ui"]]
                    key(ord("L"))
                    assert stable()["design"]["light"]=="dusk"
                    sunset=live("capture","--ui")
                    assert digest(before)!=digest(sunset)
                    assert digest(before,"maps.br")==digest(sunset,"maps.br")
                    evidence["switches"]=["locale","navigation","route","comparison","light"]

                    # View-only changes must preserve source edges even when the host uses frozen data.
                    context=live("context","7")
                    pinned=context["coverage"]
                    assert not pinned["packaged"] and context["tests"],pinned
                    assert pinned["workspace"]=="current" and pinned["contract"]==jobs[0]["contract"]
                    model=root/"models/rack.glb"
                    original=model.read_bytes()
                    model.write_bytes(original+b"!")
                    assert "stale modelSource" in live("reload",ok=False)["error"]
                    assert stable()["contract"]==jobs[0]["contract"]
                    model.write_bytes(original)

                    # Invalid visual edits must never reach the live renderer.
                    for name,field,value,error in [
                        ("animations/courier.json","footLift",1,"footLift"),
                        ("materials/courier.json","trim","#XYZ","trim"),
                        ("ui/order.json","focus",["clear","clear","block"],"focus"),
                        ("ui/panel.json","root.gap",40,"overflow"),
                        ("localization/en.json","dispatch","Dispatch "*28,"overflow"),
                        ("materials/lighting.json","day",[1,1,1,1,1,1,1,-1],"preset"),
                    ]:
                        file=root/name
                        original=file.read_bytes()
                        obj=json.loads(original)
                        if field=="root.gap": obj["root"]["gap"]=value
                        else: obj[field]=value
                        file.write_text(json.dumps(obj),encoding="utf-8")
                        fail=live("reload",ok=False)
                        assert error in fail["error"],fail
                        assert stable()["design"]["light"]=="dusk"
                        active=live("context","7")
                        assert active["coverage"]["version"]==pinned["version"]
                        assert active["coverage"]["workspace"]=="modified" and active["testSelection"]=="runFullSuite"
                        assert digest(live("capture","--ui"))==digest(sunset)
                        file.write_bytes(original)

                    # Only the panel colour changes. The world and picking map stay pinned.
                    panel=root/"ui/panel.json"
                    source=panel.read_bytes()
                    data=json.loads(source)
                    data["theme"]["paper"]="#152F37"
                    panel.write_text(json.dumps(data),encoding="utf-8")
                    assert live("reload","--locale","en","--light","dusk","--navigation","astar")["changed"]
                    def after_notice():
                        # Reload overlays a temporary notification. Its bounds intentionally clear the picking map.
                        until=time.monotonic()+9
                        while time.monotonic()<until:
                            time.sleep(.5)
                            frame=live("capture","--ui")
                            if all(e["name"]!="notification" for e in frame["ui"]):
                                return frame
                        raise TimeoutError("Reload notice still visible")
                    painted=after_notice()
                    assert digest(painted)!=digest(sunset)
                    assert digest(painted,"maps.br")==digest(sunset,"maps.br")
                    assert stable()["design"]["locale"]=="en"
                    assert live("reload","--undo")["contract"]==pinned["contract"]
                    assert digest(after_notice())==digest(sunset)
                    panel.write_bytes(source)
                    assert live("context","7")["coverage"]==pinned
                    evidence["panelRollback"]=True

                    baseline=live("capture")
                    # Apply a material and motion together on a paused pose. Undo restores both the
                    # previous inspector and image, even while the workspace still contains the edit.
                    palette=root/"materials/courier.json"
                    gait=root/"animations/courier.json"
                    paint,walk=palette.read_bytes(),gait.read_bytes()
                    palette.write_text(json.dumps(dict(json.loads(paint),jacket="#FF3441")))
                    gait.write_text(json.dumps(dict(json.loads(walk),footLift=.08,headSway=.12)))
                    edit=live("reload","--locale","en","--light","dusk","--navigation","astar")
                    current=live("context","7")
                    assert current["coverage"]["contract"]==edit["contract"]==stable()["contract"]
                    assert current["coverage"]["workspace"]=="current" and current["coverage"]["version"]!=pinned["version"]
                    assert current["instance"]["pose"]!=context["instance"]["pose"]
                    assert digest(live("capture"))!=digest(baseline)
                    assert live("reload","--undo")["contract"]==pinned["contract"]
                    previous=live("context","7")
                    assert previous["instance"]==context["instance"] and previous["coverage"]["version"]==pinned["version"]
                    assert previous["coverage"]["workspace"]=="modified"
                    assert digest(live("capture"))==digest(baseline)
                    palette.write_bytes(paint)
                    gait.write_bytes(walk)
                    assert live("context","7")["coverage"]==pinned
                    evidence["courierRollback"]=True

                    shader=root/"shaders/grade.wgsl"
                    original=shader.read_bytes()
                    shader.write_text("return vec3f(1.0, 0.3, 0.08) * rgb;",encoding="utf-8")
                    assert live("reload","--locale","en","--light","dusk","--navigation","astar")["changed"]
                    tinted=live("capture")
                    assert digest(tinted)!=digest(baseline) and digest(tinted,"maps.br")==digest(baseline,"maps.br")
                    shader.write_text("return invalidShader + rgb;",encoding="utf-8")
                    assert "grade.wgsl" in live("reload",ok=False)["error"]
                    assert digest(live("capture"))==digest(tinted)
                    shader.write_bytes(original)
                    assert live("reload","--undo")["contract"]==jobs[0]["contract"]
                    assert digest(live("capture"))==digest(baseline)
                    evidence["shaderRollback"]=True
                    # A compatible C# edit should change what the pending command does, not
                    # the current pose, parcel ownership or the command queue.
                    world=root/"code/World.cs"
                    source=world.read_bytes()
                    edit=source.replace(b"Parking = new(-3, -3)",b"Parking = new(-2, -3)")
                    assert source!=edit
                    world.write_bytes(edit)
                    result=live("reload","--navigation","astar","--locale","en","--light","night")
                    assert result["changed"] and result["contract"]!=jobs[0]["contract"]
                    archive=Path(result["backup"]).parents[3]
                    assert invoke("replay",project=archive)["hash"]==carried["hash"]
                    assert stable()["contract"]==result["contract"]
                    evidence["newModule"]=result["contract"]
                    assert live("reload","--undo")["contract"]==jobs[0]["contract"]
                    assert stable()["design"]["light"]=="dusk"
                    assert live("reload","--undo")["contract"]==result["contract"]

                    source_file=root/"code/Warehouse.cs"
                    saved=source_file.read_bytes()
                    bad=saved.replace(b"world.Hash()",b'"incompatible"')
                    assert bad!=saved
                    source_file.write_bytes(bad)
                    assert "mismatch" in live("reload",ok=False)["error"]
                    assert stable()["contract"]==result["contract"]
                    source_file.write_bytes(saved)
                    evidence["rejected"]=["stale model","footLift","trim","focus","panel overflow","overflow","light","incompatible world"]
                    assert live("inspect","world")["world"]["carrying"]
                    old=live("inspect","pixel",before["pixels"]["7"]["x"],before["pixels"]["7"]["y"],
                             "--frame",before["frame"])
                    assert old["id"]==7 and old["observation"]["carrying"]
                    final=live("simulate","--ticks",81)
                    assert final["world"]["boxX"]==-2 and final["world"]["delivered"]==1
                    evidence["finalHash"]=final["hash"]
                    evidence["deliveredAt"]=final["tick"]
                    assert live("replay")["matchesHead"]
                finally:
                    if window and desktop.window(player)==window and not desktop.finished(player,0):
                        desktop.send(player,window)
                        assert desktop.finished(player,8000)
                desktop.result(player,output)
        assert call("replay")["hash"]==evidence["finalHash"]
        assert call("inspect","world")["world"]["delivered"]==1
    evidence["ok"]=True
    (REVIEW/"reload.json").write_text(json.dumps(evidence,indent=2),encoding="utf-8")
    print(json.dumps(evidence))


if __name__=="__main__":
    main()
