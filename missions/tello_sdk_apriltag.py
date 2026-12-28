"""Detect an AprilTag from the simulated Tello's actual forward video."""

import os
import time

import cv2
from djitellopy import Tello


def main():
    host = os.environ["MANEUVER_TELLO_HOST"]
    if host != "127.0.0.1":
        raise RuntimeError("The example requires the local Maneuver Studio simulator.")
    video_port = int(os.environ["MANEUVER_TELLO_VIDEO_PORT"] or "0")
    if not video_port:
        raise RuntimeError("Enable SDK forward video in Programming.")
    cv2.setNumThreads(1)
    detector = cv2.aruco.ArucoDetector(cv2.aruco.getPredefinedDictionary(cv2.aruco.DICT_APRILTAG_36h11))
    drone = Tello(host=host, retry_count=1, vs_udp=video_port)
    drone.address = (host, int(os.environ["MANEUVER_TELLO_COMMAND_PORT"]))
    drone.VS_UDP_IP = host
    drone.vs_udp_port = f"{video_port}?localaddr={host}&sources={host}"
    reader = None
    try:
        drone.connect()
        drone.takeoff()
        print(f"Hovering at {drone.query_height()} cm")
        drone.streamon()
        reader = drone.get_frame_read(with_queue=True, max_queue_len=4)
        deadline = time.monotonic() + 5.0
        while time.monotonic() < deadline:
            image = reader.frame
            if image is not None and image.shape == (720, 1280, 3):
                corners, ids, _ = detector.detectMarkers(cv2.cvtColor(image, cv2.COLOR_RGB2GRAY))
                if ids is not None and 42 in ids:
                    center = corners[ids.flatten().tolist().index(42)][0].mean(axis=0)
                    print(f"OpenCV detected AprilTag 42 at ({center[0]:.1f}, {center[1]:.1f}) px")
                    break
            time.sleep(0.01)
        else:
            raise RuntimeError("AprilTag 42 is missing from the forward camera. Open the Tello SDK AprilTag flight example.")
        time.sleep(2)
        drone.send_control_command("forward 40", timeout=15)
        print("Forward 40 cm complete")
        time.sleep(2)
        drone.land()
        print("Touchdown confirmed")
    finally:
        if reader is not None:
            reader.stop()
            reader.worker.join(timeout=3)
        drone.end()


if __name__ == "__main__":
    main()
