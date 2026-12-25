"""Local Forge workspaces. All destinations are new directories. See workspace.md."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager, nullcontext
import hashlib
import json
import math
import os
from pathlib import Path
import re
import stat
import subprocess
import sys
import tempfile
import threading
import time
import uuid

if __package__:
    from . import workspace_jobs as isolation_api
else:
    import workspace_jobs as isolation_api

SKIP = {".forge", ".git", ".vs", "bin", "obj", "dist", "__pycache__", "links"}
KEY = re.compile(r"[a-zA-Z_][a-zA-Z0-9_-]*(?:\.[a-zA-Z_][a-zA-Z0-9_-]*)*")
MISSING = object()


def require(ok, message):
    if not ok:
        raise ValueError(message)


def encode(value):
    return (json.dumps(value, ensure_ascii=False, sort_keys=True, indent=2, allow_nan=False)+"\n").encode()


def parse(data):
    def unique(pairs):
        require(len(dict(pairs)) == len(pairs), "duplicate JSON key")
        return dict(pairs)

    def finite(s):
        n = float(s)
        require(math.isfinite(n), "non-finite JSON number")
        return n

    return json.loads(data, object_pairs_hook=unique, parse_float=finite, parse_constant=finite)


def regular(path):
    s = path.lstat()
    return not (stat.S_ISLNK(s.st_mode) or (stat.S_ISREG(s.st_mode) and s.st_nlink > 1) or
                getattr(s, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT)


def scan(root, *, skip_links=False):
    require(regular(root) and root.is_dir(), f"expected regular folder {root}")
    require((root/"game.toml").is_file(), f"missing game.toml in {root}")
    result = {}

    def walk(folder):
        for path in sorted(folder.iterdir()):
            if not regular(path):
                require(skip_links, f"link in workspace: {path}")
                continue
            if path.name.casefold() in SKIP:
                continue
            if path.is_dir():
                walk(path)
            elif path.is_file():
                result[path.relative_to(root).as_posix()] = path
            else:
                raise ValueError(f"non-regular file: {path}")
    walk(root)
    require("game.toml" in result, f"missing game.toml in {root}")
    return result


@contextmanager
def publish(out, *protected):
    require(not os.path.lexists(out), f"destination already exists: {out}")
    out = out.resolve()
    require(all(not out.is_relative_to(p) for p in protected), "destination inside input")
    out.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(dir=out.parent, prefix=".ws-") as work:
        tree = Path(work)/"tree"
        tree.mkdir()
        yield tree
        # Windows scanners sometimes keep a new file open for a moment.
        for attempt in range(6):
            require(not os.path.lexists(out), f"destination already exists: {out}")
            try:
                tree.rename(out)
                break
            except PermissionError:
                if attempt == 5:
                    raise
                time.sleep(.05 * (attempt+1))


def write(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    with path.open("xb") as file:
        file.write(data)


def sha(data):
    return hashlib.sha256(data).hexdigest()


def check_names(names):
    require(isinstance(names, list) and len(names) >= 2, "provide two or more agents")
    for name in names:
        require(isinstance(name, str) and re.fullmatch(r"[a-zA-Z][a-zA-Z0-9_-]{0,31}", name)
                and not re.fullmatch(r"(?i:con|prn|aux|nul|com[0-9]|lpt[0-9])", name), "bad agent name")
    require(len({n.casefold() for n in names}) == len(names), "duplicate agent")


def create(project, out, agents):
    check_names(agents)
    project = project.resolve(strict=True)
    inputs = scan(project, skip_links=True)
    with publish(out, project) as work:
        hashes = {}
        for name, path in inputs.items():
            content = path.read_bytes()
            hashes[name] = sha(content)
            write(work/"base"/name, content)
            if name.startswith("assets/"):
                cached = work/"cache"/hashes[name]
                if not cached.exists():
                    write(cached, content)
        catalog(scan(work/"base"))
        write(work/"workspace.json", encode(dict(schema=1, source=str(project), agents=agents, files=hashes)))

        def clone(agent):
            for name, digest in hashes.items():
                item = work/"cache"/digest if name.startswith("assets/") else work/"base"/name
                content = item.read_bytes()
                require(sha(content) == digest, f"changed input: {name}")
                write(work/"agents"/agent/name, content)
        with ThreadPoolExecutor(max_workers=2) as pool:
            list(pool.map(clone, agents))
    return dict(status="ok", workspace=str(out.resolve()), agents=agents, files=len(inputs),
                cachedAssets=sum(n.startswith("assets/") for n in inputs))


def load(work):
    for p in ("workspace.json", "agents", "base"):
        require(regular(work/p), f"workspace links forbidden: {p}")
    config = parse((work/"workspace.json").read_bytes())
    require(config["schema"] == 1, "unsupported workspace")
    check_names(config["agents"])
    base = scan(work/"base")
    require({n:sha(p.read_bytes()) for n,p in base.items()} == config["files"], "base snapshot changed")
    return config, base


def object_id(item, file):
    ident = item.get("id") if isinstance(item, dict) else None
    require(type(ident) is int and 0 < ident <= 0xffffffff, f"{file}: expected positive uint32 id")
    return str(ident)


def category(name):
    top, _, leaf = name.partition("/")
    if "/" not in leaf and leaf.endswith(".json"):
        if top in {"entities","scenes"}:
            return top
        if top in {"materials","localization","ui"}:
            return "settings"
    return None


def catalog(files):
    """Convert scene object arrays to ID maps. A filename is a mergeable entity property."""
    data = {"entities":{}, "scenes":{}, "settings":{}}
    keys, related = set(), set()
    for name, path in files.items():
        kind = category(name)
        if not kind:
            continue
        item = parse(path.read_bytes())
        require(isinstance(item, dict), f"{name}: expected an object")
        if kind == "settings":
            data[kind][name] = item
            continue
        require(type(item.get("schema")) is int and item["schema"] == 1, f"{name}: expected schema 1")
        if kind == "scenes":
            require(isinstance(item.get("objects"),list), f"{name}: expected objects[]")
            members = {}
            for obj in item["objects"]:
                ident = object_id(obj,name)
                require(ident not in members, f"{name}: duplicate object id {ident}")
                if "entity" in obj:
                    require(isinstance(obj["entity"],str), f"{name}: expected entity key")
                    related.add(obj["entity"])
                members[ident] = obj
            data[kind][name] = dict(item, objects=members)
            continue
        require(set(item) == {"schema","id","key","related","links"}, f"{name}: wrong entity fields")
        ident, key = object_id(item,name), item["key"]
        require(ident not in data[kind], f"{name}: duplicate entity id {ident}")
        require(isinstance(key,str) and KEY.fullmatch(key) and key not in keys, f"{name}: invalid or duplicate key")
        keys.add(key)
        require(isinstance(item["related"],list) and all(isinstance(s,str) for s in item["related"]),
                f"{name}: invalid related")
        related.update(item["related"])
        require(isinstance(item["links"],dict), f"{name}: invalid links")
        for group, links in item["links"].items():
            require(KEY.fullmatch(group) and isinstance(links,list) and links, f"{name}: bad group {group}")
            for ref in links:
                require(isinstance(ref,str), f"{name}: invalid link")
                path, mark, symbol = ref.partition("#")
                require("/" in path and path in files and (not mark or (path.endswith(".cs") and KEY.fullmatch(symbol))),
                        f"{name}: invalid or missing project link {ref}")
        data[kind][ident] = {"file":name,"fields":item}
    require(keys, "empty entity catalog")
    require(related <= keys, f"unknown entity references: {sorted(related-keys)}")
    return data


def equal(a,b):
    return a is b or (a is not MISSING and b is not MISSING and encode(a) == encode(b))


def combine(base, left, right, path, conflicts):
    if equal(left,right) or equal(base,right):
        return left
    if equal(base,left):
        return right
    if all(isinstance(d,dict) for d in (base,left,right)):
        result = {}
        for key in sorted(base.keys() | left.keys() | right.keys()):
            item = combine(base.get(key,MISSING),left.get(key,MISSING),right.get(key,MISSING),
                           [*path,key], conflicts)
            if item is not MISSING:
                result[key] = item
        return result
    reason = "both-added" if base is MISSING else (
        "delete-edit" if left is MISSING or right is MISSING else "same-field")
    def show(item):
        return {"exists":False} if item is MISSING else {"exists":True,"value":item}
    conflicts.append(dict(reason=reason, path=path, base=show(base), left=show(left), right=show(right)))
    return MISSING


def emit(tree, files, catalog_data, original):
    for name, path in files.items():
        if not category(name):
            write(tree/name,path.read_bytes())
    used = set()
    for kind, members in catalog_data.items():
        for key, entry in members.items():
            path = entry["file"] if kind == "entities" else key
            require(path.casefold() not in used, f"multiple records target {path}")
            used.add(path.casefold())
            if equal(entry, original[kind].get(key,MISSING)):
                write(tree/path, files[path].read_bytes())
                continue
            if kind == "entities":
                entry = entry["fields"]
            elif kind == "scenes":
                objs = entry["objects"]
                entry = dict(entry,objects=[objs[i] for i in sorted(objs,key=int)])
            write(tree/path,encode(entry))


def merge(workspace, left, right, out, cli=None):
    config, base = load(workspace)
    require(left != right and {left,right} <= set(config["agents"]), "expected two distinct workspace agents")
    branches = [scan(workspace/"agents"/name) for name in (left,right)]
    conflicts = []
    for agent, files in zip((left,right),branches):
        for name in sorted(files.keys() | base.keys()):
            if category(name):
                continue
            if name not in files or name not in base or sha(files[name].read_bytes()) != config["files"][name]:
                conflicts.append(dict(reason="non-declarative-change", agent=agent, path=[name]))
    if conflicts:
        return dict(status="conflict", conflicts=conflicts)
    source = catalog(base)
    merged = combine(source, catalog(branches[0]), catalog(branches[1]), [], conflicts)
    if conflicts:
        return dict(status="conflict", conflicts=conflicts)
    before, after = source["entities"], merged["entities"]
    changed = [i for i in sorted(before.keys() | after.keys(),key=int)
               if not equal(before.get(i,MISSING),after.get(i,MISSING))]
    tests = sorted({t for records in (before,after) for i in changed if i in records
                    for t in records[i]["fields"]["links"].get("tests",[])})
    class CombinedConflict(Exception):
        pass

    try:
        with publish(out, workspace.resolve(), Path(config["source"]).resolve()) as tree:
            try:
                emit(tree,base,merged,source)
                result = scan(tree)
                catalog(result)
            except ValueError as exc:
                raise CombinedConflict(str(exc)) from exc
            if cli:
                # The CLI builds game code even for validate. Keep its artifacts outside the candidate.
                check = tree.parent/"validation"
                for name, path in result.items():
                    write(check/name,path.read_bytes())
                p = subprocess.run([cli.resolve(strict=True),"validate","--project",check], cwd=check,
                                   capture_output=True, timeout=120,
                                   creationflags=getattr(subprocess,"CREATE_NO_WINDOW",0))
                if p.returncode:
                    raise CombinedConflict((p.stdout+p.stderr)[:1200].decode("utf-8","replace"))
    except CombinedConflict as exc:
        return dict(status="conflict", conflicts=[dict(reason="combined-rules", error=str(exc))])
    return dict(status="ok", project=str(out.resolve()), changedEntities=list(map(int,changed)),
                declaredTests=tests, validation="forge" if cli else "structural")


def plan_limits(jobs, isolation, **options):
    specified = {key:value for key,value in options.items() if value is not None}
    mode = isolation or ("required" if specified else "none")
    report = dict(requested=mode, backend="none", requestedJobs=jobs, gpuLimit=False)
    if mode == "none":
        require(not specified, "limits require --isolation required or auto")
        return jobs,None,report
    require(mode in ("auto","required"), "unknown isolation mode")
    limits = isolation_api.Limits(**specified)
    report["requestedLimitsPerAgent"] = limits.report()
    try:
        isolation_api.preflight(limits)
    except isolation_api.Unavailable as exc:
        if mode == "required":
            raise
        report["fallbackReason"] = str(exc)
        return 1,None,report
    report["backend"] = "windows-job"
    return jobs,limits,report


def probe(workspace, cli, jobs=2, isolation=None, cpu_percent=None, cpu_seconds=None, memory_mib=None):
    """Run two fresh CLI sessions. TEMP and all persistent game files are project-local."""
    config, _ = load(workspace)
    cli = cli.resolve(strict=True)
    jobs,limits,policy = plan_limits(jobs,isolation,cpu_percent=cpu_percent,
                                     cpu_seconds=cpu_seconds,memory_mib=memory_mib)
    pair = config["agents"][:2]
    gate = threading.Barrier(jobs, timeout=120)
    assets = {k:v for k,v in config["files"].items() if k.startswith("assets/")}

    def run(agent):
        root = (workspace/"agents"/agent).absolute()
        files = scan(root)
        if assets:
            require(regular(workspace/"cache"), "cache link")
        for name, digest in assets.items():
            cached = workspace/"cache"/digest
            require(regular(cached) and sha(cached.read_bytes()) == digest == sha(files[name].read_bytes()),
                    f"cache or agent asset mismatch: {name}")
        session = "probe"+uuid.uuid4().hex[:12]
        with (tempfile.TemporaryDirectory(dir=root.parent, prefix="tmp-"+agent+"-") as tmp,
              (isolation_api.WindowsJob(limits) if limits else nullcontext()) as job):
            tmp = str(Path(tmp).absolute())
            env = dict(os.environ, TEMP=tmp, TMP=tmp, TMPDIR=tmp, DOTNET_CLI_TELEMETRY_OPTOUT="1",
                       DOTNET_CLI_USE_MSBUILD_SERVER="0", MSBUILDDISABLENODEREUSE="1",
                       UseSharedCompilation="false")
            def invoke(*args):
                if gate.broken:
                    raise threading.BrokenBarrierError("cancelled after failure")
                command = [cli,*args,"--project",root,"--session",session]
                if job:
                    barrier = gate if args[0]=="simulate" and jobs==2 else None
                    code,stdout,stderr,pid,start,end = job.run(command,root,env,gate=barrier)
                    require(not code, f"{agent} {args} exit 0x{code:08x}: "
                                      f"{(stdout+stderr)[:1200].decode('utf-8','replace')}")
                    return parse(stdout),pid,start,end
                with subprocess.Popen(command, cwd=root,
                                      env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                                      creationflags=getattr(subprocess,"CREATE_NO_WINDOW",0)) as p:
                    started = time.monotonic_ns()
                    try:
                        if args[0] == "simulate" and jobs == 2:
                            # Both children must be alive after both Popen calls returned.
                            gate.wait()
                            require(p.poll() is None, "simulation finished before parallel probe")
                        stdout,stderr = p.communicate(timeout=120)
                    except BaseException:
                        p.kill()
                        p.communicate()
                        raise
                    ended = time.monotonic_ns()
                    require(not p.returncode, f"{agent} {args}: {(stdout+stderr)[:1200].decode('utf-8','replace')}")
                    return parse(stdout), p.pid, started, ended
            invoke("validate")
            invoke("command","dispatch")
            gate.wait()
            simulation, pid, start, end = invoke("simulate","--ticks","40")
            replay = invoke("replay")[0]
            require(simulation["session"] == session and simulation["tick"] == 40
                    and simulation["world"]["state"] == "Blocked" and simulation["world"]["blockedBy"] == 18
                    and replay["matchesHead"] and replay["hash"] == simulation["hash"]
                    and (root/".forge"/"sessions"/session/"session.json").is_file(), f"{agent} replay failed")
        return dict(agent=agent, session=session, pid=pid, replay=True, hash=replay["hash"], cachedAssets=len(assets),
                    tick=simulation["tick"], state=simulation["world"]["state"],
                    usage=job.usage if job else None), start, end

    def guarded(agent):
        if gate.broken:
            raise threading.BrokenBarrierError("cancelled after failure")
        try:
            return run(agent)
        except Exception as exc:
            gate.abort()
            exc.agent = agent
            raise

    with ThreadPoolExecutor(max_workers=jobs) as pool:
        futures = [pool.submit(guarded,agent) for agent in pair]
        failures = [f.exception() for f in futures if f.exception()]
        if failures:
            raise next((e for e in failures if not isinstance(e,threading.BrokenBarrierError)), failures[0])
        a,b = [f.result() for f in futures]
    overlap = max(0,min(a[2],b[2])-max(a[1],b[1]))
    require((overlap > 0) == (jobs == 2), "unexpected simulation overlap")
    require(a[0]["hash"] == b[0]["hash"], "session hashes differ")
    return dict(status="ok", sessions=[a[0],b[0]], overlapMs=overlap/1e6, equal=True,
                parallelism=jobs, queued=2-jobs, hardLimits=limits is not None, isolation=policy)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(required=True)
    init = commands.add_parser("create")
    init.set_defaults(action=create)
    init.add_argument("--project",type=Path,required=True)
    init.add_argument("--out",type=Path,required=True)
    init.add_argument("--agents",nargs="+",required=True)
    join = commands.add_parser("merge")
    join.set_defaults(action=merge)
    join.add_argument("--workspace",type=Path,required=True)
    join.add_argument("--left",required=True)
    join.add_argument("--right",required=True)
    join.add_argument("--out",type=Path,required=True)
    join.add_argument("--cli",type=Path)
    run = commands.add_parser("probe")
    run.set_defaults(action=probe)
    run.add_argument("--workspace",type=Path,required=True)
    run.add_argument("--jobs",choices=(1,2),type=int,default=2)
    run.add_argument("--isolation",choices=("none","required","auto"))
    run.add_argument("--cpu-percent",type=int)
    run.add_argument("--cpu-seconds",type=float)
    run.add_argument("--memory-mib",type=int)
    run.add_argument("--cli",type=Path,default=Path(__file__).resolve().parents[1]/"out/cli/forge.exe")
    args = vars(parser.parse_args())
    action = args.pop("action")
    try:
        result = action(**args)
    except (OSError,ValueError,TypeError,KeyError,AttributeError,RuntimeError,
            subprocess.SubprocessError,threading.BrokenBarrierError) as exc:
        result = dict(status="error",error=str(exc))
        if hasattr(exc,"agent"):
            result["agent"] = exc.agent
        if hasattr(exc,"job_usage"):
            result["usage"] = exc.job_usage
    sys.stdout.buffer.write(encode(result))
    return {"ok":0,"error":1,"conflict":2}[result["status"]]


if __name__ == "__main__":
    sys.exit(main())
