"""Studio Tello SDK example: detect a tag, then brake using Creative ToF."""

import json
import os
import time

import cv2
from djitellopy import Tello

from simulation.simulator_api import discover_sensors, read_sensor


def fresh(sensor_id, previous=-1, timeout=1.5):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        sample = read_sensor(sensor_id)
        if sample and sample.valid and sample.time_s > previous:
            return sample
        time.sleep(.025)
    raise RuntimeError(f"No fresh valid sample from {sensor_id}")


def main():
    # Studio supplies the simulated endpoint. Keep this example on loopback.
    host = os.environ.get("MANEUVER_TELLO_HOST")
    if host != "127.0.0.1":
        raise RuntimeError("Run this example through the Studio Tello SDK workflow.")
    catalog = {sensor.sensor_id: (sensor.kind, sensor.unit) for sensor in discover_sensors()}
    expected = {"front": ("distance", "m"), "down": ("distance", "m"), "tag-camera": ("camera", "rgb8")}
    if any(catalog.get(sensor_id) != spec for sensor_id, spec in expected.items()):
        raise RuntimeError("Mount both ToF sensors and the camera with the example IDs.")

    detector = cv2.aruco.ArucoDetector(cv2.aruco.getPredefinedDictionary(cv2.aruco.DICT_APRILTAG_36h11))
    drone = Tello(host=host)
    drone.address = (host, int(os.environ["MANEUVER_TELLO_COMMAND_PORT"]))
    drone.connect()
    drone.takeoff()
    try:
        camera_time = -1
        deadline = time.monotonic() + 4
        while time.monotonic() < deadline:
            image = fresh("tag-camera", camera_time)
            camera_time = image.time_s
            _, ids, _ = detector.detectMarkers(cv2.cvtColor(image.rgb, cv2.COLOR_RGB2GRAY))
            if ids is not None and 42 in ids:
                break
        else:
            raise RuntimeError("The added camera did not detect AprilTag 42.")

        start = front = fresh("front")
        floor = fresh("down")
        print(json.dumps({"tag": 42, "camera_s": camera_time, "front_s": front.time_s,
                          "down_s": floor.time_s, "front_m": front.value, "down_m": floor.value}), flush=True)

        deadline = time.monotonic() + 9
        refreshed = time.monotonic()
        while front.value > .72:
            if time.monotonic() > deadline or time.monotonic() - refreshed > .65:
                raise RuntimeError("Approach timed out or the front sample became stale.")
            drone.send_rc_control(0, 22, 0, 0)
            time.sleep(.035)
            sample = read_sensor("front")
            if sample is not None and sample.time_s > front.time_s:
                if not sample.valid:
                    raise RuntimeError(f"Front ranging failed: {sample.status}")
                front = sample
                refreshed = time.monotonic()

        drone.send_rc_control(0, 0, 0, 0)
        time.sleep(1)
        settled = fresh("front", front.time_s)
        floor = fresh("down", floor.time_s)
        print(json.dumps({"braked": True, "start_m": start.value, "trigger_m": front.value,
                          "settled_m": settled.value, "settled_s": settled.time_s,
                          "floor_m": floor.value, "floor_s": floor.time_s}), flush=True)
        # Leave time to test Studio Stop while hovering. Otherwise land below.
        time.sleep(6)
    finally:
        drone.send_rc_control(0, 0, 0, 0)
        drone.land()


if __name__ == "__main__":
    main()
