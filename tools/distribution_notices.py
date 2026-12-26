"""Assemble and check the Windows notice directory without launching the game."""
import json
from pathlib import Path
import re
import shutil
import tempfile

if __package__:
    from . import notices
else:
    import notices

RUNTIME_FILES = {
    "microsoft.netcore.app.runtime.win-x64": ("LICENSE.TXT", "THIRD-PARTY-NOTICES.TXT"),
    "microsoft.windowsdesktop.app.runtime.win-x64": ("LICENSE",),
}
RUST_FILES = ("rust-dependencies.json", "RUST-NOTICES.txt")
FORGE = "Forge-LICENSE.txt"
INDEX = "components.json"


def runtimes(deps):
    data = json.loads(deps.read_text("utf-8-sig"))
    result = {}
    for entry in data["libraries"]:
        if entry.lower().startswith("runtimepack."):
            package, version = entry.lower().removeprefix("runtimepack.").split("/")
            if package in result or not re.fullmatch(r"\d+\.\d+\.\d+", version):
                raise ValueError(f"Invalid runtime pack {entry}")
            result[package] = version
    if not data["runtimeTarget"]["name"].endswith("/win-x64") or result.keys() != RUNTIME_FILES.keys():
        raise ValueError(f"Unexpected Windows runtime packs in {deps.name}")
    return result


def component_index(folder, deps):
    packs = runtimes(deps)
    expected = {FORGE, *RUST_FILES}
    expected.update(f"{p}-{f}" for p in packs for f in RUNTIME_FILES[p])
    if folder.is_symlink() or any(p.is_symlink() or not p.is_file() for p in folder.iterdir()):
        raise ValueError("Invalid notice directory")
    if {p.name for p in folder.iterdir()} - {INDEX} != expected:
        raise ValueError("Incomplete or unexpected notice files")
    if any(not (folder / f).stat().st_size for f in expected):
        raise ValueError("Empty notice file")
    notices.verify_rust(folder)
    if notices.digest(folder / FORGE) != notices.digest(notices.ROOT / "LICENSE"):
        raise ValueError("Incorrect Forge license")
    return {"schema": "forge.notices.v1", "target": notices.TARGET, "runtimePacks": packs,
            "depsSha256": notices.digest(deps),
            "files": {name: notices.digest(folder / name) for name in sorted(expected)}}


def verify(deps, expected_hash=None):
    folder = deps.parent / "notices"
    index = folder / INDEX
    if not index.is_file() or index.is_symlink():
        raise ValueError(f"Missing {INDEX}, rebuild the Windows package")
    if expected_hash is not None and notices.digest(index).upper() != expected_hash:
        raise ValueError("Unexpected notice index digest")
    if component_index(folder, deps) != json.loads(index.read_bytes()):
        raise ValueError("Notice contents do not match the runtime or component index")


def verify_package(folder, executable):
    meta = json.loads((folder / "build.json").read_bytes())
    if not meta.get("noticesSha256"):
        raise ValueError("Missing notice index digest, rebuild the Windows package")
    verify((folder / executable).with_suffix(".deps.json"), meta["noticesSha256"])


def install(deps, nuget, rust_source=None):
    folder = deps.parent / "notices"
    if folder.is_symlink() or folder.resolve() != deps.parent.resolve() / "notices":
        raise ValueError("Unexpected notice directory link")
    with tempfile.TemporaryDirectory(dir=deps.parent, prefix=".notices-") as temp:
        stage = Path(temp)
        if rust_source is None:
            notices.generate(stage)
        else:
            for name in RUST_FILES:
                shutil.copyfile(rust_source / name, stage / name)
        shutil.copyfile(notices.ROOT / "LICENSE", stage / FORGE)
        for package, version in runtimes(deps).items():
            src = nuget / package / version
            found = {f.name.lower() for f in src.iterdir()
                     if f.name.lower().startswith(("license", "third-party-notices"))}
            if found != {f.lower() for f in RUNTIME_FILES[package]}:
                raise ValueError(f"Review notice files for {package} {version}")
            for name in RUNTIME_FILES[package]:
                shutil.copyfile(src / name, stage / f"{package}-{name}")
        index = component_index(stage, deps)
        (stage / INDEX).write_text(json.dumps(index, indent=2, sort_keys=True) + "\n",
                                   encoding="utf-8", newline="\n")
        folder.mkdir(exist_ok=True)
        for f in folder.iterdir():
            if f.is_symlink() or not f.is_file() or not (stage / f.name).is_file():
                raise ValueError(f"Unexpected notice file {f.name}")
        for name in [*index["files"], INDEX]:
            (stage / name).replace(folder / name)
    verify(deps)
    return folder
