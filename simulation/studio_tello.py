"""Lifecycle management for a Studio flight driven through the loopback Tello SDK."""

from contextlib import ExitStack, contextmanager
from importlib import import_module
import os
from pathlib import Path
import subprocess
import sys

from simulation.control.managed_python import PYTHON, command
from simulation.tello_sdk import COMMAND_PORT, LOOPBACK, STATE_PORT, VIDEO_PORT, command_socket


def check_ports(video):
    with ExitStack() as stack:
        ports = (COMMAND_PORT, STATE_PORT, VIDEO_PORT) if video else (COMMAND_PORT, STATE_PORT)
        for port in ports:
            # The stock client opens these ports after launch. Fail early with the exact port.
            stack.enter_context(command_socket(port, STATE_PORT if port != STATE_PORT else COMMAND_PORT))


@contextmanager
def controller_process(source, udp, video, *, sensor_snapshot_path=None, automatic=False):
    env = os.environ.copy()
    env.pop("MANEUVER_MODULE_SENSOR_SNAPSHOT", None)
    if sensor_snapshot_path is not None:
        env["MANEUVER_MODULE_SENSOR_SNAPSHOT"] = str(sensor_snapshot_path)
    env.update(MANEUVER_TELLO_HOST=LOOPBACK,
               MANEUVER_TELLO_COMMAND_PORT=str(udp.getsockname()[1]),
               MANEUVER_TELLO_VIDEO_PORT=str(VIDEO_PORT) if video else "")
    source = source.resolve(strict=True)
    if not automatic:
        describe_connection(udp, video)
    with subprocess.Popen(command("simulation" if automatic else "sdk", source),
                          cwd=source.parent, env=env, encoding="utf-8",
                          stdin=subprocess.PIPE if automatic else subprocess.DEVNULL,
                          stdout=subprocess.PIPE if automatic else sys.stderr, stderr=sys.stderr) as child:
        try:
            yield child
        finally:
            if child.poll() is None:
                if sys.platform == "win32":
                    try:
                        subprocess.run(["taskkill.exe", "/PID", str(child.pid), "/T", "/F"],
                                       stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL,
                                       stderr=subprocess.DEVNULL, timeout=2, check=False)
                    except (OSError, subprocess.TimeoutExpired):
                        pass
                if child.poll() is None:
                    child.kill()
                child.wait()


def describe_connection(udp, video):
    print(f"Tello SDK command {LOOPBACK}:{udp.getsockname()[1]} · state UDP {STATE_PORT}"
          + (f" · video UDP {VIDEO_PORT}" if video else ""), file=sys.stderr, flush=True)


def validate_controller(video, *, check_listener_ports=True):
    if not PYTHON.is_file():
        raise FileNotFoundError(f"Managed Python is missing at {PYTHON}. Run installer/Install-ManagedPython.ps1.")
    if video:
        encoder = PYTHON.parent / "simulator-encoder"
        if not (encoder / "av").is_dir():
            raise ValueError(f"Managed SDK video encoder is missing at {encoder}.")
        # This folder contains only the pinned ABI3 codec for the internal worker.
        if str(encoder) not in sys.path:
            sys.path.insert(0, str(encoder))
        try:
            import_module("av").CodecContext.create("libx264", "w")
        except Exception as error:
            raise ValueError(f"Simulator SDK video encoder unavailable: {error}") from error
    if check_listener_ports:
        check_ports(video)
