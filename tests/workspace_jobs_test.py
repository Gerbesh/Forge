"""Windows quota, failure and process-tree checks. Only the copied Studio CLI is executed."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0,str(ROOT))
from tools import workspace, workspace_jobs as jobs

CLI = ROOT/"out/Forge-0.2.0/Studio/forge.exe"
if not CLI.is_file():
    CLI = ROOT/"out/cli/forge.exe"


class PolicyTest(unittest.TestCase):
    def test_limit_flags_never_silently_opt_out(self):
        for kwargs in (dict(cpu_percent=0),dict(cpu_percent=101),dict(memory_mib=-2),
                       dict(cpu_seconds=float("nan")),dict(cpu_seconds=0)):
            with self.assertRaises(ValueError):
                workspace.plan_limits(2,"required",**kwargs)
        with self.assertRaises(ValueError):
            workspace.plan_limits(2,"none",cpu_percent=50)
        with patch.object(jobs,"preflight",side_effect=jobs.Unavailable("not supported")):
            for mode in ("required",None):
                with self.assertRaisesRegex(jobs.Unavailable,"not supported"):
                    workspace.plan_limits(2,mode,memory_mib=512)
            parallelism,limits,report = workspace.plan_limits(2,"auto")
            self.assertEqual(parallelism,1)
            self.assertIsNone(limits)
            self.assertEqual(report["fallbackReason"],"not supported")


@unittest.skipUnless(sys.platform=="win32","requires Windows")
class WindowsJobTest(unittest.TestCase):
    def setUp(self):
        (ROOT/".work").mkdir(exist_ok=True)
        directory = tempfile.TemporaryDirectory(dir=ROOT/".work",prefix="job test ")
        self.addCleanup(directory.cleanup)
        self.cwd = Path(directory.name)
        self.env = dict(os.environ, TEMP=directory.name, TMP=directory.name, TMPDIR=directory.name)

    def run_child(self, job, code, timeout=10):
        return job.run([sys.executable,"-I","-S","-B","-c",code],self.cwd,self.env,timeout=timeout)

    def assert_gone(self,pid):
        import _winapi
        try:
            handle = _winapi.OpenProcess(0x00100000,False,pid)  # SYNCHRONIZE
        except OSError as exc:
            self.assertEqual(exc.winerror,87)  # process ID no longer exists
            return
        try:
            self.assertEqual(_winapi.WaitForSingleObject(handle,1000),_winapi.WAIT_OBJECT_0)
        finally:
            _winapi.CloseHandle(handle)

    def test_assignment_denial_before_first_instruction(self):
        marker = self.cwd/"ran"
        with jobs.WindowsJob(jobs.Limits()) as job:
            # Simulate the parent host rejecting child assignment. The real suspended
            # process must be terminated without executing the marker instruction.
            with patch.object(jobs,"assign_job",return_value=0):
                with self.assertRaisesRegex(jobs.Unavailable,"AssignProcess"):
                    self.run_child(job,"open('ran','w').close()")
        self.assertFalse(marker.exists())
        self.assertEqual(job.usage["activeAfterCleanup"],0)

    def test_charge_child_cpu_to_parent_job(self):
        code = ("import sys,subprocess; "
                "subprocess.run([sys.executable,'-I','-S','-c','while True: pass'])")
        with self.assertRaises(jobs.CpuBudgetExceeded):
            with jobs.WindowsJob(jobs.Limits(cpu_seconds=.25)) as job:
                self.run_child(job,code)
        self.assertGreaterEqual(job.usage["userMs"],250)
        self.assertGreaterEqual(job.usage["processes"],2)
        self.assertEqual(job.usage["activeAfterCleanup"],0)

    def test_combined_commit_limit(self):
        request = "bytearray(40<<20)"
        with jobs.WindowsJob(jobs.Limits(memory_mib=64)) as job:
            self.assertEqual(self.run_child(job,request)[0],0)
            script = ("import subprocess,sys; held=bytearray(30<<20); "
                      "p=subprocess.run([sys.executable,'-I','-S','-c','bytearray(40<<20)'],"
                      "capture_output=True); print(p.returncode, b'MemoryError' in p.stderr)")
            code,stdout,stderr,*_ = self.run_child(job,script)
            self.assertEqual(code,0,stderr)
            self.assertEqual(stdout.strip(),b"1 True")
        self.assertGreater(job.usage["peakCommitBytes"],0)
        self.assertEqual(job.usage["activeAfterCleanup"],0)

    def test_cleanup_of_descendants_on_exit_and_timeout(self):
        code = ("import subprocess,sys; "
                "p=subprocess.Popen([sys.executable,'-I','-S','-c','import time; time.sleep(60)']); "
                "open('pid','w').write(str(p.pid))")
        with jobs.WindowsJob(jobs.Limits()) as job:
            self.assertEqual(self.run_child(job,code)[0],0)
        self.assertGreaterEqual(job.usage["activeBeforeCleanup"],1)
        self.assertEqual(job.usage["activeAfterCleanup"],0)
        self.assert_gone(int((self.cwd/"pid").read_text()))
        with self.assertRaises(subprocess.TimeoutExpired):
            with jobs.WindowsJob(jobs.Limits()) as job:
                self.run_child(job,code.replace("'pid'","'pid2'")+"; p.wait()",timeout=1)
        self.assertEqual(job.usage["activeAfterCleanup"],0)
        self.assert_gone(int((self.cwd/"pid2").read_text()))

    def test_owner_crash_closes_last_job_handle(self):
        # A separate controller deliberately skips Python cleanup. Windows must
        # stop its still-running descendant when the last job handle disappears.
        script = """
import sys, os
from pathlib import Path
sys.path.insert(0,sys.argv[1])
from tools.workspace_jobs import WindowsJob, Limits, Accounting, ACCOUNTING
child = "import sys,subprocess; print(subprocess.Popen([sys.executable,'-I','-S','-c','import time; time.sleep(8)']).pid)"
with WindowsJob(Limits()) as job:
    code,out,err,*_ = job.run([sys.executable,"-I","-S","-c",child],Path.cwd(),dict(os.environ))
    if code or job._query(ACCOUNTING,Accounting).active == 0:
        raise RuntimeError(err)
    Path('orphan.pid').write_bytes(out)
    os._exit(29)
"""
        result = subprocess.run([sys.executable,"-I","-S","-B","-c",script,str(ROOT)],
                                cwd=self.cwd, env=self.env, capture_output=True, timeout=15,
                                creationflags=subprocess.CREATE_NO_WINDOW)
        self.assertEqual(result.returncode,29,result.stderr)
        self.assert_gone(int((self.cwd/"orphan.pid").read_text()))

    def test_depot_with_real_jobs(self):
        target = self.cwd/"Studio"
        shutil.copytree(CLI.parent,target,ignore=shutil.ignore_patterns(".forge","dist","bin","obj","*.pdb"))
        team = self.cwd/"team"
        exe = target/CLI.name
        workspace.create(target/"templates/depot",team,["red","blue"])

        def run(*options,expected=0):
            result = subprocess.run([sys.executable,"-B",ROOT/"tools/workspace.py","probe",
                                     "--workspace",team,"--cli",exe,*options],
                                    cwd=self.cwd, capture_output=True, timeout=240,
                                    creationflags=subprocess.CREATE_NO_WINDOW)
            self.assertEqual(result.returncode,expected,(result.stdout[:1200],result.stderr[:500]))
            return json.loads(result.stdout)

        parallel = run("--isolation","required","--memory-mib","2048","--cpu-percent","25","--cpu-seconds","60")
        self.assertGreater(parallel["overlapMs"],0)
        self.assertEqual(len({s["pid"] for s in parallel["sessions"]}),2)
        serial = run("--isolation","auto","--jobs","1")
        self.assertEqual((serial["overlapMs"],serial["queued"]),(0,1))
        hashes = set()
        for report in (parallel,serial):
            self.assertTrue(report["hardLimits"])
            self.assertEqual(report["isolation"]["backend"],"windows-job")
            self.assertFalse(report["isolation"]["gpuLimit"])
            for session in report["sessions"]:
                self.assertTrue(session["replay"])
                self.assertEqual(session["state"],"Blocked")
                hashes.add(session["hash"])
                usage = session["usage"]
                self.assertEqual(usage["activeAfterCleanup"],0)
                self.assertGreater(usage["userMs"],0)
                self.assertGreater(usage["peakCommitBytes"],0)
                self.assertEqual([c["command"] for c in usage["calls"]],["validate","command","simulate","replay"])
                self.assertEqual(usage["calls"][2]["pid"],session["pid"])
                self.assert_gone(session["pid"])
        self.assertEqual(len(hashes),1)
        # A real runtime refusal never downgrades to an unlimited retry.
        failed = run("--isolation","auto","--cpu-seconds",".01","--jobs","1",expected=1)
        self.assertIn("CPU budget",failed["error"])
        self.assertEqual(failed["usage"]["activeAfterCleanup"],0)
        with patch.object(jobs,"preflight",side_effect=jobs.Unavailable("simulated host denial")):
            with self.assertRaises(jobs.Unavailable):
                workspace.probe(team,exe,isolation="required")
            queued = workspace.probe(team,exe,isolation="auto")
        self.assertEqual((queued["parallelism"],queued["queued"],queued["overlapMs"]),(1,1,0))
        self.assertFalse(queued["hardLimits"])
        self.assertEqual(queued["isolation"]["fallbackReason"],"simulated host denial")
        self.assertEqual({s["hash"] for s in queued["sessions"]},hashes)
        print(json.dumps(dict(overlapMs=parallel["overlapMs"],hash=hashes.pop(),
                              sessions=[{k:v for k,v in s["usage"].items() if k!="calls"}
                                        for s in parallel["sessions"]])))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(add_help=False)
    parser.add_argument("--cli",type=Path)
    args,remaining = parser.parse_known_args()
    if args.cli:
        CLI = args.cli.resolve(strict=True)
    unittest.main(argv=[sys.argv[0],*remaining])
