"""Exercise the stock frame reader in a dedicated loopback-only process."""

from importlib.metadata import version
import json
import os
import socket
import sys
import time

import cv2
import numpy as np

from tello_djitellopy_client import LOOPBACK, restrict_network


def report(**fields):
    print(json.dumps(fields), flush=True)


def next_frame(reader, timeout=4.0):
    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        frame = reader.frame
        if frame is not None and frame.shape == (720, 1280, 3):
            return frame
        time.sleep(0.002)
    raise AssertionError("No decoded 1280x720 frame")


def visible_marker(reader, detector, expected, *, below_y=0):
    deadline = time.monotonic() + 4.0
    while time.monotonic() < deadline:
        frame = next_frame(reader)
        gray = cv2.cvtColor(frame, cv2.COLOR_RGB2GRAY)
        corners, ids, _ = detector.detectMarkers(gray)
        if ids is not None:
            for marker_corners, tag_id in zip(corners, ids.flatten()):
                center_y = float(marker_corners[0, :, 1].mean())
                if tag_id == expected and center_y > below_y:
                    return frame, center_y
    raise AssertionError(f"AprilTag {expected} did not appear in decoded frames")


def run(command_port, video_port):
    restrict_network()
    from djitellopy import Tello

    assert version("djitellopy") == "2.5.0"
    tello = Tello(host=LOOPBACK, vs_udp=video_port)
    tello.address = (LOOPBACK, command_port)
    tello.VS_UDP_IP = LOOPBACK
    # FFmpeg uses localaddr for its actual unicast bind, independent of Python's socket audit.
    tello.vs_udp_port = f"{video_port}?localaddr={LOOPBACK}&sources={LOOPBACK}"
    detector = cv2.aruco.ArucoDetector(cv2.aruco.getPredefinedDictionary(cv2.aruco.DICT_APRILTAG_36h11))
    cv2.setNumThreads(1)
    first_frames = []
    observed_tags = []
    try:
        tello.connect()
        report(pid=os.getpid())
        report(profile="baseline_start")
        time.sleep(2.5)
        report(profile="baseline_end")
        for cycle in range(3):
            start = time.monotonic()
            tello.streamon()
            reader = tello.get_frame_read(with_queue=True, max_queue_len=8)
            next_frame(reader)
            first_frames.append(time.monotonic() - start)
            if cycle == 0:
                visible_marker(reader, detector, 42)
                warm_until = time.monotonic() + 0.6
                while time.monotonic() < warm_until:
                    next_frame(reader)
                report(profile="stream_start")
                count = 0
                start = time.monotonic()
                while time.monotonic() - start < 3.0:
                    next_frame(reader)
                    count += 1
                delivered_fps = count / (time.monotonic() - start)
                report(profile="stream_end")
                before, ground_y = visible_marker(reader, detector, 42)
                for index, expected in enumerate((7, 42, 7, 42, 7, 42, 7)):
                    report(cue=index, expected=expected)
                    after, ground_y = visible_marker(reader, detector, expected)
                    detected_ns = time.perf_counter_ns()
                    difference = np.max(cv2.absdiff(before, after))
                    assert difference > 50, difference
                    report(detected=index, ns=detected_ns)
                    observed_tags.append(expected)
                    before = after
                tello.takeoff()
                _, hover_y = visible_marker(reader, detector, 7, below_y=ground_y + 100)
                hover_cm = tello.query_height()
                assert 58 <= hover_cm <= 62, hover_cm
                tello.land()
                assert tello.query_height() == 0
            else:
                visible_marker(reader, detector, 7)
            # Stop the stock reader while frames still arrive so its decoder can close.
            reader.stop()
            reader.worker.join(3.0)
            assert not reader.worker.is_alive()
            tello.streamoff()
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as probe:
                probe.bind((LOOPBACK, video_port))
                probe.settimeout(0.25)
                try:
                    probe.recv(2048)
                except socket.timeout:
                    pass
                else:
                    raise AssertionError("Video still arrived after streamoff")
        report(result={"first_frame_s": first_frames, "fps": delivered_fps, "tags": observed_tags,
                       "hover_cm": hover_cm, "tag_shift_px": round(hover_y - ground_y)})
    finally:
        tello.end()


if __name__ == "__main__":
    run(int(sys.argv[1]), int(sys.argv[2]))
