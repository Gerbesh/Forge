"""Loopback-only Forge.Server integration test. Prints no credentials."""
from contextlib import contextmanager, ExitStack
import json
import os
from pathlib import Path
import queue
import socket
import struct
import subprocess
import tempfile
import threading
import time


ROOT = Path(__file__).resolve().parents[1]
PROJECT = ROOT / "managed/Forge.Server"
APP = ["dotnet", str(PROJECT / "bin/Release/net10.0/Forge.Server.dll")]
OPTIONS = dict(cwd=ROOT, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
               env=dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_NOLOGO="1"))


def check(condition, message):
    if not condition:
        raise AssertionError(message)


def frame(payload):
    body = payload if isinstance(payload, bytes) else json.dumps(payload).encode()
    return struct.pack(">I", len(body)) + body


def read_exact(connection, size):
    data = bytearray()
    while len(data) < size:
        part = connection.recv(size - len(data))
        if not part:
            raise EOFError("Server closed the connection.")
        data.extend(part)
    return data


def rpc(connection, payload, error=None):
    connection.sendall(frame(payload))
    length, = struct.unpack(">I", read_exact(connection, 4))
    check(0 < length <= 4096, "Invalid response length.")
    reply = json.loads(read_exact(connection, length))
    check(reply.get("ok") is (error is None) and reply.get("error") == error,
          f"Expected {error or 'success'}, received {reply.get('error', 'success')}.")
    return reply


@contextmanager
def server(manual=True):
    process = subprocess.Popen(APP + (["--manual"] if manual else []),
                               stdout=subprocess.PIPE, stdin=subprocess.DEVNULL, **OPTIONS)
    try:
        ready = queue.Queue()
        threading.Thread(target=lambda: ready.put(process.stdout.readline(2048)), daemon=True).start()
        hello = json.loads(ready.get(timeout=12))
        check(hello["address"] == "127.0.0.1" and hello["manual"] == manual, "Wrong binding or clock mode.")
        check(hello["playerKey"] != hello["controlKey"] and hello["maxBytes"] == 4096, "Invalid handshake.")
        with ExitStack() as peers:
            def connect():
                return peers.enter_context(socket.create_connection(("127.0.0.1", hello["port"]), timeout=4))
            yield hello, connect
        check(process.wait(timeout=6) == 0, "Server failed to stop normally.")
    finally:
        if process.poll() is None:
            process.kill()
            process.wait(timeout=5)
        process.stdout.close()


def login(peer, role, key, *, resume=False, error=None):
    return rpc(peer, dict(op="resume" if resume else "join", role=role, key=key), error)


def status(peer):
    return rpc(peer, dict(op="status"))["world"]


def check_manual():
    with server() as (hello, connect):
        # A bad length must be rejected before the server tries to read its body.
        for invalid in [0, hello["maxBytes"] + 1, 0xFFFFFFFF]:
            with connect() as peer:
                peer.sendall(struct.pack(">I", invalid))
                try:
                    check(peer.recv(1) == b"", "Bad length accepted.")
                except ConnectionResetError:
                    pass

        player, control, outsider = connect(), connect(), connect()
        rpc(outsider, dict(op="status"), "unauthorized")
        login(outsider, "control", hello["playerKey"], error="unauthorized")
        login(outsider, "player", hello["controlKey"], error="unauthorized")
        player_key = login(player, "player", hello["playerKey"])["sessionKey"]
        control_key = login(control, "control", hello["controlKey"])["sessionKey"]
        login(outsider, "player", hello["playerKey"], error="unauthorized")
        login(outsider, "control", hello["controlKey"], error="unauthorized")
        login(outsider, "control", player_key, resume=True, error="unauthorized")
        login(outsider, "player", control_key, resume=True, error="unauthorized")
        initial = status(control)
        check(initial["revision"] == initial["tick"] == 0, "Unexpected initial revision.")
        dispatch = dict(op="command", id="job-1", action="dispatch", expected=0)
        rpc(control, dispatch, "forbidden")
        for op in ("tick", "shutdown", "replay", "load"):
            rpc(player, dict(op=op), "forbidden")
        rpc(control, dict(op="tick", steps=1201, expected=0), "bad_request")
        rpc(player, b'{"op":"status","op":"status"}', "bad_request")
        rpc(player, {**dispatch, "extra": 1}, "bad_request")
        rpc(player, dict(op="command", action="dispatch", id="missing-revision"), "bad_request")
        rpc(player, {**dispatch, "action": "unsupported"}, "bad_action")
        check(status(player) == initial, "Access or input validation changed the world.")

        accepted = rpc(player, dispatch)
        check(not accepted["duplicate"] and accepted["acceptedRevision"] == 1, "Dispatch failed.")
        rpc(player, {**dispatch, "action": "clear"}, "id_conflict")
        rpc(player, {**dispatch, "id": "stale"}, "stale_revision")
        rpc(player, {**dispatch, "id": "next", "expected": 1}, "command_rejected")
        gate = rpc(control, dict(op="tick", expected=1, steps=40))["world"]
        check(gate["state"] == "Blocked" and gate["blockedBy"] == 18 and gate["revision"] == 41,
              "Unexpected obstruction or revision.")
        rpc(control, dict(op="tick", steps=40, expected=1), "stale_revision")
        player.close()
        second = connect()
        resumed = login(second, "player", player_key, resume=True)
        check(resumed["world"] == gate and resumed["sessionKey"] != player_key, "Resume did not preserve the world.")
        login(outsider, "player", player_key, resume=True, error="unauthorized")
        repeated = rpc(second, dispatch)
        check(repeated["duplicate"] and repeated["acceptedRevision"] == 1 and repeated["world"] == gate,
              "Retry changed the dispatch or lost its original receipt.")

        # Lose the acknowledgement after the server has committed the input.
        clear = dict(op="command", action="clear", expected=41, id="clear-1")
        second.sendall(frame(clear))
        deadline = time.monotonic() + 3
        while status(control)["revision"] != 42:
            check(time.monotonic() < deadline, "Missing authoritative commit.")
            time.sleep(0.01)
        second.close()
        third = connect()
        login(third, "player", resumed["sessionKey"], resume=True)
        retry = rpc(third, clear)
        check(retry["duplicate"] and retry["acceptedRevision"] == 42 and retry["at"] == 40,
              "Clear ran twice after reconnect.")

        admin = connect()
        login(admin, "control", control_key, resume=True)
        rpc(control, dict(op="status"), "unauthorized")
        result = rpc(admin, dict(op="tick", expected=42, steps=56))["world"]
        check(result["tick"] == 96 and result["revision"] == 98 and result["delivered"] == 1
              and result["state"] == "Delivered" and status(third) == result, "Delivery mismatch.")
        replay = rpc(admin, dict(op="replay"))
        check(replay["matched"] and replay["hash"] == result["hash"], "Cold replay differs.")
        rpc(admin, dict(op="shutdown"))

    offline = dict(tick=96, commands=[dict(at=0, action="dispatch"), dict(at=40, action="clear")])
    direct = subprocess.run(APP + ["--replay"], input=frame(offline), stdout=subprocess.PIPE,
                            timeout=10, check=True, **OPTIONS)
    reference = json.loads(direct.stdout)
    check(all(reference[key] == result[key] for key in ["tick", "delivered", "state", "hash"]),
          "Standalone replay differs from network state.")
    return result


def check_clock():
    with server(manual=False) as (hello, connect):
        player, control = connect(), connect()
        login(player, "player", hello["playerKey"])
        login(control, "control", hello["controlKey"])
        rpc(control, dict(op="tick", expected=0, steps=1), "automatic_clock")
        rpc(player, dict(op="command", id="first", action="dispatch", expected=0))
        deadline = time.monotonic() + 3
        while status(player)["tick"] == 0:
            check(time.monotonic() < deadline, "Automatic clock did not advance.")
            time.sleep(0.02)
        rpc(control, dict(op="shutdown"))


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as source:
        subprocess.run(["dotnet", "build", str(PROJECT), "-c", "Release", "--source", source,
                        "-p:NuGetAudit=false", "--nologo", "-v:q"], timeout=60, check=True, **OPTIONS)
    final = check_manual()
    check_clock()
    print(json.dumps(dict(ok=True, world=final, coldReplay=True, standaloneReplay=True, automaticClock=True)))
