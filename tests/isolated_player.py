"""Exercise a real Forge window on a newly created, never activated Win32 desktop."""
import argparse
import ctypes as c
from ctypes import wintypes as w
from contextlib import ExitStack, contextmanager
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
import time
import uuid


class Startup(c.Structure):
    _fields_ = [
        ("cb", w.DWORD), ("reserved", w.LPWSTR), ("desktop", w.LPWSTR), ("title", w.LPWSTR),
        ("geometry", w.DWORD * 7), ("flags", w.DWORD), ("show", w.WORD), ("reserved2", w.WORD),
        ("data", w.LPVOID), ("stdin", w.HANDLE), ("stdout", w.HANDLE), ("stderr", w.HANDLE),
        ("attributes", w.LPVOID),  # STARTUPINFOEXW
    ]


class Process(c.Structure):
    _fields_ = [("handle", w.HANDLE), ("thread", w.HANDLE), ("pid", w.DWORD), ("tid", w.DWORD)]


class JobLimits(c.Structure):
    _fields_ = [
        ("limits", c.c_int64 * 2), ("flags", w.DWORD), ("working_set", c.c_size_t * 2),
        ("process_count", w.DWORD), ("affinity", c.c_size_t), ("priorities", w.DWORD * 2),
        ("io_counters", c.c_uint64 * 6), ("memory", c.c_size_t * 4),
    ]


def api(library, name, result, *arguments):
    function = getattr(library, name)
    function.argtypes, function.restype = arguments, result
    return function


def require(value):
    if not value:
        raise c.WinError(c.get_last_error())
    return value


class Desktop:
    def __init__(self, resources, resolution, *, audio_file=None):
        user = c.WinDLL("user32", use_last_error=True)
        kernel = c.WinDLL("kernel32", use_last_error=True)
        self.callback = c.WINFUNCTYPE(w.BOOL, w.HWND, w.LPARAM)
        create = api(user, "CreateDesktopW", w.HANDLE, w.LPCWSTR, w.LPCWSTR, w.LPVOID, w.DWORD, w.DWORD, w.LPVOID)
        close = api(user, "CloseDesktop", w.BOOL, w.HANDLE)
        self.name = "Forge-QA-" + uuid.uuid4().hex
        # Read/write objects, create windows/menus and enumerate. No desktop switch permission.
        self.handle = create(self.name, None, None, 0, 0xC7, None)
        if not self.handle:
            raise RuntimeError(f"CreateDesktopW unavailable. Player not started. {c.WinError(c.get_last_error())}")
        resources.callback(close, self.handle)
        self.enumerate = api(user, "EnumDesktopWindows", w.BOOL, w.HANDLE, self.callback, w.LPARAM)
        self.owner = api(user, "GetWindowThreadProcessId", w.DWORD, w.HWND, c.POINTER(w.DWORD))
        self.visible = api(user, "IsWindowVisible", w.BOOL, w.HWND)
        self.title = api(user, "GetWindowTextW", c.c_int, w.HWND, w.LPWSTR, c.c_int)
        self.rect = api(user, "GetClientRect", w.BOOL, w.HWND, c.POINTER(w.RECT))
        self.post = api(user, "PostMessageW", w.BOOL, w.HWND, w.UINT, w.WPARAM, w.LPARAM)
        self.launch = api(kernel, "CreateProcessW", w.BOOL, w.LPCWSTR, w.LPWSTR, w.LPVOID, w.LPVOID,
                          w.BOOL, w.DWORD, w.LPVOID, w.LPCWSTR, c.POINTER(Startup), c.POINTER(Process))
        self.wait = api(kernel, "WaitForSingleObject", w.DWORD, w.HANDLE, w.DWORD)
        self.exit_code = api(kernel, "GetExitCodeProcess", w.BOOL, w.HANDLE, c.POINTER(w.DWORD))
        self.kill = api(kernel, "TerminateProcess", w.BOOL, w.HANDLE, w.UINT)
        self.suspend = api(kernel, "SuspendThread", w.DWORD, w.HANDLE)
        self.resume = api(kernel, "ResumeThread", w.DWORD, w.HANDLE)
        self.close = api(kernel, "CloseHandle", w.BOOL, w.HANDLE)
        self.init_attrs = api(kernel, "InitializeProcThreadAttributeList", w.BOOL, w.LPVOID, w.DWORD,
                              w.DWORD, c.POINTER(c.c_size_t))
        self.update_attrs = api(kernel, "UpdateProcThreadAttribute", w.BOOL, w.LPVOID, w.DWORD,
                                c.c_size_t, w.LPVOID, c.c_size_t, w.LPVOID, w.LPVOID)
        self.delete_attrs = api(kernel, "DeleteProcThreadAttributeList", None, w.LPVOID)
        self.assign = api(kernel, "AssignProcessToJobObject", w.BOOL, w.HANDLE, w.HANDLE)
        self.job = require(api(kernel, "CreateJobObjectW", w.HANDLE, w.LPVOID, w.LPCWSTR)(None, None))
        resources.callback(self.close, self.job)
        set_job = api(kernel, "SetInformationJobObject", w.BOOL, w.HANDLE, c.c_int, w.LPVOID, w.DWORD)
        limits = JobLimits(flags=0x2000)  # JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
        require(set_job(self.job, 9, c.byref(limits), c.sizeof(limits)))
        environment = dict(os.environ, FORGE_QA_RESOLUTION=resolution, HEALIT_QA_RESOLUTION=resolution,
                           FORGE_QA_SILENT="1", SDL_AUDIODRIVER="dummy", ALSOFT_DRIVERS="null",
                           DOTNET_CLI_TELEMETRY_OPTOUT="1", UseSharedCompilation="false",
                           MSBUILDDISABLENODEREUSE="1")
        if audio_file is not None:
            if not audio_file.is_absolute() or audio_file.exists():
                raise ValueError("Expected a fresh absolute SDL capture path")
            environment.update(SDL_AUDIODRIVER="disk", SDL_DISKAUDIOFILE=str(audio_file))
            environment.pop("FORGE_QA_SILENT")
        self.environment = c.create_unicode_buffer("\0".join(
            f"{k}={v}" for k, v in sorted(environment.items(), key=lambda pair: pair[0].upper())) + "\0")

    @contextmanager
    def process(self, argv):
        import msvcrt
        # Inherit only redirected streams, never a desktop handle from the caller.
        with tempfile.TemporaryFile() as output, open(os.devnull, "rb") as empty, ExitStack() as cleanup:
            info = Process()
            with ExitStack() as launching:
                handles = (w.HANDLE * 2)(msvcrt.get_osfhandle(empty.fileno()), msvcrt.get_osfhandle(output.fileno()))
                for handle in handles:
                    os.set_handle_inheritable(handle, True)
                    launching.callback(os.set_handle_inheritable, handle, False)
                size = c.c_size_t()
                self.init_attrs(None, 1, 0, c.byref(size))
                attrs = c.create_string_buffer(size.value)
                require(self.init_attrs(attrs, 1, 0, c.byref(size)))
                launching.callback(self.delete_attrs, attrs)
                require(self.update_attrs(attrs, 0, 0x20002, handles, c.sizeof(handles), None, None))
                startup = Startup(cb=c.sizeof(Startup), desktop=self.name, flags=subprocess.STARTF_USESTDHANDLES,
                                  stdin=handles[0], stdout=handles[1], stderr=handles[1], attributes=c.addressof(attrs))
                command = c.create_unicode_buffer(subprocess.list2cmdline(argv))
                # CREATE_SUSPENDED lets the job own this process before it can create children.
                flags = subprocess.CREATE_NO_WINDOW | 0x80000 | 0x400 | 0x4
                require(self.launch(str(argv[0]), command, None, None, True, flags, self.environment,
                                    str(Path(argv[0]).parent), c.byref(startup), c.byref(info)))
                cleanup.callback(self.close, info.handle)
                cleanup.callback(self.close, info.thread)
                cleanup.callback(self.stop, info)
                require(self.assign(self.job, info.handle))
                if self.resume(info.thread) == 0xFFFFFFFF:
                    raise c.WinError(c.get_last_error())
            yield info, output

    def click(self, process, hwnd, xy):
        # The private desktop can generate WM_MOUSELEAVE as soon as the player
        # consumes a motion. SDL2 then reports (0,0) for the next button event.
        # Hold only our test child's own UI thread while posting the batch. No
        # synchronous cross-process requests or waits in this interval.
        pid = w.DWORD()
        tid = self.owner(hwnd, c.byref(pid))
        if (pid.value, tid) != (process.pid, process.tid):
            raise RuntimeError("Expected the test player's primary window")
        if self.suspend(process.thread) == 0xFFFFFFFF:
            raise c.WinError(c.get_last_error())
        try:
            require(self.post(hwnd, 0x200, 0, xy))
            require(self.post(hwnd, 0x201, 1, xy))
            require(self.post(hwnd, 0x202, 0, xy))
        finally:
            if self.resume(process.thread) == 0xFFFFFFFF:
                raise c.WinError(c.get_last_error())

    def finished(self, process, ms):
        status = self.wait(process.handle, ms)
        if status not in (0, 258):
            raise c.WinError(c.get_last_error())
        return status == 0

    def stop(self, process):
        if not self.finished(process, 0):
            self.kill(process.handle, 1)
            self.finished(process, 3000)

    def result(self, process, output):
        code = w.DWORD()
        require(self.exit_code(process.handle, c.byref(code)))
        output.seek(0)
        text = output.read().decode("utf-8-sig", "replace").strip()
        if code.value:
            raise RuntimeError(f"Forge exited with {code.value}: {text[-1200:]}")
        return text

    def window(self, process):
        windows = []

        @self.callback
        def find(hwnd, _):
            pid = w.DWORD()
            self.owner(hwnd, c.byref(pid))
            if pid.value == process.pid and self.visible(hwnd):
                title = c.create_unicode_buffer(256)
                if self.title(hwnd, title, len(title)) and title.value.endswith("/  Forge"):
                    windows.append(hwnd)
            return True

        c.set_last_error(0)
        if not self.enumerate(self.handle, find, 0) and c.get_last_error():
            raise c.WinError(c.get_last_error())
        return windows[0] if windows else None

    def size(self, hwnd):
        rect = w.RECT()
        require(self.rect(hwnd, c.byref(rect)))
        return rect.right - rect.left, rect.bottom - rect.top

    def send(self, process, hwnd, key=None):
        if self.finished(process, 0) or self.window(process) != hwnd:
            raise RuntimeError("The test window is no longer owned by this player on the private desktop.")
        if key is None:
            require(self.post(hwnd, 0x10, 0, 0))  # WM_CLOSE
        else:
            scan = {"D": 0x20, "C": 0x2E, "F": 0x21, "G": 0x22, "Z":0x2C, "X":0x2D}[key]
            require(self.post(hwnd, 0x100, ord(key), 1 | (scan << 16)))
            require(self.post(hwnd, 0x101, ord(key), 0xC0000001 | (scan << 16)))

    def click_tab(self, process, hwnd, index):
        if self.finished(process, 0) or self.window(process) != hwnd:
            raise RuntimeError("Lost the isolated window.")
        w, h = self.size(hwnd)
        point = round((449 + 62 * index) * w / 1440) + (round(34 * h / 810) << 16)
        require(self.post(hwnd, 0x201, 1, point))
        require(self.post(hwnd, 0x202, 0, point))

    def inspect(self, exe, flags, expected, branch):
        deadline = time.monotonic() + 6
        while True:
            summary = self.read_world(exe, flags)
            if summary["branch"] == branch and all(summary[k] == value for k, value in expected.items()):
                return summary
            if time.monotonic() >= deadline:
                raise RuntimeError(f"Expected {branch} {expected}, got {summary}")
            time.sleep(.15)

    def read_world(self, exe, flags):
        with self.process([exe, "inspect", "world", "--live", *flags]) as (client, output):
            if not self.finished(client, 10000):
                raise TimeoutError("Live inspection timed out.")
            report = json.loads(self.result(client, output))
        world = report["world"]
        keys = ("tick", "state", "delivered", "carrying", "blockedBy", "courierX", "courierZ")
        summary = {k: world[k] for k in (*keys,"priority","hasBrush","satisfaction","cleaned","score","completed","won","passengers","queued") if k in world}
        summary["branch"] = report["branch"]
        if report["session"] != flags[-1]:
            raise RuntimeError(f"Unexpected live session: {summary}")
        return summary


def run(options):
    if sys.platform != "win32":
        raise RuntimeError("CreateDesktopW unavailable on this system. Player not started.")
    exe = options.exe.resolve(strict=True)
    wanted = options.width, options.height
    if wanted not in ((1920, 1080), (2560, 1440)):
        raise ValueError("Use 1920x1080 or 2560x1440.")
    dev = exe.name.lower() == "forge.exe"
    if not dev and exe.name.lower() != "forgeplayer.exe":
        raise ValueError("Expected forge.exe or ForgePlayer.exe.")
    name = options.session or "qa-" + uuid.uuid4().hex
    flags = []
    if dev:
        project = (options.project or Path(__file__).resolve().parents[1] / "samples/depot").resolve(strict=True)
        if not re.fullmatch(r"[a-zA-Z0-9_-]{1,96}", name) or (project / ".forge/sessions" / name).exists():
            raise ValueError("Use a new session name so this test cannot replace an existing session.")
        flags = ["--project", project, "--session", name]
    elif options.project:
        raise ValueError("ForgePlayer.exe uses its packaged project.")
    result = {"mode": "dev" if dev else "player", "session": name if dev else None, "isolated": True}
    with ExitStack() as resources:
        desk = Desktop(resources, f"{wanted[0]}x{wanted[1]}")
        argv = [exe, "run", *flags] if dev else [exe]
        with desk.process(argv) as (player, output):
            window = None
            try:
                deadline = time.monotonic() + 40
                while time.monotonic() < deadline:
                    if desk.finished(player, 100):
                        raise RuntimeError(f"Player exited before showing its window. {desk.result(player, output)}")
                    window = desk.window(player)
                    if window:
                        break
                if not window:
                    raise TimeoutError("No matching player window on the private desktop.")
                result["client"] = desk.size(window)
                if result["client"] != wanted:
                    raise RuntimeError(f"Actual client area {result['client']}, expected {wanted}.")
                blocked = dict(state="Blocked", blockedBy=18, carrying=True, delivered=0)
                done = dict(state="Delivered", blockedBy=None, carrying=False, delivered=1)
                keys = [("D", 3000, blocked, "A")]
                if dev:
                    keys.append(("F", 250, blocked, "B"))
                keys.append(("C", 4000, done, "B" if dev else "A"))
                if options.cleanup:
                    blocked=dict(state="Choose",hasBrush=True,cleaned=0,tick=56)
                    done=dict(state="Done",cleaned=2,satisfaction=75,tick=280)
                    keys=[("D",4200,blocked,"A")]
                    if dev:
                        keys.append(("F",300,blocked,"B"))
                    keys.append(("G",13000,done,"B" if dev else "A"))
                if options.orbit:
                    blocked=dict(state="Ready",completed=1,score=28,tick=59)
                    done=dict(state="Done",completed=3,score=84,won=True,tick=186)
                    keys=[("X",4200,blocked,"A")]
                    if dev:
                        keys.append(("F",300,blocked,"B"))
                    keys+=[("Z",4500,dict(state="Ready",completed=2,score=58),"B" if dev else "A"),
                           ("C",3300,done,"B" if dev else "A")]
                if options.line:
                    blocked=dict(state="Choice",queued=7,passengers=12,tick=100)
                    done=dict(state="Pier",passengers=26,score=26,tick=300)
                    keys=[("D",6300,blocked,"A")]
                    if dev:
                        keys.append(("F",300,blocked,"B"))
                    keys+=[("X",5300,dict(state="Choice",queued=14,tick=180),"B" if dev else "A"),
                           ("G",7200,done,"B" if dev else "A")]
                for key, delay, expected, branch in keys:
                    desk.send(player, window, key)
                    if desk.finished(player, delay):
                        raise RuntimeError(f"Player exited after {key}. {desk.result(player, output)}")
                    if dev:
                        result[f"after{key}"] = desk.inspect(exe, flags, expected, branch)
                    if desk.window(player) != window or desk.size(window) != wanted:
                        raise RuntimeError(f"Window or client area changed after {key}.")
                if dev:
                    for index, (branch, expected) in enumerate([("A", blocked), ("B", done)]):
                        desk.click_tab(player, window, index)
                        if desk.finished(player, 200):
                            raise RuntimeError("Exited during branch switch.")
                        result["tab" + branch] = desk.inspect(exe, flags, expected, branch)
            finally:
                if window and not desk.finished(player, 0) and desk.window(player) == window:
                    desk.send(player, window)
                    if not desk.finished(player, 8000):
                        raise TimeoutError("Player did not close normally.")
            desk.result(player, output)
    return dict(ok=True, postedKeys=[key for key, *_ in keys], liveVerified=dev, exitCode=0, **result)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", type=Path, required=True)
    parser.add_argument("--project", type=Path)
    parser.add_argument("--width", type=int, required=True)
    parser.add_argument("--height", type=int, required=True)
    parser.add_argument("--session")
    parser.add_argument("--cleanup",action="store_true")
    parser.add_argument("--orbit",action="store_true")
    parser.add_argument("--line",action="store_true")
    try:
        print(json.dumps(run(parser.parse_args())))
    except Exception as error:
        if os.environ.get("FORGE_TRACE") == "1":
            raise
        print(json.dumps(dict(ok=False, error=str(error))), file=sys.stderr)
        sys.exit(1)
