"""Bounded, versioned stdio transport for a native SIL controller."""

from dataclasses import dataclass
import math
import os
from pathlib import Path
from queue import Empty, Full, Queue
import re
import subprocess
from threading import Thread

import numpy as np

from simulation.control.virtual_sensors import sampling_steps


_ZERO = (0.0, 0.0, 0.0, 0.0)
_VERSION = b"SIL1"
_CAMERA_VERSION = b"SIL2"
_MAX_WIDTH = 1920
_MAX_HEIGHT = 1080
_RESPONSE_BYTES = 256
_NUMBER = re.compile(rb"[+-]?(?:[0-9]+(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?")


@dataclass(frozen=True, slots=True)
class CameraSample:
    time_s: float
    pixels: np.ndarray | None


class ForwardCameraStream:
    """Sample the raw forward camera on scheduled simulation ticks."""

    def __init__(self, sim, rate_hz):
        self.sim = sim
        self.timestep = float(sim.model.opt.timestep)
        self.sample_steps = sampling_steps(self.timestep, rate_hz, "Forward camera")
        self.last_sample_tick = None
        self.render_tick = None
        self.rendered = None

    def render(self, time_s):
        tick = round(time_s / self.timestep)
        if tick != self.render_tick:
            self.rendered = self.sim.frame(self.sim.forward_camera_id)
            self.render_tick = tick
        return self.rendered

    def __call__(self, time_s):
        tick = round(time_s / self.timestep)
        if tick % self.sample_steps or tick == self.last_sample_tick:
            return None
        self.last_sample_tick = tick
        available = self.sim.forward_camera_id >= 0 and self.sim.camera_available
        return CameraSample(time_s, self.render(time_s) if available else None)


def _number(value):
    if not math.isfinite(value):
        raise ValueError("non-finite SIL value")
    return format(value, ".17g")


def _sensor_fields(sample, now, values, count):
    if sample is None:
        return ["0", "-", *(["-"] * count)]
    timestamp = _number(sample.time_s)
    if not 0 <= sample.time_s <= now:
        raise ValueError("sensor time is outside the control interval")
    if not sample.valid:
        return ["1", timestamp, *(["-"] * count)]
    if len(values) != count:
        raise ValueError("unexpected number of sensor measurements")
    return ["2", timestamp, *map(_number, values)]


def encode_request(sequence, inputs, *, version=_VERSION):
    imu = inputs.imu
    distance = inputs.downward_range
    imu_values = (*imu.acceleration_m_s2, *imu.angular_velocity_rad_s) if imu is not None and imu.valid else ()
    range_values = (distance.distance_m,) if distance is not None and distance.valid else ()
    if inputs.schema_version != 1 or inputs.time_s < 0:
        raise ValueError("invalid SIL control input")
    fields = [
        version.decode("ascii"), str(sequence), _number(inputs.time_s),
        *_sensor_fields(imu, inputs.time_s, imu_values, 6),
        *_sensor_fields(distance, inputs.time_s, range_values, 1),
    ]
    return (" ".join(fields) + "\n").encode("ascii")


def encode_camera_request(sequence, inputs, camera):
    sensor_header = encode_request(sequence, inputs, version=_CAMERA_VERSION)
    if camera is None:
        fields = "0 - 0 0 0 - 0"
        payload = None
    else:
        if camera.time_s != inputs.time_s:
            raise ValueError("SIL camera sample must match the control tick")
        timestamp = _number(camera.time_s)
        if camera.pixels is None:
            fields = f"1 {timestamp} 0 0 0 - 0"
            payload = None
        else:
            pixels = camera.pixels
            if (not isinstance(pixels, np.ndarray) or pixels.dtype != np.uint8
                    or pixels.ndim != 3 or pixels.shape[2] != 3
                    or not 1 <= pixels.shape[0] <= _MAX_HEIGHT
                    or not 1 <= pixels.shape[1] <= _MAX_WIDTH):
                raise ValueError("SIL camera frame must be a bounded BGR8 image")
            height, width, _ = pixels.shape
            stride = width * 3
            payload = memoryview(np.ascontiguousarray(pixels)).cast("B")
            fields = f"2 {timestamp} {width} {height} {stride} BGR8 {payload.nbytes}"
    return sensor_header[:-1] + (" " + fields + "\n").encode("ascii"), payload


def decode_response(line, sequence, *, version=_VERSION):
    if len(line) > _RESPONSE_BYTES or not line.endswith(b"\n"):
        raise ValueError("missing or oversized SIL response")
    fields = line.split()
    if len(fields) != 6 or fields[:2] != [version, str(sequence).encode("ascii")]:
        raise ValueError("invalid SIL version, sequence, or command width")
    if not all(_NUMBER.fullmatch(value) for value in fields[2:]):
        raise ValueError("SIL rotor commands must be decimal numbers")
    command = tuple(map(float, fields[2:]))
    if not all(map(math.isfinite, command)):
        raise ValueError("SIL rotor commands must be finite")
    return command


class NativeController:
    """Run an explicitly selected executable. A transport fault latches zero thrust."""

    def __init__(self, executable, timeout_s=0.5):
        if not math.isfinite(timeout_s) or not 0 < timeout_s <= 10:
            raise ValueError("native controller timeout must be in (0, 10] seconds")
        executable = Path(executable).resolve(strict=True)
        if not executable.is_file() or (os.name == "nt" and executable.suffix.lower() != ".exe"):
            raise ValueError("native controller must be an executable file")
        self.timeout_s = timeout_s
        self.sequence = 0
        self.failure = None
        self.failure_event = None
        self.camera_source = None
        self._closed = False
        self._requests = Queue(maxsize=1)
        self._responses = Queue(maxsize=1)
        self._process = subprocess.Popen(
            [str(executable)], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
            cwd=executable.parent, creationflags=subprocess.CREATE_NO_WINDOW if os.name == "nt" else 0,
        )
        self._thread = Thread(target=self._exchange, name="native-sil-stdio", daemon=True)
        try:
            self._thread.start()
        except RuntimeError:
            self._process.kill()
            self._process.wait(timeout=2)
            self._process.stdin.close()
            self._process.stdout.close()
            raise

    def _exchange(self):
        try:
            with self._process.stdin as writer, self._process.stdout as reader:
                while (request := self._requests.get()) is not None:
                    header, payload = request
                    writer.write(header)
                    if payload is not None:
                        writer.write(payload)
                    writer.flush()
                    response = reader.readline(_RESPONSE_BYTES + 1)
                    self._responses.put_nowait(response)
                    if not response or not response.endswith(b"\n"):
                        break
        except (OSError, ValueError):
            try:
                self._responses.put_nowait(b"")
            except Full:
                pass

    def rotor_commands(self, inputs):
        if self._closed:
            return _ZERO
        kind = "protocol"
        exit_code = None
        try:
            exit_code = self._process.poll()
            if exit_code is not None:
                kind = "crash" if exit_code else "exit"
                raise ValueError(f"native controller exited with code {exit_code}")
            version = _VERSION
            if self.camera_source is None:
                request = (encode_request(self.sequence, inputs), None)
            else:
                version = _CAMERA_VERSION
                camera = self.camera_source(inputs.time_s)
                request = encode_camera_request(self.sequence, inputs, camera)
            self._requests.put_nowait(request)
            response = self._responses.get(timeout=self.timeout_s)
            if not response:
                # A pipe can reach EOF just before the process status becomes
                # visible. Capture its own status before forcing termination.
                try:
                    exit_code = self._process.wait(timeout=0.02)
                except subprocess.TimeoutExpired:
                    kind = "transport"
                else:
                    kind = "crash" if exit_code else "exit"
                    raise ValueError(f"native controller exited with code {exit_code}")
            command = decode_response(response, self.sequence, version=version)
        except Empty:
            kind = "timeout"
            self.failure = "native controller timed out"
        except (TypeError, ValueError, Full) as error:
            self.failure = str(error)
        else:
            self.sequence += 1
            return command
        self.failure_event = {"kind": kind, "time_s": inputs.time_s, "sequence": self.sequence,
                              "detail": self.failure}
        if exit_code is not None:
            self.failure_event["exit_code"] = exit_code
        if kind == "timeout":
            self.failure_event["timeout_s"] = self.timeout_s
        self.close()
        return _ZERO

    def close(self):
        if self._closed:
            return
        self._closed = True
        try:
            self._requests.put_nowait(None)
        except Full:
            pass
        try:
            self._process.kill()
        except ProcessLookupError:
            pass
        self._process.wait(timeout=2)
        self._thread.join(timeout=0.1)

    def __enter__(self):
        return self

    def __exit__(self, *_):
        self.close()
