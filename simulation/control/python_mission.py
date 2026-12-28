"""Pass the existing Mission callbacks to the managed user process."""

import base64
from contextlib import contextmanager, redirect_stdout
import json
import queue
import runpy
import subprocess
import sys
from threading import Thread

import numpy as np


def json_value(value):
    if isinstance(value, np.ndarray):
        return value.tolist()
    if isinstance(value, np.generic):
        return value.item()
    raise TypeError(f"Cannot send {type(value).__name__} from the Python mission")


def serve(source, *, factory=None, output=None):
    output = output if output is not None else sys.stdout
    with redirect_stdout(sys.stderr):
        if factory is None:
            factory = runpy.run_path(str(source)).get("Mission")
        if not callable(factory):
            raise ValueError(f"{source} must define a Mission class")
        mission = factory()
        has_forward = callable(getattr(mission, "guide_forward", None))

        def respond(result=None):
            state = {name: getattr(mission, name) for name in
                     ("horizontal_velocity_target", "height_target", "landing_state")}
            state["heading_target_rad"] = getattr(mission, "heading_target_rad", None)
            state["motors_armed"] = getattr(mission, "motors_armed", True)
            print(json.dumps([state, result], default=json_value), file=output, flush=True)

        respond(has_forward)
        for line in sys.stdin:
            method, args = json.loads(line)
            if method == "guide":
                args[0] = None if args[0] is None else tuple(args[0])
                args[2], args[4] = np.asarray(args[2]), np.asarray(args[4])
            elif method == "guide_forward":
                shape, encoded = args[0]
                args[0] = np.frombuffer(base64.b64decode(encoded), dtype=np.uint8).reshape(shape).copy()
                args[2], args[4] = np.asarray(args[2]), np.asarray(args[4])
            elif method not in ("advance", "touchdown"):
                raise ValueError(f"Unknown Mission callback: {method}")
            respond(getattr(mission, method)(*args))


class PythonMission:
    def __init__(self, process):
        self.process = process
        self.responses = queue.Queue()
        Thread(target=self.read_responses, daemon=True).start()
        if not self.receive(15):
            self.guide_forward = None

    def read_responses(self):
        try:
            for line in self.process.stdout:
                self.responses.put(line)
        except (OSError, UnicodeError) as error:
            self.responses.put(error)
        finally:
            self.responses.put(None)

    def receive(self, timeout=5):
        try:
            line = self.responses.get(timeout=timeout)
        except queue.Empty as error:
            raise RuntimeError("Managed Python Mission callback timed out") from error
        if line is None:
            raise RuntimeError("Managed Python Mission exited. See controller output.")
        if isinstance(line, Exception):
            raise RuntimeError("Could not read the managed Python Mission response.") from line
        state, result = json.loads(line)
        self.horizontal_velocity_target = np.asarray(state["horizontal_velocity_target"])
        self.height_target = state["height_target"]
        self.landing_state = state["landing_state"]
        self.heading_target_rad = state["heading_target_rad"]
        self.motors_armed = state["motors_armed"]
        return result

    def call(self, method, *args):
        self.process.stdin.write(json.dumps([method, args], default=json_value) + "\n")
        self.process.stdin.flush()
        return self.receive()

    def advance(self, timestep):
        return self.call("advance", timestep)

    def touchdown(self, on_pad):
        return self.call("touchdown", on_pad)

    def guide(self, *args):
        return self.call("guide", *args)

    def guide_forward(self, frame, *args):
        payload = frame.shape, base64.b64encode(frame.tobytes()).decode("ascii")
        return self.call("guide_forward", payload, *args)


@contextmanager
def managed_mission(source):
    from simulation.control.managed_python import command

    source = source.resolve(strict=True)
    with subprocess.Popen(command("mission", source), cwd=source.parent, encoding="utf-8",
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=sys.stderr) as child:
        try:
            yield PythonMission(child)
        finally:
            child.stdin.close()
            try:
                child.wait(timeout=2)
            except subprocess.TimeoutExpired:
                child.kill()
                child.wait()
