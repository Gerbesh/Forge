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
def server(manual=True, state=None, *, crash=False, write_failure=False):
    args = APP + (["--manual"] if manual else []) + (["--state", str(state)] if state else [])
    process = subprocess.Popen(args, stdout=subprocess.PIPE, stdin=subprocess.DEVNULL,
                               stderr=subprocess.PIPE if write_failure else None, **OPTIONS)
    try:
        ready = queue.Queue()
        threading.Thread(target=lambda: ready.put(process.stdout.readline(2048)), daemon=True).start()
        hello = json.loads(ready.get(timeout=12))
        check(hello["address"] == "127.0.0.1" and hello["manual"] == manual, "Wrong binding or clock mode.")
        check(hello["durable"] == (state is not None), "Unexpected persistence mode.")
        check(hello["playerKey"] != hello["controlKey"] and hello["maxBytes"] == 4096, "Invalid handshake.")
        with ExitStack() as peers:
            def connect():
                return peers.enter_context(socket.create_connection(("127.0.0.1", hello["port"]), timeout=4))
            yield hello, connect
            if crash:
                # Terminate our own test process immediately after ACK, without shutdown or disconnect.
                process.kill()
                process.wait(timeout=5)
        if write_failure:
            check(process.wait(timeout=6) != 0 and json.loads(process.stderr.read())["error"] == "state_write_failed",
                  "Server did not fail closed on a failed commit.")
        elif not crash:
            check(process.wait(timeout=6) == 0, "Server failed to stop normally.")
    finally:
        if process.poll() is None:
            process.kill()
            process.wait(timeout=5)
        process.stdout.close()
        if process.stderr:
            process.stderr.close()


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
        rpc(player, dict(op="command", id="first", action="dispatch", expected=0, at=2))
        deadline = time.monotonic() + 3
        while status(player)["tick"] < 3:
            check(time.monotonic() < deadline, "Automatic clock did not advance.")
            time.sleep(0.02)
        rpc(control, dict(op="shutdown"))


def reject_start(state, error):
    before = state.read_bytes()
    result = subprocess.run(APP + ["--manual", "--state", str(state)], timeout=6, stdin=subprocess.DEVNULL,
                            capture_output=True, **OPTIONS)
    check(result.returncode != 0 and not result.stdout and json.loads(result.stderr)["error"] == error,
          f"Expected startup rejection {error}.")
    check(state.read_bytes() == before, "A failed startup replaced the existing state.")


def check_persistence(directory):
    state = directory / "saved test" / "depot.json"
    dispatch = dict(op="command", id="dispatch", action="dispatch", expected=0)
    release = dict(op="command", id="release", action="clear", at=60, expected=1)
    occupied = dict(op="command", id="occupied", action="move", x=1, z=0, at=80, expected=2)
    park = dict(op="command", id="park", action="move", x=-3, z=2, at=100, expected=43)
    with server(state=state, crash=True) as (first, connect):
        check(state.is_file() and "0.3.0" in first["contract"], "Missing initial state or version.")
        player, admin = connect(), connect()
        old_player = login(player, "player", first["playerKey"])["sessionKey"]
        old_control = login(admin, "control", first["controlKey"])["sessionKey"]
        rpc(player, dispatch)
        rpc(player, release)
        rpc(player, occupied)
        rpc(player, dict(op="history"), "forbidden")
        reject_start(state, "state_locked")
        blocked = rpc(admin, dict(op="tick", expected=3, steps=40))["world"]
    check(blocked["pending"] == 2 and blocked["state"] == "Blocked", "Missing pending inputs.")
    raw = state.read_bytes()
    check(all(value.encode() not in raw for value in [old_player, old_control, first["playerKey"], first["controlKey"]]),
          "A secret leaked into the recording.")

    with server(state=state, crash=True) as (second, connect):
        check(first["playerKey"] != second["playerKey"] and first["controlKey"] != second["controlKey"],
              "Bootstrap keys survived process restart.")
        player, admin = connect(), connect()
        login(admin, "control", old_control, resume=True, error="unauthorized")
        login(player, "player", old_player, resume=True, error="unauthorized")
        login(player, "player", first["playerKey"], error="unauthorized")
        login(admin, "control", second["controlKey"])
        check(login(player, "player", second["playerKey"])["world"] == blocked, "Restart lost acknowledged state.")
        pending = rpc(admin, dict(op="history"))
        check([e["at"] for e in pending["entries"]] == [0, 60, 80]
              and [e["pending"] for e in pending["entries"]] == [False, True, True], "Queue history changed.")
        rpc(player, {**release, "at": 61}, "id_conflict")
        rpc(player, {**release, "id": "late", "at": 10, "expected": 43}, "past_tick")
        retry = rpc(player, release)
        check(retry["duplicate"] and retry["acceptedRevision"] == 2 and retry["world"] == blocked,
              "Scheduled retry was not idempotent.")
        queued = rpc(player, park)

    with server(state=state, crash=True) as (restart, connect):
        player, admin = connect(), connect()
        login(admin, "control", restart["controlKey"])
        world = login(player, "player", restart["playerKey"])["world"]
        check(world == queued["world"] and world["pending"] == 3, "Command ACK preceded durable commit.")
        retry = rpc(player, park)
        check(retry["duplicate"] and retry["acceptedRevision"] == 44, "Acceptance revision lost after a nonzero tick.")
        delivered = rpc(admin, dict(op="tick", expected=44, steps=160))["world"]
    check(delivered["tick"] == 200 and delivered["revision"] == 204 and delivered["delivered"] == 1
          and delivered["boxX"] == -3 and delivered["boxZ"] == 2
          and delivered["pending"] == 0 and delivered["rejection"].startswith("80:"),
          "Pending command execution or delayed rejection changed.")

    with server(state=state) as (third, connect):
        player, admin = connect(), connect()
        login(admin, "control", third["controlKey"])
        login(player, "player", third["playerKey"])
        for revision, original in enumerate([dispatch, release, occupied], 1):
            receipt = rpc(player, original)
            check(receipt["duplicate"] and receipt["acceptedRevision"] == revision and receipt["world"] == delivered,
                  "Restart lost a receipt or executed an input twice.")
        history = rpc(admin, dict(op="history", cursor=1))
        check(history["next"] == history["total"] == 4 and not any(e["pending"] for e in history["entries"])
              and history["entries"][-1]["issued"] == 40 and history["entries"][-1]["acceptedRevision"] == 44,
              "Completed history or cursor mismatch.")
        check(rpc(admin, dict(op="replay"))["matched"], "Cold replay diverged after recovery.")
        rpc(admin, dict(op="shutdown"))

    intact = state.read_bytes()
    damaged = directory / "damaged.json"
    for field in ("contract", "hash", "world"):
        envelope = json.loads(intact)
        envelope[field] = "changed"
        damaged.write_text(json.dumps(envelope), encoding="utf-8")
        reject_start(damaged, "incompatible_state" if field == "contract" else "invalid_state")
    damaged.write_bytes(intact[:100])
    reject_start(damaged, "invalid_state")
    damaged.write_bytes(b"")
    reject_start(damaged, "invalid_state")

    if os.name == "nt":
        # Force the final replace to fail on a read-only test file. No successful ACK may escape.
        with server(state=state, write_failure=True) as (fourth, connect):
            player = connect()
            login(player, "player", fourth["playerKey"])
            state.chmod(0o400)
            try:
                player.sendall(frame({**dispatch, "id": "not-committed", "expected": 204}))
                try:
                    check(player.recv(1) == b"", "A failed disk commit was acknowledged.")
                except ConnectionResetError:
                    pass
            finally:
                state.chmod(0o600)
        check(state.read_bytes() == intact, "A failed disk commit damaged the last good state.")
    return delivered


if __name__ == "__main__":
    with tempfile.TemporaryDirectory() as source:
        subprocess.run(["dotnet", "build", str(PROJECT), "-c", "Release", "--source", source,
                        "-p:NuGetAudit=false", "--nologo", "-v:q"], timeout=60, check=True, **OPTIONS)
    final = check_manual()
    check_clock()
    with tempfile.TemporaryDirectory() as directory:
        recovered = check_persistence(Path(directory))
    print(json.dumps(dict(ok=True, world=final, coldReplay=True, standaloneReplay=True, automaticClock=True,
                          restartTick=recovered["tick"], restartDeliveries=recovered["delivered"])))
