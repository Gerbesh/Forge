"""Schedule isolated Forge Studio tasks or compare solo and mixed offscreen renders."""
import argparse
import ctypes as ct
from concurrent.futures import FIRST_COMPLETED, ThreadPoolExecutor, wait
from contextlib import nullcontext
from datetime import datetime, timezone
import os
from pathlib import Path
import shutil
import statistics
import subprocess
import sys
import tempfile
import threading
import time
import uuid

if __package__:
    from . import workspace as ws, workspace_jobs as jobs
else:
    import workspace as ws
    import workspace_jobs as jobs

require = ws.require
CYCLE = 120
SIZES = ((1920,1080),(2560,1440))


def task_list(plan, frames):
    if plan is None:
        rows = [dict(id=f"render{w}",kind="render",width=w,height=h,frames=frames) for w,h in SIZES]
        rows.extend([dict(id="simulation",kind="simulate"),dict(id="interface",kind="ui-check")])
    else:
        require(isinstance(plan,dict) and set(plan)=={"schema","tasks"} and type(plan["schema"]) is int
                and plan["schema"]==1, "expected schema 1 and tasks")
        rows = plan["tasks"]
    require(isinstance(rows,list) and 1 <= len(rows) <= 64, "expected 1..64 tasks")
    result = []
    for row in rows:
        require(isinstance(row,dict) and {"kind","id"} <= row.keys(),"task requires kind and id")
        task = dict(row)
        allowed = {"kind","id","passes"}
        kind = task["kind"]
        require(kind in ("render","simulate","ui-check"), "unsupported task kind")
        runs = task.setdefault("passes",1)
        require(type(runs) is int and 1 <= runs <= 100, "expected 1..100 passes")
        if kind == "render":
            allowed.update(("width","height","frames"))
            w,h = task.setdefault("width",1920),task.setdefault("height",1080)
            require(type(w) is int and type(h) is int and 1920 <= w <= 3840 and 9*w == 16*h,
                    "render size must be 16:9, 1920x1080 to 3840x2160")
            count = task.setdefault("frames",frames)
            require(type(count) is int and CYCLE < count <= 2400, "expected 121..2400 frames")
        elif kind == "simulate":
            allowed.add("steps")
            steps = task.setdefault("steps",48000)
            require(type(steps) is int and CYCLE < steps <= 250000,"expected 121..250000 steps")
        require(task.keys() <= allowed, f"unknown fields for {kind}")
        result.append(task)
    names = [t["id"] for t in result]
    ws.check_names(agent_names(names))
    return result


def agent_names(names):
    if len(names)>1:
        return names
    return names+["reserve2" if str(names[0]).lower()=="reserve" else "reserve"]


def policy(options):
    require(1 <= options.jobs <= 16,"expected 1..16 workers")
    require(1 <= options.repeats <= 10,"expected 1..10 repeats")
    require(options.gpu_percent is None or 1 <= options.gpu_percent <= 100,"invalid GPU percent")
    require(options.vram_mib is None or options.vram_mib > 0,"invalid VRAM quota")
    reason = "This scheduler has no Windows GPU or VRAM hard quota backend"
    require(options.gpu_policy != "required",reason)
    workers,limits,windows = ws.plan_limits(options.jobs,options.isolation,
        cpu_percent=options.cpu_percent,cpu_seconds=options.cpu_seconds,memory_mib=options.memory_mib)
    return workers,limits,dict(workers=workers,windows=windows,hardCpuMemoryLimits=limits is not None,
        gpu=dict(policy="queue",concurrency=1,scope="this scheduler",hardGpuLimit=False,hardVramLimit=False,
                 requestedPercent=options.gpu_percent,requestedVramMiB=options.vram_mib,reason=reason))


def dispatch(tasks, workers, execute, sustain=False):
    """FIFO per device. A GPU waiter cannot consume a free CPU worker."""
    origin = time.monotonic_ns()
    now = lambda: round((time.monotonic_ns()-origin)/1e6,3)
    pending, running, results = list(tasks),{},[]
    gpu_left = sum(t["kind"]=="render" for t in tasks)
    stop = threading.Event()
    if not gpu_left or not sustain:
        stop.set()

    def invoke(task, reason):
        begin = now()
        try:
            data = execute(task,stop,origin)
            entry = dict(status="ok",**data)
        except Exception as exc:
            entry = dict(status="error",error=str(exc),usage=getattr(exc,"job_usage",None))
        return dict(**entry,task=task,waitReason=reason,startedMs=begin,queueMs=begin,finishedMs=now())

    reasons = {}
    with ThreadPoolExecutor(max_workers=workers) as pool:
        try:
            while pending or running:
                busy = any(t["kind"]=="render" for t in running.values())
                for task in pending.copy():
                    if busy and task["kind"]=="render":
                        reasons[task["id"]] = "gpu"
                        continue
                    if len(running) >= workers:
                        reasons.setdefault(task["id"],"worker")
                        continue
                    pending.remove(task)
                    running[pool.submit(invoke,task,reasons.get(task["id"]))] = task
                    busy |= task["kind"]=="render"
                done,_ = wait(running, return_when=FIRST_COMPLETED)
                for future in done:
                    task = running.pop(future)
                    result = future.result()
                    results.append(result)
                    if task["kind"]=="render":
                        gpu_left -= 1
                    if not gpu_left or result["status"]=="error":
                        stop.set()
                    if result["status"]=="error":
                        results.extend(dict(task=t,status="cancelled",cause=task["id"]) for t in pending)
                        pending.clear()
        finally:
            stop.set()
    order = [t["id"] for t in tasks]
    results.sort(key=lambda r:order.index(r["task"]["id"]))
    return dict(status="ok" if all(r["status"]=="ok" for r in results) else "error",
                workers=workers,elapsedMs=now(),tasks=results)


def arguments(task):
    kind = task["kind"]
    if kind in ("validate","ui-check"):
        return [kind]
    args = ["benchmark","--scenario","delivery"]
    if kind == "simulate":
        return args+["--record","--frames",str(task["steps"])]
    return args+["--render","--frames",str(task["frames"]),
                 "--width",str(task["width"]),"--height",str(task["height"])]


def metrics(task,report):
    kind = task["kind"]
    if kind == "validate":
        require(report["entities"] > 0, "empty project")
        return dict(entities=report["entities"])
    if kind == "ui-check":
        require(report["ok"] and set(report["locales"])=={"ru","en"},"UI validation failed")
        return dict(screen=report["screen"],locales=report["locales"])
    render = kind == "render"
    require(report["scenario"]=="delivery" and report["mode"]==("render" if render else "headless")
            and report["steps"]==task["frames" if render else "steps"]
            and report["record"]== (not render) and report["loops"]>0
            and report["cycleHash"] and report["finalHash"], "invalid benchmark or missing cycle")
    if render:
        require(report["width"]==task["width"] and report["height"]==task["height"]
                and report["fps"]>0 and report["device"], "unexpected resolution or device")
    return {k:report[k] for k in ("steps","stepsPerSecond","elapsedSeconds","loops","fps","width","height",
           "wallMs","gpuMs","processCpuMsPerStep","peakWorkingSetBytes","contract","cycleHash","finalHash","device")}


class GpuMemory:
    """Best-effort PDH samples for the renderer PID. No other PID is recorded."""
    class Item(ct.Structure):
        # PDH_FMT_COUNTERVALUE_ITEM_W with the PDH_FMT_LARGE union member.
        _fields_ = [("name",ct.c_wchar_p),("status",ct.c_uint32),("bytes",ct.c_int64)]

    def __init__(self):
        self.query = ct.c_void_p()
        self.counters = {}
        self.values = []
        self.error = None
        self.stop = threading.Event()

    @staticmethod
    def check(code):
        if code:
            raise OSError(f"PDH status 0x{code & 0xffffffff:08x}")

    def _value(self, counter, prefix):
        query = self.pdh.PdhGetFormattedCounterArrayW
        size,count = ct.c_uint32(),ct.c_uint32()
        ret = query(counter,0x400,ct.byref(size),ct.byref(count),None)
        if ret & 0xffffffff != 0x800007d2:  # PDH_MORE_DATA
            self.check(ret)
            return None
        buffer = ct.create_string_buffer(size.value)
        self.check(query(counter,0x400,ct.byref(size),ct.byref(count),buffer))
        rows = (self.Item * count.value).from_buffer(buffer)
        values = [i.bytes for i in rows if i.status in (0,1) and i.name and i.name.startswith(prefix)]
        return sum(values) if values else None

    def watch(self,pid):
        try:
            self.pdh = ct.WinDLL("pdh")
            self.check(self.pdh.PdhOpenQueryW(None,0,ct.byref(self.query)))
            for name in ("Dedicated","Shared"):
                h = ct.c_void_p()
                path = f"\\GPU Process Memory(*)\\{name} Usage"
                self.check(self.pdh.PdhAddEnglishCounterW(self.query,path,0,ct.byref(h)))
                self.counters[name] = h
            while not self.stop.wait(.15):
                try:
                    self.check(self.pdh.PdhCollectQueryData(self.query))
                    row = [self._value(counter,f"pid_{pid}_") for counter in self.counters.values()]
                    if None not in row:
                        self.values.append(row)
                except OSError as exc:
                    # The instance set can change between the size and data calls.
                    self.error = str(exc)
        except (OSError,ValueError,AttributeError) as exc:
            self.error = str(exc)
        finally:
            if self.query.value:
                self.pdh.PdhCloseQuery(self.query)

    def report(self):
        if not self.values:
            return dict(samples=0,unavailable=self.error or "no matching PDH samples")
        return dict(samples=len(self.values),peakDedicatedBytes=max(x for x,_ in self.values),
                    peakSharedBytes=max(y for _,y in self.values))


class RenderJob(jobs.WindowsJob):
    def _wait(self,process,args,timeout):
        if "--render" not in args:
            return super()._wait(process,args,timeout)
        pid = ct.windll.kernel32.GetProcessId(ct.c_void_p(process))
        reader = GpuMemory()
        watcher = threading.Thread(target=reader.watch,args=(pid,),daemon=True)
        watcher.start()
        try:
            super()._wait(process,args,timeout)
        finally:
            reader.stop.set()
            watcher.join()
            self.gpu_memory = reader.report()


def runner(cli, folder, limits):
    def execute(task, stop, origin):
        root = folder/"agents"/task["id"]
        session = "sched"+uuid.uuid4().hex[:16]
        command = [cli,*arguments(task),"--project",root,"--session",session]
        calls = []
        with (tempfile.TemporaryDirectory(dir=folder,prefix="tmp-") as tmp,
              (RenderJob(limits) if limits else nullcontext()) as job):
            env = dict(os.environ,TEMP=tmp,TMP=tmp,TMPDIR=tmp,DOTNET_CLI_TELEMETRY_OPTOUT="1",
                       DOTNET_CLI_USE_MSBUILD_SERVER="0",MSBUILDDISABLENODEREUSE="1",UseSharedCompilation="false",
                       HEALIT_QA_RESOLUTION=f"{task.get('width',1920)}x{task.get('height',1080)}")
            while len(calls)<task["passes"] or (task["kind"]!="render" and not stop.is_set()):
                require(len(calls)<1000,"background task exceeded 1000 invocations")
                if job:
                    code,out,err,pid,start,finish = job.run(command,root,env,timeout=180)
                    begin,end = (start-origin)/1e6,(finish-origin)/1e6
                else:
                    begin = (time.monotonic_ns()-origin)/1e6
                    with subprocess.Popen(command,cwd=root,env=env,stdout=subprocess.PIPE,stderr=subprocess.PIPE,
                                          creationflags=getattr(subprocess,"CREATE_NO_WINDOW",0)) as process:
                        try:
                            out,err = process.communicate(timeout=180)
                        except BaseException:
                            process.kill()
                            process.communicate()
                            raise
                        pid,code = process.pid,process.returncode
                    end = (time.monotonic_ns()-origin)/1e6
                require(not code,f"{task['id']} exit {code}: {(out+err)[:1024].decode('utf-8','replace')}")
                values = metrics(task,ws.parse(out))
                if task["kind"]=="render":
                    values["gpuMemory"] = job.gpu_memory if job else dict(samples=0,unavailable="plain process")
                calls.append(dict(pid=pid,startMs=round(begin,3),endMs=round(end,3),result=values))
        return dict(session=session,usage=job.usage if job else None,calls=calls)
    return execute


def intersection(left,right):
    """Intersections of two sorted lists of disjoint time intervals."""
    i,j = 0,0
    result = []
    while i<len(left) and j<len(right):
        begin = max(left[i][0],right[j][0])
        end = min(left[i][1],right[j][1])
        if end>begin:
            result.append((begin,end))
        if left[i][1] <= right[j][1]:
            i += 1
        else:
            j += 1
    return result


def check_batch(batch, references):
    renders = []
    lanes = {}
    for row in batch["tasks"]:
        spec = row["task"]
        lanes[spec["kind"]] = [(c["startMs"],c["endMs"]) for c in row["calls"]]
        if spec["kind"]=="render":
            renders.append(row)
        if spec["kind"] not in ("render","simulate"):
            continue
        for call in row["calls"]:
            r = call["result"]
            cycle = (r["contract"],r["cycleHash"])
            require(references.setdefault("cycle",cycle)==cycle,"different simulation or contract")
            key = (spec["kind"],r["steps"],r["width"],r["height"])
            require(references.setdefault(key,r["finalHash"])==r["finalHash"],"final hash changed")
            if spec["kind"]=="render":
                require(references.setdefault("device",r["device"])==r["device"],"render device changed")
    for a,b in zip(renders,renders[1:]):
        require(a["finishedMs"]<=b["startedMs"],"GPU queue violation")
    if batch["mode"]=="mixed":
        background = intersection(lanes["simulate"],lanes["ui-check"])
        for row in renders:
            active = [(c["startMs"],c["endMs"]) for c in row["calls"]]
            row["threeProcessOverlapMs"] = sum(b-a for a,b in intersection(background,active))
            require(row["threeProcessOverlapMs"]>0,"mixed workload did not overlap")


def compare(batches):
    result = []
    for w,h in SIZES:
        item = dict(width=w,height=h)
        for mode in ("solo","mixed"):
            rows = [r for batch in batches if batch["mode"]==mode for r in batch["tasks"]
                    if r["task"].get("width")==w]
            frames = [r["calls"][0]["result"] for r in rows]
            def median(values):
                return round(statistics.median(values),4) if None not in values else None
            item[mode] = dict(
                runs=len(rows), fps=median([r["fps"] for r in frames]),
                frameMedianMs=median([r["wallMs"]["median"] for r in frames]),
                frameP95Ms=median([r["wallMs"]["p95"] for r in frames]),
                gpuMedianMs=median([r["gpuMs"] and r["gpuMs"]["median"] for r in frames]),
                gpuP95Ms=median([r["gpuMs"] and r["gpuMs"]["p95"] for r in frames]),
                sampledGpuDedicatedBytes=median([r["gpuMemory"].get("peakDedicatedBytes") for r in frames]),
                sampledGpuSharedBytes=median([r["gpuMemory"].get("peakSharedBytes") for r in frames]),
                peakWorkingSetBytes=median([r["peakWorkingSetBytes"] for r in frames]),
                peakJobCommitBytes=median([r["usage"] and r["usage"]["peakCommitBytes"] for r in rows]),
                taskMs=median([r["finishedMs"]-r["startedMs"] for r in rows]))
        item["changePercent"] = {key:round(100*(item["mixed"][key]/before-1),2)
                                 if before and item["mixed"][key] is not None else None
                                 for key,before in item["solo"].items() if key!="runs"}
        for mode in ("solo","mixed"):
            fps = [r["calls"][0]["result"]["fps"] for batch in batches if batch["mode"]==mode
                   for r in batch["tasks"] if r["task"].get("width")==w]
            item[mode]["fpsRange"] = [round(min(fps),3),round(max(fps),3)]
        result.append(item)
    return result


def schedule(options):
    studio = options.studio.resolve(strict=True)
    require(ws.parse((studio/"build.json").read_bytes()).get("development") is True,"need a Studio package")
    custom = options.plan is not None
    plan = ws.parse(options.plan.read_bytes()) if custom else None
    require(not custom or plan is not None,"empty task plan")
    tasks = task_list(plan,options.frames)
    workers,limits,allocation = policy(options)
    require(custom or options.jobs>=3,"comparison requires at least three workers")
    report = dict(status="ok",schema=1,utc=datetime.now(timezone.utc).isoformat(),
                  resources=allocation,batches=[],comparison=None)
    with tempfile.TemporaryDirectory(prefix="Forge schedule ") as tmp:
        local = Path(tmp)/"Studio"
        def exclude(folder,names):
            return [n for n in names if n.lower() in ws.SKIP or n.endswith(".pdb")
                    or not ws.regular(Path(folder)/n)]
        shutil.copytree(studio,local,ignore=exclude)
        report["binaries"] = {n:ws.sha((local/n).read_bytes()) for n in
                              ("forge.dll","forge_renderer.dll","Forge.SDK.dll","forge_core.dll","forge_modules.dll")}
        team = Path(tmp)/"isolated"
        ws.create(local/"templates/depot",team,agent_names([t["id"] for t in tasks]))
        execute = runner(local/"forge.exe",team,limits)
        warm = [dict(id=t["id"],kind="validate",passes=1) for t in tasks]
        report["preparation"] = dispatch(warm,min(workers,2),execute)
        if report["preparation"]["status"]!="ok":
            return dict(report,status="error",error="preparation failed")
        references = {}
        for repeat in range(1,options.repeats+1):
            if custom:
                modes = ["plan"]
            elif workers<3:
                modes = ["serial-fallback"]
            else:
                modes = ["solo","mixed"] if repeat%2 else ["mixed","solo"]
            for mode in modes:
                solo = mode=="solo"
                group = [t for t in tasks if not solo or t["kind"]=="render"]
                batch = dispatch(group,1 if solo else workers,execute,sustain=mode=="mixed")
                batch.update(mode=mode,repeat=repeat)
                report["batches"].append(batch)
                if batch["status"]!="ok":
                    return dict(report,status="error",error=f"{mode} task failed")
                try:
                    check_batch(batch,references)
                except ValueError as exc:
                    return dict(report,status="error",error=str(exc))
        report["device"] = references.get("device")
        if not custom and workers>=3:
            report["comparison"] = compare(report["batches"])
    return report


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--studio",type=Path,required=True)
    parser.add_argument("--plan",type=Path)
    parser.add_argument("--out",type=Path)
    parser.add_argument("--frames",type=int,default=150)
    parser.add_argument("--repeats",type=int)
    parser.add_argument("--jobs",type=int,default=3)
    parser.add_argument("--isolation",choices=("required","auto"),default="required")
    parser.add_argument("--cpu-percent",type=int,default=25)
    parser.add_argument("--cpu-seconds",type=float,default=120)
    parser.add_argument("--memory-mib",type=int,default=2048)
    parser.add_argument("--gpu-policy",choices=("queue","required"),default="queue")
    parser.add_argument("--gpu-percent",type=int)
    parser.add_argument("--vram-mib",type=int)
    options = parser.parse_args()
    if options.repeats is None:
        options.repeats = 1 if options.plan else 2
    try:
        if options.out:
            require(not os.path.lexists(options.out),"report already exists")
            require(not options.out.resolve().is_relative_to(options.studio.resolve()),"report inside Studio")
        report = schedule(options)
        if options.out:
            ws.write(options.out,ws.encode(report))
            report = dict(status=report["status"],report=str(options.out.resolve()),
                          resources=report["resources"],device=report.get("device"),comparison=report["comparison"],
                          error=report.get("error"))
    except (ValueError,TypeError,KeyError,AttributeError,OSError,RuntimeError) as exc:
        report = dict(status="error",error=str(exc))
    sys.stdout.buffer.write(ws.encode(report))
    return int(report["status"]!="ok")


if __name__=="__main__":
    sys.exit(main())
