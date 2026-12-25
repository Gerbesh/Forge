"""Scheduler policy, real Studio comparison, and isolated smoke test outside the repository."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import threading
import unittest
from types import SimpleNamespace
from unittest.mock import patch

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0,str(ROOT))
from tools import scheduler as sched

STUDIO = ROOT/"out/Forge-0.4.0/Studio"


class SchedulerTest(unittest.TestCase):
    def test_fifo_gpu_and_cpu_can_pass_waiter(self):
        tasks = sched.task_list(None,121)
        cpu = threading.Event()
        lock = threading.Lock()
        log = []
        def execute(task,stop,origin):
            name = task["id"]
            with lock:
                log.append(("start",name))
            if name=="render1920":
                if not cpu.wait(5):
                    raise TimeoutError("queued renderer blocked CPU slot")
            elif task["kind"]!="render":
                cpu.set()
            with lock:
                log.append(("end",name))
            return {}
        batch = sched.dispatch(tasks,2,execute)
        self.assertEqual(batch["status"],"ok")
        self.assertEqual(batch["tasks"][1]["waitReason"],"gpu")
        self.assertLess(log.index(("start","simulation")),log.index(("end","render1920")))
        self.assertLess(log.index(("end","render1920")),log.index(("start","render2560")))

    def test_cancel_pending_after_failure(self):
        tasks = sched.task_list(None,121)
        def fail(*args):
            raise RuntimeError("intentional failure")
        report = sched.dispatch(tasks,1,fail)
        self.assertEqual(report["status"],"error")
        self.assertEqual([x["status"] for x in report["tasks"]],["error"]+3*["cancelled"])

    def test_quota_failures(self):
        args = argparse.Namespace(jobs=3,repeats=1,gpu_percent=25,vram_mib=1024,gpu_policy="required",
                                  isolation="required",cpu_percent=25,cpu_seconds=120,memory_mib=2048)
        with self.assertRaisesRegex(ValueError,"GPU"):
            sched.policy(args)
        args.gpu_policy = "queue"
        with patch.object(sched.jobs,"preflight",side_effect=sched.jobs.Unavailable("host denied")):
            with self.assertRaises(sched.jobs.Unavailable):
                sched.policy(args)
            args.isolation = "auto"
            workers,limits,resource = sched.policy(args)
            self.assertEqual(workers,1)
            self.assertIsNone(limits)
            self.assertFalse(resource["hardCpuMemoryLimits"])
            self.assertEqual(resource["windows"]["fallbackReason"],"host denied")
            self.assertFalse(resource["gpu"]["hardGpuLimit"])
            self.assertFalse(resource["gpu"]["hardVramLimit"])

    def test_task_validation_and_overlap(self):
        check = lambda *rows:sched.task_list(dict(schema=1,tasks=list(rows)),121)
        self.assertEqual(check(dict(id="a",kind="simulate",steps=350))[0]["steps"],350)
        for bad in (dict(id="..",kind="simulate"),dict(id="a",kind="run"),
                    dict(id="a",kind="ui-check",args=["run"]),dict(id="a",kind="render",frames=120),
                    dict(id="a",kind="render",width=1280,height=720),dict(id="a",kind="simulate",passes=True)):
            with self.assertRaises(ValueError):
                check(bad)
        with self.assertRaises(ValueError):
            check(dict(id="Test",kind="simulate"),dict(id="test",kind="ui-check"))
        self.assertEqual(sched.intersection([(0,2),(4,7)],[(1,3),(5,8)]),[(1,2),(5,7)])

    @unittest.skipUnless(sys.platform=="win32","requires Windows")
    def test_real_serial_fallback_with_unavailable_host(self):
        with tempfile.TemporaryDirectory() as tmp:
            plan = Path(tmp)/"jobs.json"
            plan.write_text(json.dumps(dict(schema=1,tasks=[dict(id="check",kind="ui-check"),
                                                           dict(id="sim",kind="simulate",steps=121)])))
            options = SimpleNamespace(studio=STUDIO,jobs=3,frames=121,plan=plan,repeats=1,
                                      gpu_percent=None,vram_mib=None,gpu_policy="queue",
                                      isolation="auto",cpu_percent=25,cpu_seconds=120,memory_mib=2048)
            with patch.object(sched.jobs,"preflight",side_effect=sched.jobs.Unavailable("simulated denial")):
                report = sched.schedule(options)
            self.assertEqual(report["status"],"ok")
            self.assertEqual(report["resources"]["windows"]["fallbackReason"],"simulated denial")
            self.assertIsNone(report["comparison"])
            a,b = report["batches"][0]["tasks"]
            self.assertEqual(b["waitReason"],"worker")
            self.assertLessEqual(a["finishedMs"],b["startedMs"])
            self.assertIsNone(b["usage"])
            self.assertEqual(b["calls"][0]["result"]["steps"],121)

    @unittest.skipUnless(sys.platform=="win32","requires Windows")
    def test_real_studio_from_standalone_directory(self):
        with tempfile.TemporaryDirectory(prefix="Forge планировщик ") as tmp:
            path = Path(tmp)
            for name in ("scheduler.py","workspace.py","workspace_jobs.py"):
                shutil.copyfile(ROOT/"tools"/name,path/name)
            env = dict(os.environ)
            env.pop("PYTHONPATH",None)

            def invoke(*args,status=0):
                p = subprocess.run([sys.executable,"-B","scheduler.py","--studio",STUDIO,*args],cwd=path,
                                   capture_output=True,timeout=300,creationflags=subprocess.CREATE_NO_WINDOW,env=env)
                self.assertEqual(p.returncode,status,(p.stdout[:800],p.stderr[:500]))
                self.assertFalse(p.stderr,p.stderr)
                return json.loads(p.stdout)

            self.assertIn("GPU",invoke("--gpu-policy","required",status=1)["error"])
            plan = dict(schema=1,tasks=[dict(id="one",kind="simulate"),dict(id="two",kind="ui-check")])
            (path/"plan.json").write_text(json.dumps(plan))
            failure = invoke("--plan","plan.json","--cpu-seconds",".01","--jobs","1",status=1)
            failed,skipped = failure["preparation"]["tasks"]
            self.assertEqual((failed["status"],skipped["status"]),("error","cancelled"))
            self.assertEqual(failed["usage"]["activeAfterCleanup"],0)
            summary = invoke("--frames","125","--repeats","1","--gpu-percent","40","--vram-mib","768",
                             "--out","comparison.json")
            self.assertEqual(summary["status"],"ok")
            report_path = path/"comparison.json"
            self.assertIn("already exists",invoke("--out","comparison.json",status=1)["error"])
            report = json.loads(report_path.read_bytes())
            self.assertEqual(report["resources"]["windows"]["backend"],"windows-job")
            self.assertFalse(report["resources"]["gpu"]["hardVramLimit"])
            solo,mixed = report["batches"]
            self.assertEqual([solo["mode"],mixed["mode"]],["solo","mixed"])
            self.assertEqual(len(mixed["tasks"]),4)
            for batch in (solo,mixed):
                front,queued = batch["tasks"][:2]
                self.assertLessEqual(front["finishedMs"],queued["startedMs"])
                self.assertEqual(queued["waitReason"],"gpu")
                for renderer in (front,queued):
                    memory = renderer["calls"][0]["result"]["gpuMemory"]
                    if memory["samples"]:
                        self.assertGreaterEqual(memory["peakDedicatedBytes"],0)
                        self.assertGreaterEqual(memory["peakSharedBytes"],0)
                    else:
                        self.assertIn("unavailable",memory)
                for task in batch["tasks"]:
                    self.assertGreater(task["usage"]["peakCommitBytes"],0)
                    self.assertEqual(task["usage"]["activeAfterCleanup"],0)
            self.assertTrue(all(t["threeProcessOverlapMs"]>0 for t in mixed["tasks"][:2]))
            self.assertEqual(len(report["comparison"]),2)
            for item,size in zip(report["comparison"],sched.SIZES):
                self.assertEqual((item["width"],item["height"]),size)
                for mode in ("solo","mixed"):
                    self.assertGreater(item[mode]["fps"],0)
                    self.assertGreaterEqual(item[mode]["frameP95Ms"],item[mode]["frameMedianMs"])
            print(json.dumps(dict(device=report["device"],overlapMs=[r["threeProcessOverlapMs"]
                             for r in mixed["tasks"][:2]],queuedMs=mixed["tasks"][1]["queueMs"])))


if __name__=="__main__":
    parser = argparse.ArgumentParser(add_help=False)
    parser.add_argument("--studio",type=Path)
    args,remaining = parser.parse_known_args()
    if args.studio:
        STUDIO = args.studio.resolve(strict=True)
    unittest.main(argv=[sys.argv[0],*remaining])
