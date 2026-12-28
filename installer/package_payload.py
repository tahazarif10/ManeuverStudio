"""Stage the tested Windows runtime and create a compressed installer payload."""

import argparse
import hashlib
import json
from importlib.metadata import distribution
from pathlib import Path, PurePosixPath
import shutil
import sys
import tarfile
import zipfile


ROOT = Path(__file__).resolve().parents[1]
RUNTIME_DISTRIBUTIONS = ("numpy", "mujoco", "mujoco-core", "glfw", "PyOpenGL")
# Keep the supported CLI launchers beside the shipped assets.
PROJECT_FILES = (
    "main.py", "studio_worker.py", "flight_diagnostics.py",
    "scene.xml", "worlds/laboratory.xml", "README.md", "robots/registry.json", "robots/quadrotor/robot.json", "robots/tello/robot.json",
    "components/batteries/tattu-taa23003s75x6.json", "examples/native_sil_hover.cpp",
    "components/profiles/ryze-tello-flight-battery.json",
    "components/profiles/ryze-tello-forward-camera.json",
    "components/profiles/ryze-tello-vision-positioning-system.json",
    "components/profiles/ryze-tello-downward-tof.json",
    "components/profiles/ryze-tello-imu.json",
    "components/profiles/ryze-tello-3044p-propellers.json",
    "components/profiles/ryze-tello-propeller-guards.json",
)


# Paths are relative to the repository and to the chosen worker staging root.
PROJECT_TREES = (
    ("missions", "*.py", "missions"),
    ("projects", "*.maneuver.json", "projects"),
    ("scenarios", "*.json", "scenarios"),
    ("robots/quadrotor", "*.xml", "robots/quadrotor"),
    ("robots/tello", "*.xml", "robots/tello"),
    ("simulation", "**/*.py", "simulation"),
)


NOTICE_SOURCE = ROOT / "installer" / "notices"
NOTICE_INPUTS = {
    "CPython 3.14.10 x64 embeddable ZIP":
        "90905e64a840557d8c1bc4f5b74db3d7ee85e3ffb217611cac1c7813acea4159",
    "opencv-python-headless 5.1.0.95 x64 wheel":
        "2fd11ce2e88feb28869ad5762a31546ce0062e7c55c130c425ccd3918a19e4fa",
}
WPF_PACK = "Microsoft.WindowsDesktop.App.Runtime.win-x64"
DOTNET_PACK = "Microsoft.NETCore.App.Runtime.win-x64"
SUPPLEMENTAL_NOTICES = (
    "README.md",
    "dotnet-wpf-10.0.10/THIRD-PARTY-NOTICES.TXT",
    "glfw-2.11.1/glfw-3.4-LICENSE.md",
    "opencv-5.1.0.95/harfbuzz-14.2.1-COPYING.txt",
    "opencv-5.1.0.95/harfbuzz-14.2.1-ms-use-COPYING.txt",
    "opencv-5.1.0.95/ipp-2026.1.0/EULA.rtf",
    "opencv-5.1.0.95/ipp-2026.1.0/third-party-programs.txt",
    "python-3.14.10/expat-2.9.0-COPYING.txt",
    "python-3.14.10/libtommath-UNLICENSE.txt",
    "python-3.14.10/mpdecimal-4.0.0-COPYRIGHT.txt",
    "python-3.14.10/openssl-3.5.9-ACKNOWLEDGEMENTS.md",
    "python-3.14.10/openssl-3.5.9-LICENSE.txt",
    "python-3.14.10/xz-5.2.5-COPYING.txt",
    "python-3.14.10/zlib-ng-2.2.4-LICENSE.md",
)


def verify_notice_input(path, label):
    with path.open("rb") as source:
        actual = hashlib.file_digest(source, "sha256").hexdigest()
    if actual != NOTICE_INPUTS[label]:
        raise ValueError(f"{label} differs from the verified notice input: {path.name}. "
                         "Review the supplemental notices for the input before packaging.")


def copy_notices(stage, nuget):
    deps = json.loads((stage / "ManeuverStudio.deps.json").read_text(encoding="utf-8"))
    packs = {}
    for package in (DOTNET_PACK, WPF_PACK):
        prefix = f"runtimepack.{package}/"
        versions = [name.removeprefix(prefix) for name in deps["libraries"] if name.startswith(prefix)]
        if len(versions) != 1:
            raise ValueError(f"Expected one published runtime pack for {package}.")
        packs[package] = versions[0]

    if packs[WPF_PACK] != "10.0.10" or distribution("glfw").version != "2.11.1":
        raise ValueError("Review the supplemental WPF or GLFW notices for the installed versions.")

    for package, version in packs.items():
        root = nuget / package.lower() / version
        package_notices = [notice for notice in root.iterdir() if notice.is_file()
                           and notice.name.lower().replace("-", "").startswith(("license", "thirdparty"))]
        if not any(notice.name.lower().startswith("license") for notice in package_notices):
            raise ValueError(f"Missing license for {package} {version}.")
        if package == DOTNET_PACK and not any(
                notice.name.lower().replace("-", "").startswith("thirdparty") for notice in package_notices):
            raise ValueError(f"Missing third-party notices for {package} {version}.")
        output = stage / "licenses" / package.lower() / version
        output.mkdir(parents=True, exist_ok=True)
        for notice in package_notices:
            shutil.copyfile(notice, output / notice.name)

    for name in SUPPLEMENTAL_NOTICES:
        source = NOTICE_SOURCE / name
        if not source.is_file() or source.stat().st_size == 0:
            raise ValueError(f"Missing or empty supplemental notice: {name}.")
        output = stage / "licenses" / "supplemental" / name
        output.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(source, output)


def keep(path):
    return (not any(part in {"__pycache__", "tests", "_tests"} for part in path.parts)
            and path.suffix not in {".pyc", ".pdb", ".pyi"}
            and not path.name.lower().startswith("opencv_videoio_ffmpeg"))


def destination(root, name):
    path = PurePosixPath(name.replace("\\", "/"))
    if path.is_absolute() or ".." in path.parts:
        raise ValueError(f"Unexpected package entry: {name}")
    output = root.joinpath(*path.parts).resolve()
    if not output.is_relative_to(root.resolve()):
        raise ValueError(f"Entry is outside the package: {name}")
    return output


def unpack(source, folder):
    with zipfile.ZipFile(source) as archive:
        for item in archive.infolist():
            path = PurePosixPath(item.filename)
            if item.is_dir() or not keep(path):
                continue
            output = destination(folder, item.filename)
            output.parent.mkdir(parents=True, exist_ok=True)
            with archive.open(item) as raw, output.open("wb") as target:
                shutil.copyfileobj(raw, target)


def copy_distribution(package, folder):
    dist = distribution(package)
    if dist.files is None:
        raise ValueError(f"No installed file manifest for {package}")
    for path in dist.files:
        if ".." in path.parts or not keep(path):
            continue
        source = dist.locate_file(path)
        if source.is_file():
            output = destination(folder, path.as_posix())
            output.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, output)


def copy_project_files(stage):
    for name in PROJECT_FILES:
        output = stage / name
        output.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(ROOT / name, output)
    for source_dir, pattern, install_dir in PROJECT_TREES:
        source_root = ROOT / source_dir
        for path in sorted(source_root.glob(pattern)):
            relative = path.relative_to(source_root)
            if not path.is_file() or any(
                part.startswith(".") or part == "__pycache__" for part in relative.parts
            ):
                continue
            output = stage / install_dir / relative
            output.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(path, output)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    for name in ("publish", "embedded", "opencv", "stage", "archive", "nuget"):
        parser.add_argument("--" + name, type=Path, required=True)
    args = parser.parse_args()
    verify_notice_input(args.embedded, "CPython 3.14.10 x64 embeddable ZIP")
    verify_notice_input(args.opencv, "opencv-python-headless 5.1.0.95 x64 wheel")
    stage = args.stage.resolve()
    shutil.copytree(args.publish, stage, ignore=shutil.ignore_patterns("*.pdb"))
    copy_project_files(stage)

    runtime = stage / "python"
    unpack(args.embedded, runtime)
    tag = f"python{sys.version_info.major}{sys.version_info.minor}"
    if not (runtime / f"{tag}.dll").is_file():
        raise ValueError("The embeddable Python ABI must match the development environment.")
    (runtime / f"{tag}._pth").write_text(f"{tag}.zip\n.\nLib/site-packages\n..\n", encoding="ascii")
    site = runtime / "Lib" / "site-packages"
    unpack(args.opencv, site)
    for name in RUNTIME_DISTRIBUTIONS:
        copy_distribution(name, site)

    copy_notices(stage, args.nuget)
    # The installer extracts the embedded interpreter first, then uses it to
    # expand this archive. Only include its customized path file and additions.
    with zipfile.ZipFile(args.embedded) as embedded:
        bootstrap_files = {f"python/{entry.filename}" for entry in embedded.infolist()
                           if not entry.is_dir() and entry.filename != f"{tag}._pth"}

    def exclude_bootstrap(info):
        return None if info.name in bootstrap_files else info

    with tarfile.open(args.archive, "w:xz", preset=6) as archive:
        for path in sorted(stage.iterdir()):
            archive.add(path, arcname=path.name, filter=exclude_bootstrap)
    runtime_bytes = sum(p.stat().st_size for p in runtime.rglob("*") if p.is_file())
    total_bytes = sum(p.stat().st_size for p in stage.rglob("*") if p.is_file())
    print(f"Payload bytes: {args.archive.stat().st_size}; installed Python: {runtime_bytes}; installed total: {total_bytes}")


if __name__ == "__main__":
    main()
