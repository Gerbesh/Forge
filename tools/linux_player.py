"""Build the separate Linux x64 game host next to a matching Runner."""
import json
import os
from pathlib import Path
import platform
import re
import shutil
import subprocess
import sys
import tempfile

import notices


def publish(runner, env):
    if sys.platform != "linux" or platform.machine() != "x86_64":
        raise RuntimeError("Use a native Linux x64 build host")
    root = notices.ROOT
    destination = runner.parent / "linux-player"
    destination.mkdir(exist_ok=True)
    if destination.is_symlink():
        raise ValueError("Unexpected player directory link")
    with tempfile.TemporaryDirectory(dir=runner.parent) as temp:
        stage = Path(temp) / "player"
        subprocess.run(["dotnet", "publish", "managed/Forge.Play", "--nologo", "-c", "Release",
                        "-r", "linux-x64", "--self-contained", "true", "-o", stage],
                       cwd=root, env=env, check=True)
        for file in ("Forge.SDK.dll", "libforge_core.so", "libforge_modules.so", "libforge_renderer.so"):
            if notices.digest(stage/file) != notices.digest(runner/file):
                raise ValueError(f"Runner and release player disagree on {file}")
        if not os.access(stage/"ForgePlay", os.X_OK):
            raise ValueError("Missing executable apphost")
        # Populate optional metadata for the exact target before the offline inventory.
        for crate in notices.CRATES:
            subprocess.run(["cargo", "metadata", "--locked", "--format-version", "1",
                            "--filter-platform", notices.LINUX], cwd=root/"native"/crate, env=env,
                           stdout=subprocess.DEVNULL, check=True)
        folder = stage/"notices"
        ledger = notices.generate(folder, notices.LINUX)
        shutil.copyfile(root/"LICENSE", folder/"Forge-LICENSE.txt")
        deps = stage/"ForgePlay.deps.json"
        data = json.loads(deps.read_bytes())
        pack = "microsoft.netcore.app.runtime.linux-x64"
        packs = [x.lower().removeprefix("runtimepack.") for x in data["libraries"]
                 if x.lower().startswith("runtimepack.")]
        if len(packs) != 1 or not re.fullmatch(re.escape(pack) + r"/\d+\.\d+\.\d+", packs[0]):
            raise ValueError(f"Unexpected .NET runtime packs: {packs}")
        assets = json.loads((root/"managed/Forge.Play/obj/project.assets.json").read_bytes())
        source = next(Path(d)/packs[0] for d in assets["packageFolders"] if (Path(d)/packs[0]).is_dir())
        for file in ("LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT"):
            actual = next(f for f in source.iterdir() if f.name.lower() == file.lower())
            shutil.copyfile(actual, folder/f"{pack}-{file}")
        index = {"schema": "forge.notices.v1", "target": notices.LINUX,
                 "runtimePacks": {pack: packs[0].split("/")[1]}, "depsSha256": notices.digest(deps),
                 "files": {p.name: notices.digest(p) for p in sorted(folder.iterdir())}}
        (folder/"components.json").write_text(json.dumps(index, indent=2, sort_keys=True)+"\n", encoding="utf-8")
        print("Linux player:", packs[0], len(ledger["packages"]), "Rust packages", index["files"]["rust-dependencies.json"])
        files = {f.name: notices.digest(f) for f in sorted(stage.iterdir())
                 if f.is_file() and f.suffix != ".pdb"}
        listing = stage/"runtime.json"
        listing.write_text(json.dumps(files, indent=2, sort_keys=True)+"\n", encoding="utf-8")
        name = notices.digest(listing)
        target = destination/name
        if not target.exists():
            stage.rename(target)
        elif (target.is_symlink() or notices.digest(target/"runtime.json") != name
              or any(notices.digest(target/key) != digest for key, digest in files.items())
              or (target/"notices/components.json").read_bytes() != (folder/"components.json").read_bytes()):
            raise ValueError("Damaged cached Linux host " + str(target))
        pointer = Path(temp)/"current"
        pointer.write_text(name+"\n", encoding="ascii")
        pointer.replace(destination/"current")
