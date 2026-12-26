"""Replay two reviewed Windows reports with the local platform's own code and native libraries."""
import json
from pathlib import Path
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parents[1]
SECRET = "private-path-and-token-must-not-leak"
STEP = "public void Step(long tick)=>world.Step(tick);"
COMMAND = "else world.Command(input.Action,input.X,input.Z);"


def inject(clean):
    assert STEP in clean and COMMAND in clean
    broken = clean.replace(STEP,
        'public void Step(long tick){world.Step(tick);if(tick==7 || (tick==1&&!Active))'
        'throw new InvalidDataException("' + SECRET + '");}')
    return broken.replace(COMMAND, COMMAND + ' if(input.Action=="clear") throw new DivideByZeroException("' + SECRET + '");')


def check(work):
    project = work / "depot"
    def run(*args):
        process = subprocess.run(["dotnet", ROOT / "out/runner/Forge.Runner.dll", *args], cwd=work,
                                 timeout=120, capture_output=True)
        assert not process.returncode, (process.stdout[-600:], process.stderr[-300:])
        return json.loads(process.stdout)
    run("create", project, "--sample", "depot")
    code = project / "code/Warehouse.cs"
    clean = code.read_text("utf-8-sig")
    for broken in (True, False):
        code.write_text(inject(clean) if broken else clean, "utf-8")
        for phase, tick in (("step", 6), ("command", 0)):
            case = ROOT / f"tests/cases/depot-crash-{phase}.json"
            preview = run("support", "crash", "review", case, "--inputs")
            assert preview["preview"] == json.loads(case.read_bytes())
            assert not preview["saved"] and not preview["sent"]
            result = run("support", "crash", "replay", case, "--project", project)
            assert result["phase"] == phase and result["tick"] == tick and not result["sent"]
            if broken:
                assert result["status"] == "same-failure", result
                assert result["localMethod"] == "Depot.Warehouse." + ("Step" if phase == "step" else "Apply")
                assert result["attemptedTick"] == tick + (phase == "step")
                assert result["before"] == result["after"] and result["afterTick"] == tick
            else:
                assert result["status"] == "completed" and not result["sameBuild"]
                assert result["afterTick"] == tick + (phase == "step")
    assert not (project / ".forge/sessions").exists()


if __name__ == "__main__":
    if not __debug__:
        raise RuntimeError("Run without -O")
    with tempfile.TemporaryDirectory() as tmp:
        check(Path(tmp))
    print("Both Windows failures reproduced, rolled back and replayed successfully after repair.")
