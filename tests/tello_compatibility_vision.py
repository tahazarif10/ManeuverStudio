"""Use only onboard images and the published target dimensions to guide a flight."""

import logging
import math
import threading
import time

import cv2
import numpy as np
from djitellopy import Tello
from pupil_apriltags import Detector

from tello_compatibility_api import frame_at


TAG_SIZE = .22
# Calibrated 1280 × 720 simulator camera and printed target offset from the opening.
FOCAL = 360 / math.tan(math.radians(46.60 / 2))
K = np.array([[FOCAL, 0, 639.5], [0, FOCAL, 359.5], [0, 0, 1.]])
SQUARE = np.array([[-1, 1, 0], [1, 1, 0], [1, -1, 0], [-1, -1, 0]]) * TAG_SIZE / 2
TAG_OFFSET = .92 / 2 + TAG_SIZE * .625
FAMILIES = {
    "tag36h11": (cv2.aruco.DICT_APRILTAG_36h11, {17, 43}),
    "tag16h5": (cv2.aruco.DICT_APRILTAG_16h5, {5}),
    "tag25h9": (cv2.aruco.DICT_APRILTAG_25h9, {9}),
    "tag36h10": (cv2.aruco.DICT_APRILTAG_36h10, {25}),
}


def gray(frame):
    return cv2.cvtColor(frame, cv2.COLOR_RGB2GRAY)


def locate(detector, image):
    corners, ids, _ = detector.detectMarkers(image)
    if ids is None or 17 not in ids.ravel():
        return None
    corners = corners[ids.ravel().tolist().index(17)][0]
    height, width = image.shape
    scale = np.array([width / 1280, height / 720])
    intrinsics = K.copy()
    intrinsics[:2] *= scale[:, None]
    intrinsics[:2, 2] += (scale - 1) / 2
    ok, r, t = cv2.solvePnP(SQUARE, corners, intrinsics, None, flags=cv2.SOLVEPNP_IPPE_SQUARE)
    if not ok or not 1 < t[2, 0] < 4:
        return None
    center = t.ravel() + cv2.Rodrigues(r)[0] @ [0, -TAG_OFFSET, 0]
    return center, corners


def main():
    Tello.LOGGER.setLevel(logging.WARNING)
    detectors = {}
    pupil = {}
    for family, (dictionary, _) in FAMILIES.items():
        params = cv2.aruco.DetectorParameters()
        params.cornerRefinementMethod = cv2.aruco.CORNER_REFINE_SUBPIX
        detectors[family] = cv2.aruco.ArucoDetector(cv2.aruco.getPredefinedDictionary(dictionary), params)
        if family != "tag36h10":
            pupil[family] = Detector(families=family, quad_decimate=1)
    target = detectors["tag36h11"]

    drone = Tello(retry_count=1)
    try:
        drone.connect()
        drone.streamon()
        reader = drone.get_frame_read()
        drone.takeoff()
        time.sleep(.65)
        image = gray(frame_at(reader, (720, 1280, 3)))
        for family, detector in detectors.items():
            _, ids, _ = detector.detectMarkers(image)
            actual = set() if ids is None else set(ids.ravel())
            print(f"OpenCV {family} IDs {sorted(actual)}", flush=True)
            assert FAMILIES[family][1] <= actual
        for family, detector in pupil.items():
            tags = detector.detect(image, estimate_tag_pose=True,
                                   camera_params=(FOCAL, FOCAL, 639.5, 359.5),
                                   tag_size={"tag36h11": TAG_SIZE, "tag16h5": .22, "tag25h9": .28}[family])
            assert FAMILIES[family][1] <= {tag.tag_id for tag in tags}
            match = next(tag for tag in tags if tag.tag_id == min(FAMILIES[family][1]))
            assert np.isfinite(match.pose_t).all() and match.pose_t[2, 0] > 1
            assert match.corners.shape == (4, 2) and match.center.shape == (2,)
            print(f"pupil {family} IDs {[t.tag_id for t in tags]}", flush=True)
            if family == "tag36h11":
                assert abs(match.pose_t[2, 0] - locate(target, image)[0][2]) < .08

        high_depth = locate(target, image)[0][2]
        drone.streamoff()
        drone.set_video_resolution(Tello.RESOLUTION_480P)
        drone.streamon()
        low_reader = drone.get_frame_read()
        low_depth = locate(target, gray(frame_at(low_reader, (480, 854, 3))))[0][2]
        assert abs(high_depth - low_depth) < .07
        print(f"METRIC range 720p={high_depth:.3f} m 480p={low_depth:.3f} m", flush=True)
        drone.streamoff()
        drone.set_video_resolution(Tello.RESOLUTION_720P)
        drone.streamon()
        reader = drone.get_frame_read()
        image = gray(frame_at(reader, (720, 1280, 3)))

        # Mask half of the target in this genuine frame and test the actual decoder.
        pose, corners = locate(target, image)
        left, top = np.floor(corners.min(axis=0)).astype(int)
        right, bottom = np.ceil(corners.max(axis=0)).astype(int)
        occluded = image.copy()
        occluded[top:bottom + 1, left:(left + right) // 2] = 127
        assert locate(target, occluded) is None
        drone.rotate_clockwise(45)
        time.sleep(.45)
        assert locate(target, gray(reader.frame)) is None
        drone.rotate_counter_clockwise(45)
        time.sleep(.45)
        assert locate(target, gray(reader.frame)) is not None
        print("PASS occluded-frame rejection, live out-of-view loss and reacquisition", flush=True)

        stable = 0
        until = time.monotonic() + 13
        while time.monotonic() < until:
            observation = locate(target, gray(reader.frame))
            if observation is None:
                drone.send_rc_control(0, 0, 0, 0)
                stable = 0
            else:
                right, down, distance = observation[0]
                if abs(right) < .07 and abs(down) < .09:
                    drone.send_rc_control(0, 0, 0, 0)
                    stable += 1
                    if stable >= 5:
                        print(f"PASS calibrated gate pose right={right:.3f} down={down:.3f} range={distance:.3f}", flush=True)
                        track_traversal(drone, reader, target, distance)
                        break
                else:
                    stable = 0
                    steer = np.clip(np.round(np.array([right, -down]) * 130), -22, 22)
                    drone.send_rc_control(int(steer[0]), 0, int(steer[1]), 0)
            time.sleep(.12)
        else:
            raise AssertionError("Gate opening alignment did not stabilize")
        drone.land()
        print("PASS vision controller traversed its measured distance and landed", flush=True)
    finally:
        drone.end()


def track_traversal(drone, reader, target, distance):
    stop = threading.Event()
    history = []

    def track():
        previous = None
        while not stop.wait(.025):
            image = reader.frame
            if image is not previous and image.shape == (720, 1280, 3):
                history.append(locate(target, gray(image)) is not None)
            previous = image

    observer = threading.Thread(target=track)
    observer.start()
    try:
        drone.send_control_command(f"forward {round((distance + .55) * 100)}", timeout=18)
    finally:
        stop.set()
        observer.join()
    assert sum(history) >= 5 and not all(history[-5:]), history
    print(f"PASS flight tracking: {sum(history)}/{len(history)} sampled frames before and through loss", flush=True)


if __name__ == "__main__":
    main()
