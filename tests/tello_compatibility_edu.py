"""Use the unmodified public DJITelloPy mission-pad API."""

import logging
import time

from djitellopy import Tello

from tello_compatibility_api import rejected


def observation(drone, mid):
    deadline = time.monotonic() + 2
    while time.monotonic() < deadline:
        state = drone.get_current_state()
        if state.get("mid") == mid:
            return state
        time.sleep(.04)
    raise AssertionError(f"Expected pad {mid}, got {drone.get_current_state()}")


def main():
    Tello.LOGGER.setLevel(logging.WARNING)
    drone = Tello(retry_count=1)
    try:
        drone.connect()
        rejected(lambda: drone.set_mission_pad_detection_direction(0), "disabled")
        drone.enable_mission_pads()
        observation(drone, -1)
        rejected(lambda: drone.set_mission_pad_detection_direction(1), "forward mission pad detection unavailable")
        drone.set_mission_pad_detection_direction(0)
        drone.takeoff()
        observation(drone, 1)
        assert drone.get_mission_pad_id() == 1
        assert 50 < drone.get_mission_pad_distance_z() < 80
        rejected(lambda: drone.go_xyz_speed_mid(0, 0, 63, 50, 8), "not detected")
        drone.go_xyz_speed_mid(22, 0, 63, 50, 1)
        observation(drone, 1)
        assert 18 <= drone.get_mission_pad_distance_x() <= 26
        assert abs(drone.get_mission_pad_distance_y()) < 5
        # Coincident waypoints are degenerate even when hover drifts off the commanded line.
        rejected(lambda: drone.curve_xyz_speed_mid(28, 0, 63, 28, 0, 63, 50, 1), "circle")
        # A 3 cm lateral offset makes a tight arc below the SDK minimum radius of 50 cm.
        rejected(lambda: drone.curve_xyz_speed_mid(25, 3, 63, 28, 0, 63, 50, 1), "radius")
        drone.go_xyz_speed_yaw_mid(28, 0, 63, 45, 0, 1, 2)
        state = observation(drone, 2)
        assert abs(state["x"]) <= 5 and abs(state["y"]) <= 5 and 58 <= state["z"] <= 68
        assert abs(int(state["mpry"].split(",")[2])) < 6
        assert 25 <= drone.get_yaw() <= 39
        # Leave the documented altitude range, then recover downward detection.
        drone.move_up(70)
        observation(drone, -1)
        drone.move_down(70)
        observation(drone, 2)
        drone.disable_mission_pads()
        time.sleep(.2)
        assert "mid" not in drone.get_current_state()
        drone.land()
        print("PASS EDU ID, cm coordinates, orientation, go, handoff, invalid arc, range loss/recovery, disable", flush=True)
    finally:
        drone.end()


if __name__ == "__main__":
    main()
