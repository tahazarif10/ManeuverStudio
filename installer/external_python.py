"""Check the explicitly selected interpreter before starting an app worker."""

import ctypes
from importlib import import_module, metadata
from pathlib import Path
import os
import platform
import runpy
import struct
import subprocess
import sys


PACKAGES = (
    (("numpy",), "2.5.5", "numpy"),
    (("opencv-python", "opencv-python-headless", "opencv-contrib-python-headless", "opencv-contrib-python"), "5.1.0.95", "cv2"),
    (("mujoco",), "4.2.0", "mujoco"),
    (("mujoco-core",), "4.2.0", None),
    (("glfw",), "2.11.1", "glfw"),
    (("PyOpenGL",), "4.0.0", "OpenGL"),
)

# The mujoco wheel also declares Studio and its web client as dependencies.
SETUP_DEPENDENCIES = ("mujoco-studio==4.2.0", "mujoco-studio-wasm==4.2.0", "websockets==17.4")


def interpreter_errors():
    if (sys.platform != "win32" or platform.machine().lower() not in {"amd64", "x86_64"}
            or struct.calcsize("P") != 8 or sys.version_info[:2] != (3, 14)
            or sys.implementation.name != "cpython"):
        return [f"Expected Windows x64 CPython 3.14. Found {sys.version.split()[0]} "
                f"({sys.implementation.name}, {sys.platform}, {platform.machine()}, "
                f"{struct.calcsize('P') * 8}-bit)."]
    return []


VC_RUNTIME_EXIT = 11
VC_RUNTIME_URL = "https://aka.ms/vc14/vc_redist.x64.exe"


def windows_runtime_errors():
    # Probe the machine's x64 runtime. Python can carry its own vcruntime DLLs
    # without the C++ standard library DLLs needed by MuJoCo.
    for dll in ("msvcp140.dll", "msvcp140_atomic_wait.dll"):
        try:
            ctypes.WinDLL(dll, winmode=0x800)  # LOAD_LIBRARY_SEARCH_SYSTEM32
        except OSError as error:
            return [f"Microsoft Visual C++ x64 Redistributable is missing or damaged ({dll}). "
                    f"Install or repair it from {VC_RUNTIME_URL}, then retry. {error}"]
    return []


def validate():
    errors = []
    for names, expected, _ in PACKAGES:
        installed = {}
        for name in names:
            try:
                installed[name] = metadata.version(name)
            except metadata.PackageNotFoundError:
                pass
        if len(installed) != 1 or next(iter(installed.values())) != expected:
            found = ", ".join(f"{name} {version}" for name, version in installed.items()) or "none"
            errors.append(f"Expected {' or '.join(names)} {expected}. Found {found}.")
    if not errors:
        for _, _, module in PACKAGES:
            if module is not None:
                try:
                    import_module(module)
                except Exception as error:
                    errors.append(f"Could not load {module}: {error}")
    return errors


def setup(environment):
    if environment.exists():
        raise ValueError("The setup environment already exists. Retry with a new location.")
    print("Creating an isolated virtual environment.")
    subprocess.run([sys.executable, "-I", "-m", "venv", str(environment)], check=True)
    python = environment / "Scripts" / "python.exe"
    pins = [f"{names[-1]}=={version}" for names, version, _ in PACKAGES]
    clean_env = {key: value for key, value in os.environ.items() if not key.upper().startswith("PIP_")}
    clean_env["PIP_CONFIG_FILE"] = os.devnull
    print("Downloading pinned wheels from PyPI, including GUI-enabled OpenCV contrib.")
    subprocess.run([str(python), "-I", "-u", "-m", "pip", "--disable-pip-version-check",
                    "--no-input", "install", "--index-url", "https://pypi.org/simple",
                    "--only-binary=:all:", "--no-deps", *SETUP_DEPENDENCIES, *pins], env=clean_env, check=True)
    print("Validating the new environment.")
    subprocess.run([str(python), "-I", "-m", "pip", "check"], env=clean_env, check=True)
    subprocess.run([str(python), "-B", "-E", str(Path(__file__).resolve()), "--check"], check=True)


def main():
    args = sys.argv[1:]
    installing = len(args) == 2 and args[0] == "--setup"
    errors = interpreter_errors()
    if not errors and (runtime_errors := windows_runtime_errors()):
        print(*runtime_errors, sep="\n", file=sys.stderr)
        return VC_RUNTIME_EXIT
    if not errors and not installing:
        errors = validate()
    if errors:
        print("External Python prerequisites failed. Select a compatible Windows x64 interpreter.",
              *errors, sep="\n", file=sys.stderr)
        return 2
    if installing:
        try:
            setup(Path(args[1]))
        except (OSError, ValueError, subprocess.CalledProcessError) as error:
            print(f"Setup failed. Check the output above, connection to PyPI, and Python's venv support, "
                  f"then retry. {error}", file=sys.stderr)
            return 3
        return 0
    if args == ["--check"]:
        print("External Python is compatible.")
        return 0
    sys.argv.pop(0)
    runpy.run_path(str(Path(sys.argv[0])), run_name="__main__")
    return 0


if __name__ == "__main__":
    sys.exit(main())
