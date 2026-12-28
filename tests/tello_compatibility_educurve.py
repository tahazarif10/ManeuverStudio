"""Validate a successful pad-relative curve and nearest-pad selection."""

import time

from djitellopy import Tello

from tello_compatibility_edu import observation


drone = Tello(retry_count=1)
try:
    drone.connect()
    drone.enable_mission_pads()
    drone.takeoff()
    observation(drone, 1)
    drone.curve_xyz_speed_mid(-18, 42, 63, -60, 60, 63, 45, -2)
    observation(drone, -1)
    time.sleep(.2)
    drone.land()
    print("PASS accepted mission-pad curve and nearest-pad selection, lost detection beyond pad range", flush=True)
finally:
    drone.end()
