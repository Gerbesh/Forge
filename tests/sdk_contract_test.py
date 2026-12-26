"""Pin SDK and sample identity to their build inputs across checkout paths and revisions."""
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]


def build(project, module, revision, *extra):
    result = subprocess.run(["dotnet", "build", project, "-c", "Release", "--nologo", "-v:q",
                             "-p:NuGetAudit=false", "-p:SourceRevisionId=" + revision,
                             "-o", project / "published", *extra],
                            cwd=ROOT, timeout=120, env=dict(os.environ, DOTNET_CLI_TELEMETRY_OPTOUT="1"),
                            capture_output=True, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0))
    assert result.returncode == 0, (result.stderr[-600:], result.stdout[-600:])
    path = project / "published" / (module + ".dll")
    return hashlib.sha256(path.read_bytes()).hexdigest()


def checkout(path, revision):
    sdk, game = path / "managed/Forge.SDK", path / "samples/depot"
    shutil.copytree(ROOT / "managed/Forge.SDK", sdk, ignore=shutil.ignore_patterns("bin", "obj"))
    shutil.copytree(ROOT / "samples/depot/code", game / "code", ignore=shutil.ignore_patterns("bin", "obj"))
    shutil.copy2(ROOT / "samples/depot/Game.csproj", game)
    api = build(sdk, "Forge.SDK", revision)
    logic = build(game, "Game", revision, "-p:ForgeSdk=" + str(sdk / "published/Forge.SDK.dll"))
    return api, logic


def check():
    (ROOT / ".work").mkdir(exist_ok=True)
    with tempfile.TemporaryDirectory(dir=ROOT / ".work") as tmp:
        first, second = Path(tmp) / "first", Path(tmp) / "second checkout"
        a = checkout(first, "a" * 40)
        b = checkout(second, "b" * 40)
        assert a == b, f"Identical SDK/game sources changed identity across checkouts: {a} != {b}"
        sdk = second / "managed/Forge.SDK"
        (sdk / "Changed.cs").write_text("namespace Forge; public class ChangedContract {}")
        assert build(sdk, "Forge.SDK", "b" * 40) != b[0], "SDK source change went undetected"
        print(json.dumps(dict(sdk=a[0], game=a[1], checkouts=2, detectsChanges=True)))


if __name__ == "__main__":
    check()
