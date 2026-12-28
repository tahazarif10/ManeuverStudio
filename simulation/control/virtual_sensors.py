"""Simulation-clock interface for ideal virtual sensors."""

from dataclasses import dataclass

import mujoco
import math
import xml.etree.ElementTree as ET


@dataclass(frozen=True, slots=True)
class ImuSample:
    time_s: float
    sample_rate_hz: float
    valid: bool
    acceleration_m_s2: tuple[float, float, float] | None
    angular_velocity_rad_s: tuple[float, float, float] | None
    sensor_id: str = "quadrotor.imu"
    schema_version: int = 1
    frame: str = "body: +X forward, +Y left, +Z up"


@dataclass(frozen=True, slots=True)
class RangeSample:
    time_s: float
    sample_rate_hz: float
    valid: bool
    distance_m: float | None
    sensor_id: str = "quadrotor.range.downward"
    schema_version: int = 1
    frame: str = "body: ray along -Z"


_SITE = "virtual_imu_mount"
_ACCEL = "virtual_imu_acceleration"
_GYRO = "virtual_imu_angular_velocity"
_RANGE_SITE = "virtual_range_mount"
_RANGE = "virtual_range_downward"


def _mount_site(scene, root_body, site_name, quat):
    body = scene.find(f"./worldbody/body[@name='{root_body}']")
    if body is None:
        raise ValueError("virtual sensors require the registered robot root body")
    ET.SubElement(body, "site", name=site_name, pos="0 0 0", quat=quat,
                  size="0.001", rgba="0 0 0 0")
    sensors = scene.find("sensor")
    return ET.SubElement(scene, "sensor") if sensors is None else sensors


def add_ideal_imu(scene, root_body):
    """Install a site at the robot's body origin, aligned with its axes."""
    sensors = _mount_site(scene, root_body, _SITE, "1 0 0 0")
    ET.SubElement(sensors, "accelerometer", name=_ACCEL, site=_SITE)
    ET.SubElement(sensors, "gyro", name=_GYRO, site=_SITE)


def add_downward_rangefinder(scene, root_body):
    """Rotate the MuJoCo site +Z ray to the robot's body -Z direction."""
    if scene.find(f"./sensor/rangefinder[@name='{_RANGE}']") is not None:
        return
    sensors = _mount_site(scene, root_body, _RANGE_SITE, "0 1 0 0")
    ET.SubElement(sensors, "rangefinder", name=_RANGE, site=_RANGE_SITE)


class DownwardRangefinder:
    @staticmethod
    def installed(model):
        return mujoco.mj_name2id(model, mujoco.mjtObj.mjOBJ_SENSOR, _RANGE) >= 0

    def __init__(self, model, *, robot_model_id="quadrotor"):
        self.sensor_id = f"{robot_model_id}.range.downward"
        self.timestep = float(model.opt.timestep)
        self.address = int(model.sensor(_RANGE).adr[0])

    def sample(self, sensordata, time_s):
        distance = float(sensordata[self.address])
        valid = math.isfinite(distance) and distance >= 0
        tick_time = round(time_s / self.timestep) * self.timestep
        return RangeSample(tick_time, 1 / self.timestep, valid, distance if valid else None, sensor_id=self.sensor_id)


def sampling_steps(timestep, rate_hz, name):
    invalid_rate = f"{name} sampling rate must be a finite positive number of Hz"
    if isinstance(rate_hz, bool) or not isinstance(rate_hz, (int, float)):
        raise ValueError(invalid_rate)
    try:
        rate_hz = float(rate_hz)
    except OverflowError as error:
        raise ValueError(invalid_rate) from error
    if not math.isfinite(rate_hz) or rate_hz <= 0:
        raise ValueError(invalid_rate)
    interval = 1 / rate_hz / timestep
    if not math.isfinite(interval) or interval < 1 or not math.isclose(
            interval, round(interval), rel_tol=0, abs_tol=1e-9):
        raise ValueError(f"{name} sampling period must be a whole number of physics steps")
    return round(interval)


class IdealImu:
    def __init__(self, model, rate_hz, *, robot_model_id="quadrotor"):
        self.sensor_id = f"{robot_model_id}.imu"
        self.timestep = float(model.opt.timestep)
        self.sample_steps = sampling_steps(self.timestep, rate_hz, "IMU")
        self.rate_hz = 1 / (self.sample_steps * self.timestep)
        self.accel_start = int(model.sensor(_ACCEL).adr[0])
        self.gyro_start = int(model.sensor(_GYRO).adr[0])

    def sample(self, sensordata, time_s):
        tick = round(time_s / self.timestep)
        if tick % self.sample_steps:
            return None
        acceleration = tuple(map(float, sensordata[self.accel_start:self.accel_start + 3]))
        angular_velocity = tuple(map(float, sensordata[self.gyro_start:self.gyro_start + 3]))
        valid = all(map(math.isfinite, (*acceleration, *angular_velocity)))
        return ImuSample(tick * self.timestep, self.rate_hz, valid,
                         acceleration if valid else None, angular_velocity if valid else None, sensor_id=self.sensor_id)
