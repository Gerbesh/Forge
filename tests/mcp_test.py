"""Exercise the actual depot over stdio. Keep the isolated session for inspection."""
from __future__ import annotations

import json
import os
from pathlib import Path
import struct
import subprocess
import uuid


ROOT = Path(__file__).resolve().parents[1]
CLI = ROOT / "out" / "cli" / "forge.exe"
DEPOT = ROOT / "samples" / "depot"
SIZE = tuple(map(int, os.getenv("FORGE_QA_RESOLUTION","1920x1080").split("x")))
assert SIZE in ((1920,1080),(2560,1440))


def call(tool, **arguments):
    return "tools/call", {"name": "forge_" + tool, "arguments": arguments}


def exchange(session, requests, *, modern=False):
    """Run one finite conversation. A second call reopens state in a new process."""
    meta = {
        "io.modelcontextprotocol/protocolVersion": "2026-07-28",
        "io.modelcontextprotocol/clientCapabilities": {},
        "io.modelcontextprotocol/clientInfo": {"name": "forge-test", "version": "1"},
    }
    if modern:
        handshake = {"hello": ("server/discover", {})}
    else:
        handshake = {
            "hello": ("initialize", {"protocolVersion": "2025-11-25",
                                      "capabilities": {}, "clientInfo": {"name": "forge-test", "version": "1"}}),
            None: ("notifications/initialized", {}),
        }
    lines = []
    for key, (method, params) in (handshake | requests).items():
        if modern:
            params = {**params, "_meta": meta}
        message = {"jsonrpc": "2.0", "method": method, "params": params}
        if key is not None:
            message["id"] = key
        lines.append(json.dumps(message))
    result = subprocess.run(
        [CLI, "mcp", "--project", DEPOT, "--session", session],
        cwd=ROOT, input="\n".join(lines) + "\n", text=True, encoding="utf-8",
        env={**os.environ, "FORGE_QA_RESOLUTION": f"{SIZE[0]}x{SIZE[1]}"},
        capture_output=True, timeout=60, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
    )
    assert result.returncode == 0, (result.stderr[-2000:], result.stdout[-800:])
    replies = {}
    for line in result.stdout.splitlines():
        reply = json.loads(line)
        assert reply["jsonrpc"] == "2.0" and reply["id"] not in replies, reply
        replies[reply["id"]] = reply
    assert replies.keys() == {"hello", *requests}, replies.keys()
    hello = replies.pop("hello")["result"]
    assert "tools" in hello["capabilities"]
    if modern:
        assert "2026-07-28" in hello["supportedVersions"]
    else:
        assert hello["protocolVersion"] == "2025-11-25"
    return replies


def value(replies, key):
    reply = replies[key]
    assert "result" in reply and not reply["result"]["isError"], (key, reply)
    result = reply["result"]
    data = json.loads(result["content"][0]["text"])
    assert result["structuredContent"] == (data if isinstance(data, dict) else {"value": data}), key
    return data


def main():
    if not __debug__:
        raise RuntimeError("Run these checks without python -O")
    session = "mcp-" + uuid.uuid4().hex
    state = DEPOT / ".forge" / "sessions" / session
    assert not state.exists()
    invalid = {
        "build": call("build"),
        "publish": call("publish"),
        "bad action": call("command", action="play"),
        "bad type": call("simulate", ticks="40"),
        "bad coordinates": call("command", action="move", x=-3),
        "missing via": call("command", action="route"),
        "bad point": call("command", action="route", via=[[2, 0.1]]),
        "extra point field": call("command", action="route", via=[[2, 0, "name"]]),
        "long route": call("command", action="route", via=[[i, 0] for i in range(65)]),
        "unexpected via": call("command", action="clear", via=[[1, 0]]),
        "outside session": call("inspect_world", session="other"),
        "outside project": call("command", action="clear", project="other"),
        "file option": call("capture", path="test.png"),
        "path": call("snapshot", name="../other"),
        "flag": call("switch", name="--session"),
        "size": call("capture", width=4096, height=4096),
        "invalid shading": call("capture", shading="other"),
        "invalid view": call("capture", view="unknown"),
        "invalid bloom": call("capture", bloom=True),
        "invalid layers": call("capture", layers="off"),
        "ambiguous": call("fork", name="test", point="p", tick=1),
    }
    send = call("command", action="dispatch", expected=0, id="first")
    first = exchange(session, {
        "catalog": ("tools/list", {}),
        "start": call("inspect_world"),
        **invalid,
        "send": send, "retry": send,
        "wait": call("simulate", ticks=40),
        "courier": call("inspect_entity", id=7),
        "context": call("context", entity="depot.courier"),
        "save": call("snapshot", name="blocked"),
        "normals": call("capture", width=SIZE[0], height=SIZE[1],
                        shading="deferred", view="normals", bloom="on"),
        "frame": call("capture", width=SIZE[0], height=SIZE[1], layers="all"),
    })
    catalog = {tool["name"] for tool in first["catalog"]["result"]["tools"]}
    assert catalog == {"forge_" + name for name in (
        "inspect_world", "inspect_entity", "inspect_pixel", "inspect_region", "capture", "simulate", "command",
        "snapshot", "fork", "branches", "switch", "replay", "context", "capture_ui", "design", "compare",
    )}, catalog
    assert value(first, "start")["session"] == session
    for key in invalid:
        assert first[key]["error"]["code"] == -32602, key
    assert not value(first, "send")["receipt"]["duplicate"]
    assert value(first, "retry")["receipt"]["duplicate"]
    blocked = value(first, "wait")
    assert blocked["branch"] == "A" and blocked["tick"] == 40
    courier = value(first, "courier")
    context = value(first, "context")
    assert context["entity"]["id"] == 7 and context["instance"] == courier and context["tests"]
    assert courier["state"] == "Blocked" and courier["blockedBy"] == 18 and courier["carrying"]
    assert value(first, "save") == {"name": "blocked", "tick": 40}
    frame = value(first, "frame")
    normals = value(first, "normals")
    assert normals["design"]["shading"] == "deferred" and normals["design"]["view"] == "normals"
    assert not normals["design"]["bloom"]
    assert frame["design"]["shading"] == "forward" and frame["design"]["view"] == "color"
    assert normals["pixels"] == frame["pixels"] and normals["worldHash"] == frame["worldHash"]
    assert normals["frame"] != frame["frame"] and Path(normals["png"]).read_bytes() != Path(frame["png"]).read_bytes()
    assert frame["worldHash"] == blocked["hash"] and frame["branch"] == "A"
    assert (frame["width"], frame["height"]) == SIZE and frame["triangles"] > 0
    png = Path(frame["png"])
    layers = frame["layers"]
    assert not normals["layers"] and layers["version"] == 1
    assert Path(layers["archive"]).is_file() and layers["near"] < layers["far"]
    for name in ("objects", "depth", "normals", "light", "sun", "peak"):
        with Path(layers[name]).open("rb") as stream:
            assert struct.unpack(">II", stream.read(24)[16:]) == SIZE
    assert png.resolve().is_relative_to(state.resolve())
    with png.open("rb") as stream:
        header = stream.read(24)
    assert header[:8] == b"\x89PNG\r\n\x1a\n" and struct.unpack(">II", header[16:]) == SIZE

    def pixel(entity):
        point = frame["pixels"][str(entity)]
        assert point["count"] > 0
        return call("inspect_pixel", frame=frame["frame"], x=point["x"], y=point["y"])

    second = exchange(session, {
        "fork": call("fork", name="B", point="blocked"),
        "stale": call("command", action="clear", expected=0, id="stale"),
        "before": call("inspect_world"),
        "clear": call("command", action="clear", id="unblock"),
        "finish": call("simulate", ticks=56),
        "pair": call("compare",left="A",right="B"),
        "design": call("design"),
        "board": call("capture_ui",width=SIZE[0],height=SIZE[1], layers="all"),
        "old courier": pixel(7), "old crate": pixel(18),
        "area": call("inspect_region",x=0,y=0,width=SIZE[0],height=SIZE[1],
                     frame=frame["frame"],branch="A",limit=256),
        "bad area": call("inspect_region",x=1,y=1,width=SIZE[0],height=SIZE[1],frame=frame["frame"]),
        "outside frame": call("inspect_pixel", frame=frame["frame"], x=SIZE[0], y=0),
        "unknown": call("inspect_pixel", frame="expired", x=1, y=1),
        "original": call("inspect_world", branch="A"),
        "replay": call("replay"),
        "switch": call("switch", name="A"),
        "replay A": call("replay"),
        "restore": call("switch", name="B"),
        "list": call("branches"),
    }, modern=True)
    area=value(second, "area")
    assert area["branch"]=="A" and area["tick"]==40
    selection=area["selection"]
    assert selection["totalObjects"]==len(frame["pixels"])
    assert selection["objectPixels"]==sum(p["count"] for p in frame["pixels"].values())
    assert next(row for row in selection["objects"] if row["id"]==7)["state"]=="Blocked"
    for key in ("stale", "outside frame", "unknown", "bad area"):
        assert second[key]["result"]["isError"] is True, key
    assert value(second, "fork")["branch"] == "B"
    assert value(second, "before")["hash"] == blocked["hash"]
    assert not value(second, "clear")["receipt"]["duplicate"]
    finished = value(second, "finish")
    assert finished["branch"] == "B" and finished["tick"] == 96
    assert finished["world"]["state"] == "Delivered" and finished["world"]["delivered"] == 1
    pair=value(second,"pair")
    assert pair["left"]["score"]==0 and pair["right"]["score"]==1 and pair["commonInputs"]==1
    assert value(second,"design")["hash"]==finished["hash"]
    assert len(value(second,"board")["ui"])>=10
    board = value(second, "board")
    assert board["layers"]["width"] == board["viewport"]["width"] < SIZE[0]
    toolbar = board["ui"][0]
    actor = board["pixels"]["7"]
    def on_board(point):
        return call("inspect_pixel", frame=board["frame"], x=point["x"], y=point["y"])
    ui = exchange(session, {"toolbar": on_board(toolbar), "actor": on_board(actor),
                            "box": call("inspect_region",frame=board["frame"],
                                        **{k:toolbar[k] for k in ("x","y","width","height")}),
                            "wrong branch": call("inspect_pixel", frame=board["frame"],
                                                 x=actor["x"], y=actor["y"], branch="A")})
    target=value(ui,"box")["selection"]
    assert target["uiPixels"]==toolbar["width"]*toolbar["height"] and target["objectPixels"]==0
    assert target["controls"][0]["name"]==toolbar["name"]
    assert ui["wrong branch"]["result"]["isError"]
    assert value(ui,"toolbar")["observation"]["kind"] == "ui" and "surface" not in value(ui,"toolbar")
    board_actor = value(ui,"actor")
    assert board_actor["id"] == 7 and board_actor["surface"] and board_actor["tick"] == 96
    for name, entity in (("old courier", 7), ("old crate", 18)):
        hit = value(second, name)
        assert hit["branch"] == "A" and hit["tick"] == 40 and hit["id"] == entity
        assert 0 < hit["depth"] < 1 and hit["frame"] == frame["frame"]
        surface = hit["surface"]
        assert abs(sum(v*v for v in surface["normal"]) - 1) < .02
        assert len(surface["rgb"]) == len(surface["diffuse"]) == 3 and surface["peak"] >= 0
        assert all(abs(a-b) < 2.5 for a,b in zip(hit["position"],hit["observation"]["position"],strict=True))
    assert value(second, "old courier")["observation"] == courier
    assert value(second, "old crate")["observation"]["blocking"] == 7
    assert value(second, "original")["hash"] == blocked["hash"]
    replay = value(second, "replay")
    assert replay["matchesHead"] and replay["hash"] == finished["hash"]
    assert value(second, "switch")["branch"] == "A"
    original = value(second, "replay A")
    assert original["matchesHead"] and original["hash"] == blocked["hash"]
    assert value(second, "restore")["hash"] == finished["hash"]
    branches = {b["branch"]: b for b in value(second, "list")}
    assert set(branches) == {"A", "B"}
    assert branches["A"]["tick"] == 40 and branches["B"]["tick"] == 96
    assert {"name": "blocked", "tick": 40} in branches["A"]["points"]
    assert branches["A"]["inputs"] == 1 and branches["B"]["inputs"] == 2
    assert (state / "session.json").exists()
    spec = next(t for t in first["catalog"]["result"]["tools"] if t["name"] == "forge_command")
    assert spec["inputSchema"]["properties"]["via"]["maxItems"] == 64
    points = [[-5,-3],[-2,-3],[-1,0],[2,1],[5,3]]
    reroute = call("command", action="route", via=points, id="draw", expected=0)
    demo = exchange(session+"-via", {
        "apply": reroute, "retry": reroute,
        "queue": call("command", action="clear", at=120),
        "stride": call("simulate", ticks=3),
        "save": call("snapshot", name="stride"),
        "blocked": call("simulate", ticks=106),
        "arrive": call("simulate", ticks=211),
        "replay": call("replay"),
    })
    assert value(demo, "retry")["receipt"]["duplicate"]
    assert value(demo, "stride")["world"]["via"] == points
    assert value(demo, "blocked")["world"]["via"] == points[3:]
    assert value(demo, "blocked")["world"]["state"] == "Blocked"
    assert value(demo, "arrive")["world"]["delivered"] == 1
    assert value(demo, "arrive")["hash"] == "5559e2a8e225ac76683857f019ad056375552a6cd51ab385680f6c8a83b10a53"
    assert value(demo, "replay")["matchesHead"]
    print(json.dumps({"ok": True, "session": session, "tools": len(catalog), "rejected": len(invalid),
                      "frame": frame["frame"], "device": frame["device"],
                      "A": blocked["world"]["state"], "B": finished["world"]["state"]}))


if __name__ == "__main__":
    main()
