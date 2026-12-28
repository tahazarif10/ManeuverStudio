"""Stage application-owned worker files alongside a framework-dependent build."""

import argparse
from pathlib import Path
from runpy import run_path
import shutil

copy_project_files = run_path(str(Path(__file__).resolve().with_name("package_payload.py")))["copy_project_files"]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("app", type=Path)
    app = parser.parse_args().app
    if not (app / "ManeuverStudio.exe").is_file():
        parser.error("app must be the existing framework-dependent publish directory")
    worker = app / "worker"
    worker.mkdir()
    copy_project_files(worker)
    shutil.copyfile(Path(__file__).with_name("external_python.py"), worker / "external_python.py")


if __name__ == "__main__":
    main()
