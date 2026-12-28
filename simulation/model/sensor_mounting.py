"""Allowlisted Creative sensor modules and their rigid transforms."""

from dataclasses import dataclass
import math
import re

from simulation.model.component_definition import _object, _vector

TOF_ID = "pololu-3415"
CAMERA_ID = "raspberry-pi-camera-3"


@dataclass(frozen=True)
class ModuleProfile:
    kind: str
    mass_kg: float
    dimensions_m: tuple[float, float, float]
    color: str
    rates_hz: tuple[int, ...]


PROFILES = {
    TOF_ID: ModuleProfile("distance", .0005, (.0127, .01778, .002159), ".32 .12 .44 1", (1, 2, 5)),
    CAMERA_ID: ModuleProfile("camera", .004, (.025, .024, .0115), ".08 .32 .20 1", (5,)),
}


@dataclass(frozen=True)
class SensorMount:
    position_m: tuple[float, ...]
    orientation_wxyz: tuple[float, ...]
    sensor_id: str = TOF_ID
    sample_rate_hz: int = 5
    module_id: str = TOF_ID

    @property
    def slot_id(self):
        return self.sensor_id

    @property
    def profile(self):
        return PROFILES[self.module_id]

    @property
    def optical_center_m(self):
        # Both module types point out along their local +Z face.
        w, x, y, z = self.orientation_wxyz
        bore = (2 * (x*z + w*y), 2 * (y*z - w*x), 1 - 2 * (x*x + y*y))
        depth = self.profile.dimensions_m[2]
        return tuple(p + d * depth / 2 for p, d in zip(self.position_m, bore))

    def to_data(self):
        return {"module_id": self.module_id, "sensor_id": self.sensor_id,
                "sample_rate_hz": self.sample_rate_hz, "position_m": list(self.position_m),
                "orientation_wxyz": list(self.orientation_wxyz)}

    @classmethod
    def from_data(cls, data):
        data = _object(data, "sensor mount", {"module_id", "position_m", "orientation_wxyz",
                                              "sensor_id", "sample_rate_hz"})
        module_id = data.get("module_id")
        if not isinstance(module_id, str) or module_id not in PROFILES:
            raise ValueError("Only supported functional modules can be mounted in Creative mode")
        sensor_id = data.get("sensor_id", module_id)
        if not isinstance(sensor_id, str) or not re.fullmatch(r"[a-z0-9][a-z0-9-]{0,39}", sensor_id):
            raise ValueError("sensor_id must use 1–40 lowercase ASCII letters, digits or hyphens")
        rate = data.get("sample_rate_hz", 5)
        if type(rate) is not int or rate not in PROFILES[module_id].rates_hz:
            raise ValueError(f"{module_id}: unsupported sample_rate_hz")
        position = _vector(data.get("position_m"), "module position_m", 3)
        rotation = _vector(data.get("orientation_wxyz"), "module orientation_wxyz", 4)
        norm = math.hypot(*rotation)
        if not math.isclose(norm, 1.0, rel_tol=0, abs_tol=1e-6):
            raise ValueError("module orientation_wxyz must be a unit quaternion")
        return cls(position, tuple(value / norm for value in rotation), sensor_id, rate, module_id)
