"""One Windows job for each agent's CLI commands, including their descendants."""
import ctypes as ct
from dataclasses import dataclass
import math
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import time


@dataclass(frozen=True)
class Limits:
    cpu_percent: int = 25
    cpu_seconds: float = 60
    memory_mib: int = 2048

    def __post_init__(self):
        if not 1 <= self.cpu_percent <= 100:
            raise ValueError("cpu-percent must be between 1 and 100")
        if not .01 <= self.cpu_seconds <= 86400:
            raise ValueError("cpu-seconds must be between 0.01 and 86400")
        if not 1 <= self.memory_mib <= 1048576:
            raise ValueError("memory-mib must be between 1 and 1048576")

    def report(self):
        return dict(cpuPercent=self.cpu_percent, userCpuSeconds=self.cpu_seconds,
                    committedMemoryMiB=self.memory_mib)


class Unavailable(RuntimeError):
    """The host cannot establish a requested job before the session starts."""


class CpuBudgetExceeded(RuntimeError):
    """The cumulative job user time budget ran out."""


DWORD = ct.c_uint32
SIZE_T = ct.c_size_t
I64 = ct.c_int64
HANDLE = ct.c_void_p
ACCOUNTING = 1  # JOBOBJECTINFOCLASS
EXTENDED_LIMITS = 9
CPU_RATE_CONTROL = 15
JOB_TIME = 0x4
JOB_MEMORY = 0x200
KILL_ON_JOB_CLOSE = 0x2000
ENABLE_HARD_CAP = 0x1 | 0x4
CREATE_SUSPENDED = 0x4


class BasicLimits(ct.Structure):
    _fields_ = [
        ("process_time", I64), ("job_time", I64), ("flags", DWORD),
        ("min_working_set", SIZE_T), ("max_working_set", SIZE_T),
        ("process_limit", DWORD), ("affinity", SIZE_T), ("priority", DWORD),
        ("scheduling", DWORD),
    ]


class ExtendedLimits(ct.Structure):
    _fields_ = [
        ("basic", BasicLimits), ("io_counters", ct.c_uint64 * 6),
        ("process_memory", SIZE_T), ("job_memory", SIZE_T),
        ("peak_process_memory", SIZE_T), ("peak_job_memory", SIZE_T),
    ]


class CpuRate(ct.Structure):
    _fields_ = [("flags", DWORD), ("rate", DWORD)]


class Accounting(ct.Structure):
    _fields_ = [
        ("user", I64), ("kernel", I64), ("period_user", I64), ("period_kernel", I64),
        ("faults", DWORD), ("total", DWORD), ("active", DWORD), ("terminated", DWORD),
    ]


if sys.platform == "win32":
    import _winapi
    import msvcrt

    kernel = ct.WinDLL("kernel32", use_last_error=True)

    def bind(name, result, *args):
        fn = getattr(kernel, name)
        fn.argtypes = args
        fn.restype = result
        return fn

    create_job = bind("CreateJobObjectW", HANDLE, ct.c_void_p, ct.c_wchar_p)
    assign_job = bind("AssignProcessToJobObject", ct.c_int, HANDLE, HANDLE)
    terminate_job = bind("TerminateJobObject", ct.c_int, HANDLE, DWORD)
    set_info = bind("SetInformationJobObject", ct.c_int, HANDLE, ct.c_int, ct.c_void_p, DWORD)
    get_info = bind("QueryInformationJobObject", ct.c_int, HANDLE, ct.c_int, ct.c_void_p,
                    DWORD, ct.c_void_p)
    resume = bind("ResumeThread", DWORD, HANDLE)


def check(ok, operation):
    if not ok:
        raise Unavailable(f"{operation}: {ct.WinError(ct.get_last_error())}")


class WindowsJob:
    def __init__(self, limits):
        self.limits = limits
        self.handle = None
        self.usage = {}
        self.calls = []

    def _query(self, kind, structure):
        data = structure()
        check(get_info(self.handle,kind,ct.byref(data),ct.sizeof(data),None), "QueryInformationJobObject")
        return data

    def _set(self, kind, data):
        check(set_info(self.handle,kind,ct.byref(data),ct.sizeof(data)), f"SetInformationJobObject({kind})")

    def __enter__(self):
        if sys.platform != "win32" or ct.sizeof(HANDLE) != 8:
            raise Unavailable("Windows Job Objects require 64-bit Windows and 64-bit CPython")
        self.handle = create_job(None,None)
        check(self.handle, "CreateJobObjectW")
        try:
            settings = ExtendedLimits()
            settings.basic.flags = KILL_ON_JOB_CLOSE | JOB_MEMORY | JOB_TIME
            settings.basic.job_time = round(self.limits.cpu_seconds * 10_000_000)
            settings.job_memory = self.limits.memory_mib << 20
            self._set(EXTENDED_LIMITS,settings)
            rate = CpuRate(ENABLE_HARD_CAP,self.limits.cpu_percent * 100)
            self._set(CPU_RATE_CONTROL,rate)
            # Only claim hard limits after reading back the effective settings.
            actual = self._query(EXTENDED_LIMITS,ExtendedLimits)
            cap = self._query(CPU_RATE_CONTROL,CpuRate)
            if (actual.basic.flags & settings.basic.flags != settings.basic.flags
                    or actual.basic.job_time != settings.basic.job_time
                    or actual.job_memory != settings.job_memory
                    or cap.flags & rate.flags != rate.flags or cap.rate != rate.rate):
                raise Unavailable("job limits failed verification")
            self.started = time.monotonic_ns()
            return self
        except BaseException:
            _winapi.CloseHandle(self.handle)
            self.handle = None
            raise

    def _stop(self):
        active = self._query(ACCOUNTING,Accounting).active
        if active:
            check(terminate_job(self.handle,1),"TerminateJobObject")
            until = time.monotonic() + 5
            while self._query(ACCOUNTING,Accounting).active:
                if time.monotonic() > until:
                    raise TimeoutError("job still has active processes after termination")
                time.sleep(.01)
        return active

    def _wait(self, process, args, timeout):
        # PerJobUserTimeLimit is checked asynchronously by Windows. Poll charged
        # user time as well, so small budgets need not wait for an OS quota sweep.
        deadline = time.monotonic() + timeout
        while True:
            remaining = deadline - time.monotonic()
            if remaining <= 0:
                raise subprocess.TimeoutExpired(args,timeout)
            status = _winapi.WaitForSingleObject(process,min(50,math.ceil(remaining*1000)))
            used = self._query(ACCOUNTING,Accounting).user / 10_000_000
            if used >= self.limits.cpu_seconds:
                raise CpuBudgetExceeded(f"agent user CPU budget reached: {used:.4f}s "
                                        f"of {self.limits.cpu_seconds}s in {args[1]}")
            if status == _winapi.WAIT_OBJECT_0:
                return
            if status != _winapi.WAIT_TIMEOUT:
                raise OSError(f"unexpected wait status {status}")

    def __exit__(self, exc_type, exc, traceback):
        try:
            outstanding = self._stop()
            count = self._query(ACCOUNTING,Accounting)
            peak = self._query(EXTENDED_LIMITS,ExtendedLimits).peak_job_memory
            elapsed = (time.monotonic_ns() - self.started) / 1e6
            total = (count.user + count.kernel) / 1e4
            self.usage.update(userMs=count.user/1e4, kernelMs=count.kernel/1e4,
                              wallMs=elapsed, averageCores=total/max(.001,elapsed),
                              peakCommitBytes=peak, processes=count.total, activeAfterCleanup=count.active,
                              activeBeforeCleanup=outstanding, calls=self.calls)
            if exc is not None:
                exc.job_usage = self.usage
        finally:
            _winapi.CloseHandle(self.handle)
            self.handle = None

    def _spawn(self, args, cwd, env, streams):
        # _winapi retains the primary thread handle, unlike subprocess.Popen. The child's
        # first instruction runs only after assignment. Whitelist its three standard handles.
        handles = [msvcrt.get_osfhandle(file.fileno()) for file in streams]
        start = subprocess.STARTUPINFO(dwFlags=subprocess.STARTF_USESTDHANDLES,
                                      hStdInput=handles[0],hStdOutput=handles[1],hStdError=handles[2],
                                      lpAttributeList={"handle_list":handles})
        try:
            for h in handles:
                os.set_handle_inheritable(h,True)
            return _winapi.CreateProcess(str(args[0]),subprocess.list2cmdline(args),None,None,True,
                                        subprocess.CREATE_NO_WINDOW | CREATE_SUSPENDED,env,str(cwd),start)
        finally:
            for h in handles:
                os.set_handle_inheritable(h,False)

    def run(self, args, cwd, env, *, timeout=120, gate=None, attach_only=False):
        """Return (exit code, out, err, pid, start ns, end ns). Kill the tree on failure."""
        before = self._query(ACCOUNTING,Accounting)
        temp = env.get("TEMP") if env else None
        with (open(os.devnull,"rb") as stdin, tempfile.TemporaryFile(dir=temp) as stdout,
              tempfile.TemporaryFile(dir=temp) as stderr):
            process, thread, pid, _ = self._spawn(args,cwd,env,(stdin,stdout,stderr))
            assigned, started, code = False, None, None
            try:
                check(assign_job(self.handle,process),"AssignProcessToJobObject")
                assigned = True
                if attach_only:
                    self._stop()
                    return
                started = time.monotonic_ns()
                check(resume(thread) == 1,"ResumeThread")
                if gate is not None:
                    gate.wait()
                    if _winapi.WaitForSingleObject(process,0) != _winapi.WAIT_TIMEOUT:
                        raise RuntimeError("simulation finished before parallel probe")
                self._wait(process,args,timeout)
                ended = time.monotonic_ns()
                code = _winapi.GetExitCodeProcess(process)
            except BaseException:
                if assigned:
                    self._stop()
                elif _winapi.WaitForSingleObject(process,0) == _winapi.WAIT_TIMEOUT:
                    _winapi.TerminateProcess(process,1)
                    if _winapi.WaitForSingleObject(process,5000) != _winapi.WAIT_OBJECT_0:
                        raise TimeoutError("failed to terminate suspended process")
                raise
            finally:
                _winapi.CloseHandle(thread)
                _winapi.CloseHandle(process)
                if started is not None:
                    count = self._query(ACCOUNTING,Accounting)
                    self.calls.append(dict(command=str(args[1]),pid=pid,
                                           wallMs=(time.monotonic_ns()-started)/1e6,
                                           userMs=(count.user-before.user)/1e4,
                                           kernelMs=(count.kernel-before.kernel)/1e4,
                                           processes=count.total-before.total,exitCode=code))
            stdout.seek(0)
            stderr.seek(0)
            return code,stdout.read(),stderr.read(),pid,started,ended


def preflight(limits):
    # Check nesting under the current host's job without running any user project code.
    try:
        with WindowsJob(limits) as job:
            job.run([sys.executable,"-I","-S","-c","pass"],Path.cwd(),dict(os.environ),attach_only=True)
    except OSError as exc:
        raise Unavailable(f"Windows job preflight failed: {exc}") from exc
