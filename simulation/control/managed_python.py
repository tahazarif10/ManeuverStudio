"""Entry point for user Python, separate from the simulator interpreter."""

import atexit
from contextlib import ExitStack
import json
import os
from pathlib import Path
import runpy
import struct
import sys
from threading import Lock


PYTHON = Path(__file__).resolve().parents[2] / ".runtime" / "Python313" / "python.exe"


def command(mode, source):
    if not PYTHON.is_file():
        raise FileNotFoundError(f"Managed Python is missing at {PYTHON}. Run setup.ps1 from the repository root.")
    return [str(PYTHON), "-I", "-B", "-u", "-X", "utf8", str(Path(__file__).resolve()), mode, str(source)]


def prepare_source(source, arguments):
    source = Path(source).resolve(strict=True)
    os.chdir(source.parent)
    sys.argv[:] = [str(source), *arguments]
    sys.path.insert(0, str(source.parent))
    return source


def controller_protocol(resources):
    """Keep control messages separate from Python, native and child output."""
    sys.stdout.flush()
    protocol = resources.enter_context(os.fdopen(os.dup(sys.stdout.fileno()), "w",
                                                encoding="utf-8", buffering=1))
    os.dup2(sys.stderr.fileno(), sys.stdout.fileno())
    sys.stdout = sys.stderr
    return protocol


def run_sdk_controller(source, arguments, *, automatic=False):
    control = Path(__file__).resolve().parent
    # Keep direct script imports and the optional simulator API available.
    if sys.path and Path(sys.path[0]).resolve() == control:
        sys.path.pop(0)
    source = prepare_source(source, arguments)
    sys.path.append(str(control.parents[1]))
    resources = ExitStack()
    # CPython waits for user non-daemon threads before closing the session.
    atexit.register(resources.close)
    protocol = controller_protocol(resources) if automatic else sys.stdout
    sdk_mode = None
    start_lock = Lock()
    callback_selected = False

    def await_simulator(mode):
        nonlocal sdk_mode
        with start_lock:
            if callback_selected:
                raise RuntimeError("SDK scripts must start Tello before entering the Mission callback contract.")
            if sdk_mode is None:
                print(mode, file=protocol, flush=True)
                line = sys.stdin.readline()
                if not line:
                    raise RuntimeError("The simulation stopped before the Tello SDK became ready.")
                ready = json.loads(line)
                if ready.get("sensor_snapshot"):
                    os.environ["MANEUVER_MODULE_SENSOR_SNAPSHOT"] = ready["sensor_snapshot"]
                sdk_mode = mode
            return sdk_mode

    sdk_session = runpy.run_path(str(control / "tello_client.py"))["sdk_session"]
    resources.enter_context(sdk_session(await_simulator if automatic else None))
    if os.environ.get("MANEUVER_STUDIO_CONTROLLER_DISPLAY"):
        try:
            from simulation.control.display_router import route_controller_display
        except ImportError as error:
            print(f"Integrated OpenCV preview unavailable: {error}. Using native Python.", file=sys.stderr)
        else:
            resources.enter_context(route_controller_display())
    namespace = runpy.run_path(str(source), run_name="__main__")
    if automatic and sdk_mode is None and callable(factory := namespace.get("Mission")):
        # Use the same loaded module when switching to the callback contract.
        with start_lock:
            if sdk_mode is not None:
                return
            callback_selected = True
            print("mission", file=protocol, flush=True)
        runpy.run_path(str(control / "python_mission.py"))["serve"](source, factory=factory, output=protocol)


def main():
    if (Path(sys.executable).resolve() != PYTHON.resolve() or sys.version_info[:3] != (3, 13, 17)
            or struct.calcsize("P") != 8 or not sys._is_gil_enabled() or not sys.flags.no_user_site):
        raise RuntimeError(f"Expected managed CPython 3.13.17 x64 with the GIL at {PYTHON}.")
    mode, raw_path = sys.argv[1:3]
    arguments = sys.argv[3:]
    source = Path(raw_path).resolve(strict=True)
    control = Path(__file__).resolve().parent
    if sys.platform == "win32" and mode in ("sdk", "simulation", "mission"):
        runpy.run_path(str(control / "controller_job.py"))["own_controller_process_tree"]()
    if mode in ("sdk", "simulation"):
        run_sdk_controller(source, arguments, automatic=mode == "simulation")
    elif mode == "mission":
        block_physical_tello()
        resources = ExitStack()
        atexit.register(resources.close)
        protocol = controller_protocol(resources)
        runpy.run_path(str(control / "python_mission.py"))["serve"](
            prepare_source(source, arguments), output=protocol)
    elif mode == "script":
        block_physical_tello()
        runpy.run_path(str(prepare_source(source, arguments)), run_name="__main__")
    else:
        raise ValueError(f"Unknown managed Python mode {mode!r}")


def block_physical_tello():
    from djitellopy import Tello, TelloException

    def require_simulation(self, *args, **kwargs):
        raise TelloException("Run the Python controller in a Tello simulation to use DJITelloPy.")

    Tello.__init__ = require_simulation


if __name__ == "__main__":
    main()
