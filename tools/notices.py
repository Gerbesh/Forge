"""Collect third-party Rust notices for the locked Forge Windows build, offline."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import subprocess
import sys
import tomllib


ROOT = Path(__file__).resolve().parents[1]
TARGET = "x86_64-pc-windows-msvc"
CRATES = ("core", "renderer", "modules")
EDGES = "normal,build"
LICENSE = re.compile(r"^(?:licen[cs]es?|copying|unlicense)(?:[._ -]|$)", re.I)
NOTICE = re.compile(r"^(?:notices?|copyright|authors|third[_. -]party)(?:[._ -]|$)", re.I)


def cargo(directory, action, *options):
    command = ["cargo", action, "--offline", "--locked", *options]
    return subprocess.check_output(command, cwd=directory, encoding="utf-8")


def dependencies(directory):
    # Metadata alone can include optional dependencies inactive in the build.
    # Filtering both operations also avoids fetching crates for other platforms.
    data = json.loads(cargo(directory, "metadata", "--format-version", "1",
                            "--filter-platform", TARGET))
    tree = cargo(directory, "tree", "--target", TARGET, "--edges", EDGES,
                 "--prefix", "none", "--format", "{p}", "--color", "never")
    with (directory / "Cargo.lock").open("rb") as stream:
        lock = tomllib.load(stream)
    checksums = {(p["name"], p["version"], p.get("source")): p.get("checksum")
                 for p in lock["package"]}
    packages = {}
    for package in data["packages"]:
        packages.setdefault((package["name"], package["version"]), []).append(package)
    seen = set()
    for row in tree.splitlines():
        match = re.match(r"^(\S+) v(\S+)", row)
        if not match or len(packages.get(match.groups(), [])) != 1:
            raise ValueError(f"Unresolved or ambiguous cargo tree entry: {row}")
        pair = match.groups()
        package = packages[pair][0]
        if package["id"] == data["resolve"]["root"] or pair in seen:
            continue
        seen.add(pair)
        key = (*pair, package["source"])
        if not package["source"] or key not in checksums:
            raise ValueError(f"Dependency needs explicit source attribution: {pair}")
        yield package, checksums[key]


def read_local(root, path):
    # Only package-local files are eligible, including for license-file overrides.
    if not path.resolve().is_relative_to(root):
        raise ValueError(f"Notice escapes package directory: {path.name}")
    return path.read_text(encoding="utf-8-sig")


def embedded_notices(root):
    """Keep available attribution even when Cargo omitted a license file."""
    for rel in ("lib.rs", "src/lib.rs", "build.rs"):
        path = root / rel
        if path.is_file():
            lines = read_local(root, path).splitlines()
            header = []
            for line in lines:
                if not line.startswith("//"):
                    break
                header.append(line)
            text = "\n".join(header)
            if re.search(r"copyright|SPDX-License-Identifier", text, re.I):
                yield rel + " (header)", text
    path = root / "README.md"
    if path.is_file():
        section = re.search(r"^#{1,3} +licen[cs]es? *\n.*?(?=^#{1,3} |\Z)",
                            read_local(root, path), re.I | re.S | re.M)
        if section:
            yield "README.md (license section)", section[0].rstrip()


def notices(package):
    root = Path(package["manifest_path"]).resolve().parent
    declared = package["license_file"]
    explicit = (root / declared).resolve() if declared else None
    result = []
    for path in sorted(root.rglob("*"), key=lambda f: f.as_posix()):
        if not path.is_file():
            continue
        is_license = bool(LICENSE.match(path.name) or path == explicit or
                          any(d.lower() in ("license", "licenses") for d in path.relative_to(root).parts[:-1]))
        if not is_license and not NOTICE.match(path.name):
            continue
        text = read_local(root, path)
        if text.strip():
            result.append({"path": path.relative_to(root).as_posix(),
                           "kind": "license" if is_license else "notice", "text": text})
    if not any(item["kind"] == "license" for item in result):
        result.extend({"path": path, "kind": "excerpt", "text": text}
                      for path, text in embedded_notices(root))
    return result


def generate(out):
    unique = {}
    for crate in CRATES:
        for package, checksum in dependencies(ROOT / "native" / crate):
            key = (package["name"], package["version"], package["source"])
            if key not in unique:
                fields = ("name", "version", "source", "repository", "authors", "license")
                item = {field: package[field] for field in fields}
                item.update(checksum=checksum, used_by=[], notices=notices(package))
                item["license_file_found"] = any(n["kind"] == "license" for n in item["notices"])
                unique[key] = item
            if checksum != unique[key]["checksum"]:
                raise ValueError(f"Lockfiles disagree for {key}")
            unique[key]["used_by"].append("forge-" + crate)
    packages = [unique[key] for key in sorted(unique)]
    missing = [f"{p['name']} {p['version']}" for p in packages if not p["license_file_found"]]
    lines = ["Forge | Third-party Rust notices", f"Target: {TARGET}",
             f"Dependency edges: {EDGES}", f"Packages: {len(packages)}",
             f"Packages without a local license file: {len(missing)}", *missing]
    for p in packages:
        lines += ["", "=" * 76, f"{p['name']} {p['version']}",
                  "Used by: " + ", ".join(p["used_by"]), "Source: " + p["source"],
                  "Repository: " + (p["repository"] or "(unspecified)"),
                  "Authors: " + (", ".join(p["authors"]) or "(unspecified)"),
                  "License expression: " + (p["license"] or "(unspecified)")]
        if not p["license_file_found"]:
            lines.append("NO LOCAL LICENSE FILE FOUND. Any excerpts below are for attribution.")
        for item in p["notices"]:
            lines.extend(["", "--- " + item["path"] + " ---", item["text"]])
    text = ("\n".join(lines) + "\n").encode("utf-8")
    manifest = {"target": TARGET, "edges": EDGES.split(","), "packages": packages,
                "missing_license_files": missing, "notices_sha256": hashlib.sha256(text).hexdigest()}
    out = Path(out)
    out.mkdir(parents=True, exist_ok=True)
    (out / "RUST-NOTICES.txt").write_bytes(text)
    (out / "rust-dependencies.json").write_text(json.dumps(manifest, ensure_ascii=False, indent=2)
                                                + "\n", encoding="utf-8", newline="\n")
    return manifest


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", type=Path, required=True)
    result = generate(parser.parse_args().out)
    print(f"Rust notices: {len(result['packages'])} packages ({TARGET}).")
    if result["missing_license_files"]:
        print("No local license file: " + ", ".join(result["missing_license_files"]), file=sys.stderr)


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        print(error, file=sys.stderr)
        sys.exit(1)
