"""Simulator-only sensor discovery and measurement API for Python controllers."""

import base64
from dataclasses import dataclass
import json
import os
from pathlib import Path


@dataclass(frozen=True)
class SensorInfo:
    sensor_id: str
    kind: str
    unit: str
    sample_rate_hz: int
    intrinsics: dict | None = None


@dataclass(frozen=True)
class SensorReading:
    sensor_id: str
    kind: str
    unit: str
    sample_rate_hz: int
    time_s: float
    value: float | None
    status: str

    @property
    def valid(self) -> bool:
        return self.status == "valid"

    @property
    def distance_m(self) -> float | None:
        return self.value if self.kind == "distance" and self.unit == "m" else None


@dataclass(frozen=True)
class CameraReading:
    sensor_id: str
    time_s: float
    status: str
    rgb: object | None

    @property
    def valid(self) -> bool:
        return self.status == "valid" and self.rgb is not None


def _read_camera(sensor_id, folder):
    try:
        packet = json.loads((folder / f"camera-{sensor_id}.json").read_bytes())
    except FileNotFoundError:
        return None
    rgb = None
    if packet["status"] == "valid":
        import cv2
        import numpy as np

        png = np.frombuffer(base64.b64decode(packet["png"]), dtype=np.uint8)
        bgr = cv2.imdecode(png, cv2.IMREAD_COLOR)
        if bgr is not None:
            rgb = cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)
        else:
            packet["status"] = "decode_error"
    return CameraReading(sensor_id, packet["time_s"], packet["status"], rgb)


def _snapshot():
    location = os.environ.get("MANEUVER_MODULE_SENSOR_SNAPSHOT")
    if location:
        try:
            return json.loads(Path(location).read_text(encoding="utf-8"))
        except FileNotFoundError:
            pass
    return {"sensors": {}, "readings": {}}


def discover_sensors() -> tuple[SensorInfo, ...]:
    """Return the functional sensor instances installed for this controller."""
    return tuple(SensorInfo(**info) for info in _snapshot()["sensors"].values())


def read_sensor(sensor_id: str) -> SensorReading | CameraReading | None:
    """Read the latest sample by ID; raise KeyError for an uninstalled ID.

    None means the sensor has yet to sample. A returned sample has a
    simulation timestamp and either a value or an explicit invalid status.
    """
    snapshot = _snapshot()
    if sensor_id not in snapshot["sensors"]:
        raise KeyError(f"No installed simulator sensor {sensor_id!r}")
    if snapshot["sensors"][sensor_id]["kind"] == "camera":
        return _read_camera(sensor_id, Path(os.environ["MANEUVER_MODULE_SENSOR_SNAPSHOT"]).parent)
    reading = snapshot["readings"].get(sensor_id)
    return SensorReading(**reading) if reading is not None else None


def read_module_tof() -> SensorReading | None:
    """Convenience for a single distance module. Select an ID for multiple."""
    ids = [sensor.sensor_id for sensor in discover_sensors() if sensor.kind == "distance"]
    if len(ids) > 1:
        raise ValueError("Multiple distance modules installed; call read_sensor with a sensor ID")
    return read_sensor(ids[0]) if ids else None
