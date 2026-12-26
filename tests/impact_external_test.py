"""Exercise an external source catalog, resource bindings and conservative dispatch on a disposable project."""
import json
import os
from pathlib import Path
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
TOOL = ROOT / "tools/Impact"
SDK = ROOT / "out/cli/Forge.SDK.dll"


def main():
    if not __debug__:
        raise RuntimeError("Assertions required")
    subprocess.run(["dotnet", "build", TOOL, "-c", "Release", "--nologo", "-v:q"], cwd=ROOT, check=True)
    if not SDK.is_file():
        raise FileNotFoundError("Run tools/build.py first")
    with tempfile.TemporaryDirectory(prefix="Forge source adapter ") as tmp:
        base = Path(tmp)
        root = base / "game"
        for name in ("data", "logic", "logic/obj", "rules", "catalog", "models", "checks"):
            (root / name).mkdir(parents=True)
        cmd = ["dotnet", TOOL / "bin/Release/net10.0/Impact.dll", SDK]
        project = root / "logic/main.csproj"
        project.write_text('''<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>
            <ProjectReference Include="../rules/prices.csproj"/>
            <EmbeddedResource Include="../data/prices.json" LogicalName="table"/>
            <EmbeddedResource Include="../data/*.curve" LogicalName="limits/%(Filename)%(Extension)"/>
            </ItemGroup></Project>''')
        (root / "rules/prices.csproj").write_text('<Project Sdk="Microsoft.NET.Sdk" />')
        (root / "logic/obj/generated.cs").write_text("this must not compile")
        (root / "logic/entry.cs").write_text('''public class Unit {
            public void Step(ICost cost) => cost.Recompute();
            public void Move(PathBase path) => path.Compute();
        }''')
        (root / "rules/contracts.cs").write_text('''public interface ICost { void Recompute(); }
            public class PathBase { public virtual void Compute() {} }''')
        (root / "rules/cost.cs").write_text('''public class Price : ICost {
            const string Table = "table";
            public void Recompute() => typeof(Price).Assembly.GetManifestResourceStream(Table);
        }''')
        (root / "rules/path.cs").write_text('''public class Route : PathBase {
            public override void Compute() => typeof(Route).Assembly.GetManifestResourceStream("limits/max.curve");
        }''')
        (root / "data/max.curve").write_text("58")
        price = root / "data/prices.json"
        price.write_text('{"value":7}')
        (root / "models/b.glb").write_bytes(b"fixture-b")
        (root / "models/a.glb").write_bytes(b"fixture-a")
        (root / "checks/check.py").write_text('raise RuntimeError("must not execute")')
        spec = dict(schema=1, catalog="catalog", projects=["logic/main.csproj"])
        manifest = root / "forge.impact.json"
        manifest.write_text(json.dumps(spec))
        unit = dict(schema=1, key="market.trader", related=[], links=dict(
            systems=["logic/entry.cs#Step", "logic/entry.cs#Move"], model=["models/a.glb"], tests=["checks/check.py"]))
        catalog = root / "catalog/unit.json"
        catalog.write_text(json.dumps(unit))

        def cli(*args, expected=0):
            p = subprocess.run(cmd + list(args), capture_output=True, cwd=ROOT, timeout=60)
            assert p.returncode == expected, (p.returncode, p.stderr[:300], p.stdout[:300])
            return json.loads(p.stdout)

        def context(expected=0):
            return cli("context", "market.trader", "--project", root, "--source", expected=expected)

        first = context()
        stamp = cli("impact", "--project", root, "--stamp")
        assert stamp["version"] == first["version"] and stamp["sources"] == 4
        assert first["sources"] == 4 and first["testSelection"] == "runFullSuite"
        assert not any("CS0" in gap for gap in first["gaps"])
        entry = first["entities"][0]
        assert entry["id"] is None and entry["definition"] == "catalog/unit.json"
        assert set(entry["resources"]) == {"data/max.curve", "data/prices.json", "models/a.glb"}
        assert first["tests"] == ["checks/check.py"]
        assert entry["locations"]["logic/entry.cs#Step"] == [2]
        assert [s["symbol"] for s in entry["traces"]["data/prices.json"]] == ["Step", "Recompute", "Recompute", None]

        proc = subprocess.Popen(cmd + ["impact", "--project", root, "--mcp"], cwd=ROOT,
                                text=True, encoding="utf-8", stdin=subprocess.PIPE, stdout=subprocess.PIPE)

        def request(kind, value, **opts):
            args = dict(kind=kind, value=value, **opts)
            params = dict(name="forge_impact", arguments=args,
                          _meta={"io.modelcontextprotocol/protocolVersion": "2026-07-28"})
            proc.stdin.write(json.dumps(dict(jsonrpc="2.0", id=1, method="tools/call", params=params)) + "\n")
            proc.stdin.flush()
            return json.loads(proc.stdout.readline())["result"]["structuredContent"]

        try:
            assert request("context", unit["key"]) == first
            for file, method, implementation in [
                    ("data/prices.json", "Step", "rules/cost.cs"), ("data/max.curve", "Move", "rules/path.cs")]:
                result = request("file", file, expectedVersion=first["version"])
                trace = result["entities"][0]["dependencies"][0]["witness"]
                assert [s["file"] for s in trace] == ["logic/entry.cs", "rules/contracts.cs", implementation, file]
                assert trace[0]["symbol"] == method and trace[2]["line"] > 0
            stamp = price.stat().st_mtime_ns
            price.write_text('{"value":8}')
            os.utime(price, ns=(stamp, stamp))
            assert "Stale" in request("file", "data/prices.json", expectedVersion=first["version"])["error"]
            edited = request("context", unit["key"])
            assert first["version"] != edited["version"] and first["binding"] == edited["binding"]
            price.unlink()
            removed = request("file", "data/prices.json")
            assert removed["entities"][0]["key"] == unit["key"] and removed["testSelection"] == "runFullSuite"
            assert any("Missing embedded resource data/prices.json" in g for g in removed["gaps"])
            price.write_text('{"value":7}')
            unit["key"] = "market.broker"
            unit["links"]["model"] = ["models/b.glb"]
            catalog.write_text(json.dumps(unit))
            assert "Unknown entity" in request("context", "market.trader")["error"]
            assert not request("file", "models/a.glb")["entities"]
            assert request("file", "models/b.glb")["entities"][0]["key"] == "market.broker"
            (root / "models/b.glb").unlink()
            assert "Missing catalog dependency models/b.glb" in request("context", unit["key"])["gaps"]
            old = project.read_bytes()
            for bad in [b"<Project>", b'<Project><ProjectReference Include="../../outside.csproj"/></Project>']:
                project.write_bytes(bad)
                assert "error" in request("context", unit["key"])
            project.write_bytes(old)
            assert request("context", unit["key"])["sources"] == 4
            assert not (root / ".forge").exists() and not (root / "logic/bin").exists()
        finally:
            proc.stdin.close()
            assert proc.wait(timeout=15) == 0
    print("External graph: source context, interface, override, embedded files, edits, missing links and MCP recovery verified")


if __name__ == "__main__":
    main()
