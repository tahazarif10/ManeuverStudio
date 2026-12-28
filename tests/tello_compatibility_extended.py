"""Verify physical SDK flips, watchdog, and actual video delivery."""

import logging
import threading
import time

import numpy as np
from djitellopy import Tello

from tello_compatibility_api import frame_at, rejected


def observe_flip(drone, method, axis, sign):
    states = []
    done = threading.Event()

    def sample():
        while not done.wait(.018):
            state = drone.get_current_state()
            if all(key in state for key in ("pitch", "roll", "h")):
                states.append(tuple(state[key] for key in ("pitch", "roll", "h")))

    observer = threading.Thread(target=sample)
    observer.start()
    try:
        method()
    finally:
        done.set()
        observer.join()
    assert any(abs(roll) >= 130 for _, roll, _ in states), states
    # SDK Euler pitch folds at 90 degrees. Reconstruct the signed pitch
    # rotation from gravity, then unwrap across the +/-180 degree boundary.
    pitch, roll = np.radians(np.asarray(states)[:, :2]).T
    angle = np.arctan2(np.sin(pitch), np.cos(pitch) * np.cos(roll)) if axis == 0 else roll
    phase = np.degrees(np.unwrap(angle))
    assert 330 <= sign * (phase[-1] - phase[0]) <= 390, (method.__name__, phase)
    assert abs(drone.get_pitch()) < 12 and abs(drone.get_roll()) < 12 and drone.get_height() > 85
    print(f"PASS {method.__name__}: inversion, direction and stable recovery", flush=True)


def main():
    Tello.LOGGER.setLevel(logging.WARNING)
    drone = Tello(retry_count=1)
    try:
        drone.connect(wait_for_state=False)
        assert 0 < drone.query_battery() <= 100
        rejected(drone.flip_forward, "stable hover")
        drone.takeoff()
        rejected(drone.flip_forward, "insufficient flip clearance")
        rejected(lambda: drone.flip("u"), "invalid flip direction")
        drone.move_up(63)
        for method, axis, sign in (
            (drone.flip_forward, 0, 1), (drone.flip_back, 0, -1),
            (drone.flip_left, 1, -1), (drone.flip_right, 1, 1),
        ):
            observe_flip(drone, method, axis, sign)

        drone.streamon()
        reader = drone.get_frame_read(with_queue=True, max_queue_len=8)
        frame_at(reader, (720, 1280, 3))
        start = time.monotonic()
        received = polls = 0
        while time.monotonic() - start < 5:
            frame = reader.frame
            polls += 1
            if isinstance(frame, np.ndarray) and frame.shape == (720, 1280, 3):
                received += 1
            drone.send_rc_control(0, 0, 0, 10)
            time.sleep(.007)
        duration = time.monotonic() - start
        print(f"METRIC SDK decoded frames delivered {received/duration:.2f} FPS; polling {polls/duration:.2f} Hz", flush=True)
        assert received > 50
        drone.send_control_command("stop")
        drone.streamoff()
        assert not reader.worker.is_alive()
        # Two keepalives span longer than the 15 s watchdog without movement.
        time.sleep(8.1)
        drone.send_keepalive()
        time.sleep(8.1)
        assert drone.query_height() > 85
        drone.land()
        print("PASS stop, no-state connect, video decoder exit, keepalive across watchdog interval", flush=True)
    finally:
        drone.end()


if __name__ == "__main__":
    main()
