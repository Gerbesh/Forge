"""Exercise the actual Windows packager on a disposable copy of a local bundle."""
import argparse
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "tools"))
import distribution_notices as dn


def check(source):
    source = source.resolve()
    out = dn.notices.ROOT / "out"
    if source.parent != out or not source.name.startswith("Forge-"):
        raise ValueError("Expected a locally built kit in out/Forge-*")
    for game in ("Depot", "Orbit", "Line", "Cleanup", "Studio"):
        dn.verify_package(source / game, "forge.exe" if game == "Studio" else "ForgePlayer.exe")
    with tempfile.TemporaryDirectory(dir=out, prefix="notices-") as temp:
        temp = Path(temp)
        studio, player = temp / "studio", temp / "player"
        shutil.copytree(source / "Studio", studio)
        shutil.copytree(source / "Depot", player)
        env = dict(os.environ, FORGE_QA_SILENT="1", DOTNET_MULTILEVEL_LOOKUP="0",
                   PATH=str(Path(os.environ["SystemRoot"]) / "System32"))
        for key in ("HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP"):
            (temp / key).mkdir()
            env[key] = str(temp / key)

        def reject(mode, file):
            original = file.read_bytes()
            try:
                file.write_bytes(b"damaged")
                result = subprocess.run([studio / "forge.exe", "build", "windows", mode, "--project", studio],
                                        env=env, cwd=temp, capture_output=True, timeout=60,
                                        creationflags=subprocess.CREATE_NO_WINDOW)
                message = (result.stdout + result.stderr).lower()
                if not result.returncode or b"notice" not in message or (studio / "dist").exists():
                    raise AssertionError(f"Expected clean notice rejection for {mode} {file.name}: {message[:300]}")
            finally:
                file.write_bytes(original)

        reject("--dev", studio / "notices/RUST-NOTICES.txt")
        reject("--release", player / "notices/microsoft.windowsdesktop.app.runtime.win-x64-LICENSE")
        reject("--release", player / "ForgePlayer.deps.json")
        print("Verified five notice inventories and rejected three damaged inputs before packaging.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    check(parser.parse_args().source)
