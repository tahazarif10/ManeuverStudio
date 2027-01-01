"""Build beta release payloads from the verified source setup and its canonical publish."""
import argparse
import base64
import csv
import gzip
import hashlib
from importlib.metadata import distributions
from pathlib import Path, PurePosixPath
from ntpath import isreserved
import subprocess
import re
import xml.etree.ElementTree as ET
import zipfile

from runpy import run_path

policy = run_path(str(Path(__file__).with_name("package_payload.py")))
PROJECT_FILES, PROJECT_TREES = policy["PROJECT_FILES"], policy["PROJECT_TREES"]

BETA = "8808f50cc993a83fd6677135b81b84980d3a5e9b"
PYTHONS = {
    "313": ("3.13.17", "managed", "9e35319bffedab8b36ad44d8f377cb4f1733bcec257a0b6d04d94f01486ddb38"),
    "314": ("3.14.10", "internal", "90905e64a840557d8c1bc4f5b74db3d7ee85e3ffb217611cac1c7813acea4159"),
}


def digest(data):
    return hashlib.sha256(data).hexdigest()


def package(output, catalog, name, targets, files, previous, owners):
    fingerprints = {}
    for path, content in sorted(files.items()):
        parts = path.split("/")
        if any(part in {"", ".", ".."} or part.endswith((".", " ")) for part in parts) or any(
                char in path for char in '\\:*?"<>|') or isreserved(path):
            raise ValueError(f"Invalid installation path: {path}")
        if isinstance(content, Path):
            with content.open("rb") as source:
                checksum = hashlib.file_digest(source, "sha256").hexdigest()
            size = content.stat().st_size
        else:
            checksum, size = digest(content), len(content)
        fingerprints[path] = (checksum, size)

    groups = {}
    for target in targets:
        remaining = []
        for path, fingerprint in fingerprints.items():
            destination = (PurePosixPath(target) / path).as_posix()
            key = destination.casefold()
            if key in owners:
                owner, expected = owners[key]
                if fingerprint != expected:
                    raise ValueError(f"Conflicting installation path: {destination} ({owner}, {name})")
                continue
            owners[key] = (name, fingerprint)
            remaining.append(path)
        if remaining:
            groups.setdefault(tuple(remaining), []).append(target)

    for index, (paths, group_targets) in enumerate(groups.items(), 1):
        component = name if len(groups) == 1 else f"{name}-part-{index}"
        item = ET.SubElement(catalog, "package", name=component + ".zip", targets="|".join(group_targets))
        for path in paths:
            checksum, size = fingerprints[path]
            ET.SubElement(item, "file", path=path, sha=checksum, size=str(size))
        write_component(output, catalog, component, item, files, previous)


def write_component(output, catalog, name, item, files, previous):
    tag = catalog.get("version")
    if previous:
        for old in previous:
            if old.get("targets") == item.get("targets") and [x.attrib for x in old] == [x.attrib for x in item]:
                item.attrib.update(old.attrib)
                return
    archive = output / item.get("name")
    with zipfile.ZipFile(archive, "w") as bundle:
        for f in item:
            path = f.get("path")
            content = files[path]
            data = content.read_bytes() if isinstance(content, Path) else content
            if len(data) != int(f.get("size")) or digest(data) != f.get("sha"):
                raise ValueError(f"File changed while packaging: {path}")
            bundle.writestr(zipfile.ZipInfo(path), data, compress_type=zipfile.ZIP_DEFLATED, compresslevel=8)
    with archive.open("rb") as source:
        checksum = hashlib.file_digest(source, "sha256").hexdigest()
    item.set("sha", checksum)
    item.set("size", str(archive.stat().st_size))
    if catalog.get("protocol"):
        asset = f"{name}-{checksum[:16]}.zip"
        archive.replace(output / asset)
        item.set("name", asset)
        item.set("tag", "v" + tag)



def supplemental_notices(root, tracked):
    for name in policy["SUPPLEMENTAL_NOTICES"]:
        notice = root / "installer/notices" / name
        if notice.relative_to(root).as_posix() not in tracked or not notice.is_file() or not notice.stat().st_size:
            raise ValueError(f"Missing, empty or untracked supplemental notice: {name}")
        yield "licenses/" + name, notice


def runtime_file(name):
    p = PurePosixPath(name)
    return (not set(p.parts).intersection({"bin", "tests", "_tests", "__pycache__", "testdata"})
            and p.suffix.lower() not in {".pyc", ".pdb", ".whl", ".lib", ".pyi"}
            and not p.name.endswith("_test.py") and not p.name.startswith("test_")
            and p.name not in {"direct_url.json", "uv_cache.json", "uv_build.json"})


def main(root, output, version=None, previous_path=None, notes=None, runtime_root=None,
         build_root=None):
    git = ["git", "-c", "safe.directory=" + root.as_posix(), "-C", str(root)]
    commit = subprocess.check_output(git + ["rev-parse", "HEAD"], text=True).strip()
    if not version and commit != BETA:
        raise ValueError("Select the approved v0.2.0-beta source checkout.")
    if subprocess.check_output(git + ["diff", "HEAD", "--name-only"]):
        raise ValueError("The release source has tracked changes.")
    tracked = set(subprocess.check_output(git + ["ls-files", "-z"]).decode().split("\0"))
    if version and not re.fullmatch(r"(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?", version):
        raise ValueError("Expected major.minor.patch with optional prerelease identifiers.")
    catalog = ET.Element("release", version=version or "0.2.0-beta", commit=commit)
    previous = []
    runtime_root = runtime_root or root
    if version:
        catalog.attrib.update(protocol="1", platform="win-x64")
        ET.SubElement(catalog, "notes").text = notes.read_text(encoding="utf-8") if notes else ""
        if previous_path:
            previous = ET.parse(previous_path).getroot().findall("package")
    owners = {}
    def add(name, targets, files):
        package(output, catalog, name, targets, files, previous, owners)
    build_root = build_root or root
    publish = build_root / "dist/studio"
    app, framework = {}, {}
    for line in (publish / ".maneuver-managed-build").read_text(encoding="utf-8-sig").splitlines():
        p = PurePosixPath(line.replace("\\", "/"))
        if p.suffix == ".pdb":
            continue
        if p.is_absolute() or ".." in p.parts or ":" in line:
            raise ValueError(line)
        group = app if p.name.startswith(("ManeuverStudio", "ICSharpCode.")) or p.parts[0] == "Assets" else framework
        group[p.as_posix()] = publish / p
    if not {"ManeuverStudio.exe", "ManeuverStudio.dll"} <= app.keys() or "coreclr.dll" not in framework:
        raise ValueError("Expected the self-contained canonical publish.")
    for name in set(PROJECT_FILES) | {"LICENSE.md", "NOTICE.md", "THIRD_PARTY_NOTICES.md"}:
        if name not in tracked:
            raise ValueError(name)
        app[name] = root / name
    for folder, pattern, target in PROJECT_TREES:
        for p in (root / folder).glob(pattern):
            if p.relative_to(root).as_posix() in tracked:
                app[(Path(target) / p.relative_to(root / folder)).as_posix()] = p
    app.update(supplemental_notices(root, tracked))
    for pack in ("microsoft.windowsdesktop.app.runtime.win-x64", "microsoft.netcore.app.runtime.win-x64"):
        folder = build_root / ".cache/installer/nuget" / pack / "10.0.10"
        for p in folder.iterdir():
            if p.name.upper().replace("-", "").startswith(("LICENSE", "THIRDPARTY")):
                framework["licenses/" + pack + "/" + p.name] = p
        if not any(k.startswith("licenses/" + pack + "/LICENSE") for k in framework):
            raise ValueError("Missing .NET notices: " + pack)
    add("studio" if version else "studio-beta", ["."], app)
    add("dotnet-desktop-10.0.10", ["."], framework)
    for tag, (python_version, role, archive_hash) in PYTHONS.items():
        dest = ".runtime/Python" + tag
        site = runtime_root / dest / "Lib/site-packages"
        archive = runtime_root / ".runtime/downloads" / f"python-{python_version}-embed-amd64.zip"
        if digest(archive.read_bytes()) != archive_hash:
            raise ValueError("Unexpected embedded Python archive")
        with zipfile.ZipFile(archive) as embedded:
            files = {x.filename: embedded.read(x) for x in embedded.infolist() if not x.is_dir()}
        config = runtime_root / dest / f"python{tag}._pth"
        expected_paths = [f"python{tag}.zip", ".", "Lib/site-packages", "import site"]
        if role == "internal":
            expected_paths.append(r"..\..")
        if config.read_text(encoding="ascii").splitlines() != expected_paths:
            raise ValueError(f"Unexpected interpreter search path in {config.name}")
        files[config.name] = config
        add("python-" + python_version, [dest], files)
        packages = {d.metadata["Name"].lower().replace("_", "-"): d for d in distributions(path=[str(site)])}
        requirements = (root / f"installer/{role}-python.requirements.txt").read_text().splitlines()
        # MuJoCo core owns files shared with its metapackage. This retains the existing core ZIP.
        requirements.sort(key=lambda line: not line.startswith("mujoco-core=="))
        for requirement in requirements:
            name, expected = requirement.split()[0].lower().split("==")
            dist = packages[name]
            if dist.version != expected:
                raise ValueError(f"{name} must be {expected}")
            files = {}
            for path, fingerprint, _ in csv.reader(dist.read_text("RECORD").splitlines()):
                if not runtime_file(path):
                    continue
                if Path(path).is_absolute() or ".." in PurePosixPath(path).parts:
                    raise ValueError(path)
                src = site / path
                if fingerprint:
                    actual = base64.urlsafe_b64encode(hashlib.sha256(src.read_bytes()).digest()).decode().rstrip("=")
                    if fingerprint != "sha256=" + actual:
                        raise ValueError("Wheel RECORD mismatch: " + path)
                elif not path.endswith(".dist-info/RECORD"):
                    raise ValueError("Unsigned wheel entry: " + path)
                files[path] = src
            targets = [dest + "/Lib/site-packages"]
            if name == "av" and role == "managed":
                targets.append(dest + "/simulator-encoder")
            add(f"{name}-{expected}-py{tag}", targets, files)
    data = ET.tostring(catalog, encoding="utf-8")
    (output / "catalog.gz").write_bytes(gzip.compress(data, mtime=0))
    if version:
        (output / "win-x64.xml").write_bytes(data)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--version")
    parser.add_argument("--previous", type=Path)
    parser.add_argument("--notes", type=Path)
    parser.add_argument("--runtime-root", type=Path)
    parser.add_argument("--build-root", type=Path)
    args = parser.parse_args()
    main(args.source.resolve(), args.output.resolve(), args.version, args.previous, args.notes,
         args.runtime_root, args.build_root)
