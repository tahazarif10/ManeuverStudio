"""Focused SDK compatibility flight. Run via tello_compatibility.ps1 only."""

import logging
import time

import cv2
import numpy as np
from djitellopy import Tello, TelloException


def rejected(function, message):
    try:
        function()
    except TelloException as error:
        assert message in str(error), error
    else:
        raise AssertionError(f"Expected {message}")


def frame_at(reader, shape):
    until = time.monotonic() + 6
    while time.monotonic() < until:
        frame = reader.frame
        if frame is not None and frame.shape == shape and frame.std() > 5:
            return frame
        time.sleep(.025)
    raise AssertionError(f"No live frame of size {shape}")


def main():
    Tello.LOGGER.setLevel(logging.WARNING)
    drone = Tello(retry_count=1)
    try:
        drone.connect()
        assert drone.address[0] == "127.0.0.1"
        assert 0 < drone.get_battery() <= 100 and 0 < drone.query_battery() <= 100
        rejected(lambda: drone.move_forward(10), "out of range")
        rejected(lambda: drone.move_up(20), "flight state")
        rejected(drone.query_temperature, "temperature unavailable")
        rejected(drone.enable_mission_pads, "unsupported command")
        drone.send_keepalive()
        drone.set_video_direction(Tello.CAMERA_FORWARD)
        rejected(lambda: drone.set_video_direction(Tello.CAMERA_DOWNWARD), "camera unavailable")
        drone.set_video_resolution(Tello.RESOLUTION_480P)
        drone.set_video_fps(Tello.FPS_15)
        drone.set_video_bitrate(Tello.BITRATE_2MBPS)
        drone.streamon()
        reader = drone.get_frame_read()
        gray = cv2.cvtColor(frame_at(reader, (480, 854, 3)), cv2.COLOR_RGB2GRAY)
        assert gray.shape == (480, 854)
        drone.streamoff()
        assert not reader.worker.is_alive()
        drone.end()
        drone.connect()
        drone.set_video_resolution(Tello.RESOLUTION_720P)
        drone.set_video_fps(Tello.FPS_30)
        drone.set_video_bitrate(Tello.BITRATE_AUTO)
        drone.streamon()
        reader = drone.get_frame_read(with_queue=True, max_queue_len=3)
        frame_at(reader, (720, 1280, 3))
        drone.streamoff()
        assert not reader.worker.is_alive()
        print("PASS video settings, real 480p/720p frames, queue, reader cleanup and same-object reconnect", flush=True)

        drone.takeoff()
        drone.set_speed(60)
        assert drone.query_speed() == 60
        assert 40 <= drone.get_height() <= 85 and 40 <= drone.query_height() <= 85
        assert drone.get_distance_tof() > 0 and drone.query_distance_tof() > 0
        assert set(drone.query_attitude()) == {"pitch", "roll", "yaw"}
        assert drone.get_flight_time() > 0 and drone.query_flight_time() > 0
        assert abs(drone.get_barometer() - drone.query_barometer()) <= 5
        assert all(np.isfinite(getter()) for getter in (
            drone.get_pitch, drone.get_roll, drone.get_yaw, drone.get_speed_x, drone.get_speed_y,
            drone.get_speed_z, drone.get_acceleration_x, drone.get_acceleration_y,
            drone.get_acceleration_z, drone.get_barometer, drone.query_barometer))
        for move in (drone.move_up, drone.move_down, drone.move_left, drone.move_right,
                     drone.move_forward, drone.move_back):
            move(20)
        yaw = drone.get_yaw()
        drone.rotate_clockwise(35)
        assert -50 <= ((drone.get_yaw() - yaw + 180) % 360 - 180) <= -22
        drone.rotate_counter_clockwise(35)
        assert abs((drone.get_yaw() - yaw + 180) % 360 - 180) < 12
        start = time.monotonic()
        while time.monotonic() - start < .7:
            drone.send_rc_control(24, 24, 17, -18)
            time.sleep(.06)
        state = drone.get_current_state()
        assert abs(state["vgx"]) > 3 and abs(state["vgy"]) > 3 and state["vgz"] > 2
        drone.send_rc_control(0, 0, 0, 0)
        rejected(lambda: drone.go_xyz_speed(3, 5, 0, 30), "coordinates out of range")
        drone.go_xyz_speed(-30, 20, 0, 45)
        rejected(lambda: drone.curve_xyz_speed(30, 0, 0, 60, 0, 0, 40), "error")
        # A quarter arc with a 0.6 m radius and a midpoint near 45 degrees.
        drone.curve_xyz_speed(42, 18, 0, 60, 60, 0, 45)
        rejected(drone.flip_forward, "insufficient flip clearance")
        drone.land()
        print("PASS telemetry, six directions, both rotations, four-axis RC, go, curve, invalid-command recovery and land", flush=True)
    finally:
        drone.end()

    drone = Tello(retry_count=1)
    try:
        drone.connect()
        drone.takeoff()
        drone.emergency()
        time.sleep(.9)
        assert drone.get_height() < 15
        rejected(drone.takeoff, "flight state")
        print("PASS new-client reconnect, emergency motor stop and latched takeoff rejection", flush=True)
    finally:
        drone.end()


if __name__ == "__main__":
    main()
