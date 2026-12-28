"""Raspberry Pi Camera Module 3 Standard pinhole projection."""

import math
import xml.etree.ElementTree as ET

import mujoco

from simulation.simulator_api import SensorInfo

CAMERA_PREFIX = "module_camera."
WIDTH, HEIGHT = 640, 360
RATE_HZ = 5
FX = (WIDTH / 2) / math.tan(math.radians(66 / 2))
FY = (HEIGHT / 2) / math.tan(math.radians(41 / 2))
INTRINSICS = {"width": WIDTH, "height": HEIGHT, "fx": FX, "fy": FY,
              "cx": (WIDTH - 1) / 2, "cy": (HEIGHT - 1) / 2}



def sensor_scene_options():
    """Exclude MuJoCo range visualization from physical camera images."""
    option = mujoco.MjvOption()
    option.flags[mujoco.mjtVisFlag.mjVIS_RANGEFINDER] = False
    return option


def add_camera(body, mount):
    w, x, y, z = mount.orientation_wxyz
    # Compose a half-turn about local X so MuJoCo's -Z camera looks out of +Z.
    ET.SubElement(body, "camera", name=f"{CAMERA_PREFIX}{mount.sensor_id}", mode="fixed",
                  pos=" ".join(map(str, mount.optical_center_m)),
                  quat=" ".join(map(str, (-x, w, z, -y))),
                  resolution=f"{WIDTH} {HEIGHT}", sensorsize="0.0064 0.0036",
                  focalpixel=f"{FX:.12g} {FY:.12g}")


def camera_sensor(model):
    for camera in range(model.ncam):
        name = mujoco.mj_id2name(model, mujoco.mjtObj.mjOBJ_CAMERA, camera)
        if name and name.startswith(CAMERA_PREFIX):
            return camera, SensorInfo(name.removeprefix(CAMERA_PREFIX), "camera", "rgb8", RATE_HZ, INTRINSICS)
    return None
