"""Black-box workspace checks. Use --cli PATH for a mandatory real Depot probe."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


ROOT = Path(__file__).resolve().parents[1]
TOOL = ROOT / "tools/workspace.py"
CLI = ROOT / "out/cli/forge.exe"
MANDATORY = False


def save(path, data):
    path.parent.mkdir(parents=True,exist_ok=True)
    path.write_text(json.dumps(data,ensure_ascii=False),encoding="utf-8")


def read(path):
    return json.loads(path.read_bytes())


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


class WorkspaceTest(unittest.TestCase):
    def setUp(self):
        work = ROOT / ".work"
        work.mkdir(exist_ok=True)
        tmp = tempfile.TemporaryDirectory(dir=work, prefix="Forge агенты ")
        self.addCleanup(tmp.cleanup)
        self.source = Path(tmp.name)/"project"
        self.ws = self.source.parent/"team"
        self.out = self.source.parent/"combined"
        self.left = self.ws/"agents/red"
        self.right = self.ws/"agents/blue"
        self.actor = "entities/actor.json"
        self.scene = "scenes/main.json"
        self.source.mkdir()
        (self.source/"game.toml").write_text('[game]\nid = "scene"\n')
        (self.source/"code").mkdir()
        (self.source/"code/World.cs").write_text("class World {}")
        save(self.source/self.actor, dict(schema=1,id=7,key="demo.actor",related=[],
                                         links=dict(systems=["code/World.cs"],tests=["code/World.cs#Run"])))
        save(self.source/self.scene,dict(schema=1,objects=[
            dict(id=18, label="Box", extra=None),
            dict(id=7,entity="demo.actor",position=dict(x=1,z=2))]))
        save(self.source/"assets/a.json",{"paint":"blue"})

    def call(self, *args, status=0):
        result = subprocess.run([sys.executable,"-B",TOOL,*args], cwd=ROOT, timeout=360,
                                capture_output=True, creationflags=getattr(subprocess,"CREATE_NO_WINDOW",0))
        self.assertEqual(result.returncode,status,(result.stdout[:1300].decode("utf-8","replace"),result.stderr))
        self.assertFalse(result.stderr)
        data = json.loads(result.stdout)
        self.assertEqual(data["status"],["ok","error","conflict"][status])
        return data

    def init(self, *, status=0, agents=("red","blue")):
        return self.call("create","--project",self.source,"--out",self.ws,"--agents",*agents,status=status)

    def merge(self, status=0, extra=()):
        return self.call("merge","--workspace",self.ws,"--left","red","--right","blue",
                         "--out",self.out,*extra,status=status)

    def test_isolation_and_cache(self):
        for folder in (".forge", "obj", "BIN", "nested/dist", "links", ".git"):
            save(self.source/folder/"skip.json",{})
        self.assertEqual(self.init()["cachedAssets"],1)
        for folder in (self.left,self.right,self.ws/"base"):
            self.assertFalse(list(folder.rglob("skip.json")))
            self.assertTrue((folder/self.actor).is_file())
        asset = "assets/a.json"
        baseline = digest(self.source/asset)
        cached = self.ws/"cache"/baseline
        save(self.left/asset,{"paint":"red"})
        for file in (self.right/asset, self.source/asset, self.ws/"base"/asset,cached):
            self.assertEqual(digest(file),baseline)
            self.assertFalse(file.samefile(self.left/asset))
        err = self.merge(2)
        self.assertEqual(err["conflicts"][0]["reason"],"non-declarative-change")
        self.assertFalse(self.out.exists())
        cached.write_bytes(b"bad")
        err = self.call("probe","--workspace",self.ws,"--cli",sys.executable,status=1)
        self.assertIn("cache",err["error"])

    def test_link_exclusion(self):
        outside = self.source.parent/"other"
        save(outside/"secret.json",{"x":1})
        def link(path):
            if os.name == "nt":
                # Junctions exercise reparse-point handling without a symlink privilege.
                import _winapi
                _winapi.CreateJunction(str(outside),str(path))
            else:
                path.symlink_to(outside,target_is_directory=True)
        link(self.source/"foreign")
        (self.source/"link.json").hardlink_to(outside/"secret.json")
        self.init()
        self.assertFalse(os.path.lexists(self.left/"link.json"))
        self.assertFalse(os.path.lexists(self.left/"foreign"))
        link(self.left/"foreign")
        self.assertIn("link",self.merge(1)["error"])
        self.assertFalse(self.out.exists())

    def test_different_fields_same_id_and_filename_change(self):
        self.init()
        for agent,field,value in [(self.left,"x",3),(self.right,"z",4)]:
            data = read(agent/self.scene)
            data["objects"][1]["position"][field] = value
            data["objects"].reverse()
            save(agent/self.scene,data)
        (self.left/self.actor).rename(self.left/"entities/runner.json")
        updated = read(self.right/self.actor)
        updated["links"]["model"] = ["assets/a.json"]
        save(self.right/self.actor,updated)
        inputs = [p/self.scene for p in (self.ws/"base",self.source,self.left,self.right)]
        hashes = list(map(digest,inputs))
        result = self.merge()
        self.assertEqual(result["changedEntities"],[7])
        self.assertEqual(result["declaredTests"],["code/World.cs#Run"])
        self.assertFalse((self.out/self.actor).exists())
        self.assertEqual(read(self.out/"entities/runner.json"),updated)
        objects = read(self.out/self.scene)["objects"]
        self.assertEqual(objects[0]["id"],7)
        self.assertEqual(objects[0]["position"],{"x":3,"z":4})
        self.assertEqual(hashes,list(map(digest,inputs)))
        self.merge(1)
        self.assertEqual(read(self.out/"entities/runner.json"), updated)

    def test_conflict_values_include_null_and_missing(self):
        self.init()
        a = read(self.left/self.scene)
        b = read(self.right/self.scene)
        a["objects"][0].pop("extra")
        b["objects"][0]["extra"] = "value"
        a["objects"][1]["position"]["x"] = 2
        b["objects"][1]["position"]["x"] = 3
        save(self.left/self.scene,a)
        save(self.right/self.scene,b)
        conflicts = self.merge(2)["conflicts"]
        self.assertEqual(len(conflicts),2)
        by_field = {item["path"][-1]:item for item in conflicts}
        self.assertEqual(by_field["x"]["path"],["scenes",self.scene,"objects","7","position","x"])
        self.assertEqual(by_field["extra"]["base"],{"exists":True,"value":None})
        self.assertEqual(by_field["extra"]["left"],{"exists":False})
        self.assertFalse(self.out.exists())
        save(self.left/self.scene,b)
        self.merge()

    def test_delete_edit_and_add_add(self):
        self.init()
        a,b = (read(branch/self.scene) for branch in (self.left,self.right))
        del a["objects"][0]
        b["objects"][0]["label"] = "crate"
        a["objects"].append({"id":29,"label":"A"})
        b["objects"].append({"id":29,"label":"B"})
        save(self.left/self.scene,a)
        save(self.right/self.scene,b)
        self.assertEqual({i["reason"] for i in self.merge(2)["conflicts"]},{"delete-edit","both-added"})
        self.assertFalse(self.out.exists())

    def test_combined_rule_failure(self):
        self.init()
        for i,branch in enumerate((self.left,self.right)):
            save(branch/f"entities/new{i}.json",dict(schema=1,id=40+i,key="demo.same",links={},related=[]))
        self.assertEqual(self.merge(2)["conflicts"][0]["reason"],"combined-rules")
        self.assertFalse(self.out.exists())

    def test_invalid_inputs(self):
        for agents in (["red","RED"], ["red",".."], ["red","NUL"]):
            self.init(status=1,agents=agents)
        self.assertFalse(self.ws.exists())
        self.call("create","--project",self.source,"--out",self.source/"bad","--agents","red","blue",status=1)
        self.init()
        self.init(status=1)
        entity = read(self.left/self.actor)
        for bad in (dict(id=True),dict(related=["not.found"]),dict(links={"code":["../outside"]})):
            save(self.left/self.actor,dict(entity,**bad))
            self.merge(1)
        save(self.left/self.actor,entity)
        scene = read(self.left/self.scene)
        scene["objects"].append(dict(id=7))
        save(self.left/self.scene,scene)
        self.assertIn("duplicate", self.merge(1)["error"])
        save(self.ws/"base"/self.actor,{})
        self.assertIn("snapshot",self.merge(1)["error"])
        self.assertFalse(self.out.exists())

    def test_parallel_cli_and_validated_merge(self):
        if not MANDATORY and not CLI.is_file():
            self.skipTest("build Forge or pass --cli")
        # Match the template to its SDK even during active source edits.
        self.source = CLI.parent/"templates/depot"
        created = self.init()
        courier = "entities/courier.json"
        a,b = read(self.left/courier),read(self.right/courier)
        a["related"].reverse()
        b["links"]["model"].reverse()
        save(self.left/courier,a)
        save(self.right/courier,b)
        report = self.call("probe","--workspace",self.ws,"--cli",CLI)
        self.assertTrue(report["equal"])
        self.assertEqual(report["queued"],0)
        self.assertGreater(report["overlapMs"],0)
        self.assertFalse(report["hardLimits"])
        self.assertEqual(len({s["session"] for s in report["sessions"]}),2)
        self.assertEqual(len({s["pid"] for s in report["sessions"]}),2)
        for info in report["sessions"]:
            self.assertTrue(info["replay"])
            self.assertEqual(info["cachedAssets"],created["cachedAssets"])
            other = self.left if info["agent"] == "blue" else self.right
            self.assertFalse((other/".forge/sessions"/info["session"]).exists())
        self.assertEqual(self.merge(extra=["--cli",CLI])["validation"],"forge")
        self.assertEqual(read(self.out/courier)["related"],a["related"])
        self.assertEqual(read(self.out/courier)["links"],b["links"])
        self.assertTrue(all(not (self.out/n).exists() for n in (".forge","obj","bin","dist")))
        serial = self.call("probe","--workspace",self.ws,"--cli",CLI,"--jobs","1")
        self.assertEqual((serial["parallelism"],serial["queued"],serial["overlapMs"]),(1,1,0))
        self.assertEqual(serial["sessions"][0]["hash"],report["sessions"][0]["hash"])
        sys.stdout.buffer.write(json.dumps(report,sort_keys=True).encode()+b"\n")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(add_help=False)
    parser.add_argument("--cli",type=Path)
    args,remaining = parser.parse_known_args()
    if args.cli:
        CLI = args.cli.resolve()
        MANDATORY = True
    unittest.main(argv=[sys.argv[0],*remaining])
