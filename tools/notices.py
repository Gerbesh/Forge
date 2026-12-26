"""Collect third-party Rust notices for a locked native Forge build, offline."""
import argparse
import hashlib
import json
from pathlib import Path, PurePosixPath
import tarfile
import re
import subprocess
import sys
import tomllib


ROOT = Path(__file__).resolve().parents[1]
TARGET = "x86_64-pc-windows-msvc"
LINUX = "x86_64-unknown-linux-gnu"
SUPPLEMENTS = ROOT / "third_party/rust"
CRATES = ("core", "renderer", "modules")
EDGES = "normal,build"
LICENSE = re.compile(r"^(?:licen[cs]es?|copying|unlicense)(?:[._ -]|$)", re.I)
NOTICE = re.compile(r"^(?:notices?|copyright|authors|third[_. -]party)(?:[._ -]|$)", re.I)


def cargo(directory, action, *options):
    command = ["cargo", action, "--offline", "--locked", *options]
    return subprocess.check_output(command, cwd=directory, encoding="utf-8")


def dependencies(directory, target=TARGET):
    # Metadata alone can include optional dependencies inactive in the build.
    # Filtering both operations also avoids fetching crates for other platforms.
    data = json.loads(cargo(directory, "metadata", "--format-version", "1",
                            "--filter-platform", target))
    tree = cargo(directory, "tree", "--target", target, "--edges", EDGES,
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


def read_archive(package, checksum):
    """Read data directly from Cargo's checksum-pinned archive, never unpack links."""
    root = Path(package["manifest_path"]).resolve().parent
    name = f"{package['name']}-{package['version']}"
    if root.name != name or root.parents[1].name != "src" or not checksum:
        raise ValueError(f"Expected a cached registry package for {name}")
    archive = root.parents[2] / "cache" / root.parent.name / (name + ".crate")
    texts = {}
    vcs = {}
    with archive.open("rb") as stream:
        if hashlib.file_digest(stream, "sha256").hexdigest() != checksum:
            raise ValueError(f"Cargo.lock checksum mismatch for {name}")
        stream.seek(0)
        with tarfile.open(fileobj=stream, mode="r|gz") as tar:
            for entry in tar:
                if not entry.isfile():
                    continue
                path = PurePosixPath(entry.name)
                if path.parts[0] != name or ".." in path.parts:
                    raise ValueError(f"Invalid archive path in {name}")
                rel = path.relative_to(name).as_posix()
                if rel == ".cargo_vcs_info.json":
                    vcs = json.load(tar.extractfile(entry)).get("git", {})
                    continue
                license = (LICENSE.match(path.name) or rel == package["license_file"] or
                           any(d.lower() in ("license", "licenses") for d in path.parts[1:-1]))
                if license or NOTICE.match(path.name) or rel in ("lib.rs", "src/lib.rs", "build.rs", "README.md"):
                    raw = tar.extractfile(entry).read()
                    text = raw.decode("utf-8-sig").replace("\r\n", "\n").replace("\r", "\n")
                    if text.strip():
                        kind = "license" if license else "notice" if NOTICE.match(path.name) else "source"
                        # Some Cargo archives contain a path in place of a symlink.
                        if license and re.fullmatch(r"(?:\.\.?/)+[^\s]+", text.strip()):
                            kind = "pointer"
                        texts[rel] = dict(path=rel, kind=kind, text=text)
    return texts, vcs


def embedded_notices(texts):
    for rel in ("lib.rs", "src/lib.rs", "build.rs"):
        header = []
        for line in texts.get(rel, {}).get("text", "").splitlines():
            if not line.startswith("//"):
                break
            header.append(line)
        text = "\n".join(header)
        if re.search(r"copyright|SPDX-License-Identifier", text, re.I):
            yield rel + " (header)", text
    section = re.search(r"^#{1,3} +licen[cs]es? *\n.*?(?=^#{1,3} |\Z)",
                        texts.get("README.md", {}).get("text", ""), re.I | re.S | re.M)
    if section:
        yield "README.md (license section)", section[0].rstrip()


def supplement(item, vcs, manifest, directory):
    name = f"{item['name']}-{item['version']}"
    spec = manifest["packages"].get(name)
    repo = (item["repository"] or "").split("/tree/")[0].rstrip("/")
    if not spec or (item["checksum"], item["license"], repo, vcs.get("sha1"), vcs.get("dirty", False)) != (
            spec["checksum"], spec["license"], "https://github.com/" + spec["repo"],
            spec.get("revision"), spec.get("dirty", False)):
        raise ValueError(f"Missing or stale notice attribution for {name}")
    if vcs.get("dirty"):
        item["vcs_dirty"] = True
    for group, source, rev, kind in (
        ("files", repo, spec.get("revision"), "upstream"),
        ("reference", "https://github.com/spdx/license-list-data", manifest["spdx_revision"], "reference"),
    ):
        for path, digest in sorted(spec.get(group, {}).items()):
            if (not re.fullmatch("[0-9a-f]{40}", rev or "") or not re.fullmatch("[0-9a-f]{64}", digest)
                    or not re.fullmatch(r"[\w.+-]+(?:/[\w.+-]+)*", path) or ".." in path.split("/")):
                raise ValueError(f"Invalid notice source for {name}")
            file = directory / "texts" / (digest + ".txt")
            if not file.resolve().is_relative_to(directory.resolve()):
                raise ValueError(f"Escaped notice path for {name}")
            raw = file.read_bytes()
            if not raw.strip() or hashlib.sha256(raw).hexdigest() != digest:
                raise ValueError(f"Notice checksum mismatch for {name}: {path}")
            item["notices"].append(dict(path=path, kind=kind, sha256=digest,
                                        url=f"{source}/blob/{rev}/{path}", text=raw.decode("utf-8")))
    if not any(n["kind"] in ("upstream", "reference") for n in item["notices"]):
        raise ValueError(f"No supplemental text for {name}")


def collect(package, checksum, manifest):
    fields = ("name", "version", "source", "repository", "authors", "license")
    item = {field: package[field] for field in fields}
    texts, vcs = read_archive(package, checksum)
    entries = [v for k, v in sorted(texts.items()) if v["kind"] != "source"]
    found = any(n["kind"] == "license" for n in entries)
    item.update(checksum=checksum, used_by=[], notices=entries, license_file_found=found)
    if not found:
        entries.extend(dict(path=path, kind="excerpt", text=text) for path, text in embedded_notices(texts))
        supplement(item, vcs, manifest, SUPPLEMENTS)
    return item


def generate(out, target=TARGET):
    if target not in (TARGET, LINUX):
        raise ValueError(f"Unknown notice target {target}")
    supplements = json.loads((SUPPLEMENTS / "manifest.json").read_bytes())
    unique = {}
    for crate in CRATES:
        for package, checksum in dependencies(ROOT / "native" / crate, target):
            key = (package["name"], package["version"], package["source"])
            if key not in unique:
                unique[key] = collect(package, checksum, supplements)
            if checksum != unique[key]["checksum"]:
                raise ValueError(f"Lockfiles disagree for {key}")
            unique[key]["used_by"].append("forge-" + crate)
    packages = [unique[key] for key in sorted(unique)]
    missing = [f"{p['name']} {p['version']}" for p in packages if not p["license_file_found"]]
    unused = supplements["packages"].keys() - {f"{p['name']}-{p['version']}" for p in packages
                                               if not p["license_file_found"]}
    if unused and target == TARGET:
        raise ValueError(f"Unused notice records: {sorted(unused)}")
    lines = ["Forge | Third-party Rust notices", f"Target: {target}",
             f"Dependency edges: {EDGES}", f"Packages: {len(packages)}",
             f"Packages requiring supplemental texts: {len(missing)}", *missing]
    for p in packages:
        lines += ["", "=" * 76, f"{p['name']} {p['version']}",
                  "Used by: " + ", ".join(p["used_by"]), "Source: " + p["source"],
                  "Repository: " + (p["repository"] or "(unspecified)"),
                  "Authors: " + (", ".join(p["authors"]) or "(unspecified)"),
                  "License expression: " + (p["license"] or "(unspecified)"),
                  "Cargo archive SHA-256: " + p["checksum"]]
        if p.get("vcs_dirty"):
            lines.append("Cargo records uncommitted changes when packaged. The revision is a reference.")
        for item in p["notices"]:
            lines.extend(["", f"--- {item['kind']}: {item['path']} ---"])
            if "url" in item:
                lines += [item["url"], "SHA-256: " + item["sha256"]]
            lines.append(item["text"])
    text = ("\n".join(lines) + "\n").encode("utf-8")
    manifest = {"target": target, "edges": EDGES.split(","), "packages": packages,
                "missing_license_files": missing, "notices_sha256": hashlib.sha256(text).hexdigest()}
    out = Path(out)
    out.mkdir(parents=True, exist_ok=True)
    (out / "RUST-NOTICES.txt").write_bytes(text)
    (out / "rust-dependencies.json").write_text(json.dumps(manifest, ensure_ascii=False, indent=2)
                                                + "\n", encoding="utf-8", newline="\n")
    return manifest


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def review(out):
    """Fingerprint the resolved document and its inputs for portable checks."""
    return {"target": TARGET, "inventory": digest(out / "rust-dependencies.json"),
            "supplements": digest(SUPPLEMENTS / "manifest.json"),
            "locks": {name: digest(ROOT / "native" / name / "Cargo.lock") for name in CRATES}}


def verify_rust(out):
    if review(out) != json.loads((SUPPLEMENTS / "review.json").read_bytes()):
        raise ValueError("Unreviewed Rust inventory or lockfiles. Regenerate and review tools/notices.py output.")
    manifest = json.loads((out / "rust-dependencies.json").read_bytes())
    if manifest["notices_sha256"] != digest(out / "RUST-NOTICES.txt"):
        raise ValueError("Invalid RUST-NOTICES.txt digest")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--out", type=Path, required=True)
    out = parser.parse_args().out
    result = generate(out)
    print(json.dumps(review(out), indent=2))
    print(f"Rust notices: {len(result['packages'])} packages ({TARGET}).")
    if result["missing_license_files"]:
        print("Supplemented from pinned sources: " + ", ".join(result["missing_license_files"]))


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        print(error, file=sys.stderr)
        sys.exit(1)
