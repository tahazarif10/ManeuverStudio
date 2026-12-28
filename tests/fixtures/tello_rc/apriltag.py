"""Original loopback fixture for calibrated AprilTag alignment and flight."""

import math
import os
import time

import cv2
import numpy as np
from djitellopy import Tello
from pupil_apriltags import Detector


def axis(displacement, tolerance):
    if abs(displacement) <= tolerance:
        return 0
    return int(math.copysign(min(24, max(5, round(abs(displacement) * 170))), displacement))


def range_after_alignment(drone, reader):
    detector = Detector(families="tag36h11", nthreads=1)
    deadline = time.monotonic() + 28
    stable = 0
    while time.monotonic() < deadline:
        rgb = reader.frame
        if rgb is None:
            time.sleep(.025)
            continue
        height, width = rgb.shape[:2]
        fx = height / (2 * math.tan(math.radians(46.60 / 2)))
        cx, cy = (width - 1) / 2, (height - 1) / 2
        gray = cv2.cvtColor(rgb, cv2.COLOR_RGB2GRAY)
        display = cv2.cvtColor(rgb, cv2.COLOR_RGB2BGR)
        targets = detector.detect(gray, estimate_tag_pose=True,
                                  camera_params=(fx, fx, cx, cy), tag_size=.16)
        target = next((item for item in targets if item.tag_id == 42), None)
        if target is not None:
            outline = np.rint(target.corners).astype(np.int32)
            cv2.polylines(display, [outline], True, (0, 255, 0), 2)
        cv2.imshow("frame", display)
        cv2.waitKey(1)
        if target is None:
            drone.send_rc_control(0, 0, 0, 0)
            stable = 0
        else:
            dx, dy = np.rint(target.center - (cx, cy)).astype(int)
            print(f"error_x={dx}  error_y={dy}", flush=True)
            right, down, distance = target.pose_t.ravel()
            lateral, climb = axis(right, .028), axis(-down, .032)
            drone.send_rc_control(lateral, 0, climb, 0)
            stable = stable + 1 if lateral == climb == 0 else 0
            if stable >= 5 and math.isfinite(distance) and distance > 0:
                return float(distance)
        time.sleep(.095)
    raise TimeoutError("AprilTag 42 did not reach stable alignment")


def main():
    print(f"Controller PID: {os.getpid()}", flush=True)
    drone = Tello(host="127.0.0.1", retry_count=1)
    try:
        drone.connect()
        drone.streamon()
        reader = drone.get_frame_read()
        drone.takeoff()
        drone.move_down(45)
        distance = range_after_alignment(drone, reader)
        print(f"Distance to gate: {distance * 100:.1f} cm", flush=True)
        drone.move_up(30)
        travel = max(20, min(500, round(distance * 100 + 20)))
        print(f"Moving forward: {travel} cm", flush=True)
        drone.move_forward(travel)
        drone.land()
    finally:
        try:
            drone.end()
        finally:
            cv2.destroyAllWindows()


if __name__ == "__main__":
    main()
