"""Experimental Pololu #3415 carrier model, independent of the Tello SDK."""

import math
import xml.etree.ElementTree as ET

import mujoco

from simulation.control.virtual_sensors import sampling_steps
from simulation.model.sensor_mounting import PROFILES, TOF_ID
from simulation.simulator_api import SensorInfo, SensorReading

DIMENSIONS_M = PROFILES[TOF_ID].dimensions_m
RANGE_MIN_M = 0.04
RANGE_MAX_M = 4.0
SITE_NAME = f"module_optics.{TOF_ID}"
SENSOR_PREFIX = "module_tof."


def add_optics(scene, body, mount):
    site = f"module_optics.{mount.sensor_id}"
    ET.SubElement(body, "site", name=site, size=".0005", rgba="0 0 0 0",
                  pos=" ".join(map(str, mount.optical_center_m)), quat=" ".join(map(str, mount.orientation_wxyz)))
    sensor = scene.find("sensor")
    if sensor is None:
        sensor = ET.SubElement(scene, "sensor")
    ET.SubElement(sensor, "rangefinder",
                  name=f"{SENSOR_PREFIX}{mount.sensor_id}.{mount.sample_rate_hz}", site=site)


class ModuleRangefinder:
    @classmethod
    def all_from_model(cls, model):
        modules = []
        for sensor in range(model.nsensor):
            name = mujoco.mj_id2name(model, mujoco.mjtObj.mjOBJ_SENSOR, sensor)
            if name and name.startswith(SENSOR_PREFIX):
                sensor_id, rate = name.removeprefix(SENSOR_PREFIX).rsplit(".", 1)
                modules.append(cls(model, sensor, sensor_id, int(rate)))
        return tuple(modules)

    def __init__(self, model, sensor, sensor_id, rate):
        self.info = SensorInfo(sensor_id, "distance", "m", rate)
        self.address = int(model.sensor_adr[sensor])
        self.timestep = float(model.opt.timestep)
        self.period = sampling_steps(self.timestep, rate, "Pololu ToF")

    def sample(self, sensordata, time_s):
        tick = round(time_s / self.timestep)
        if tick % self.period:
            return None
        raw = float(sensordata[self.address])
        if not math.isfinite(raw) or raw < 0:
            status = "no_return"
        elif not RANGE_MIN_M <= raw <= RANGE_MAX_M:
            status = "out_of_range"
        else:
            status = "valid"
        return SensorReading(self.info.sensor_id, self.info.kind, self.info.unit, self.info.sample_rate_hz,
                             tick * self.timestep, round(raw, 3) if status == "valid" else None, status)
