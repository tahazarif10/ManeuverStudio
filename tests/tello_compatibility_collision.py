"""Verify that admitted acrobatics fail safe on actual geometric contact."""

import time

from djitellopy import Tello

from tello_compatibility_api import rejected


drone = Tello(retry_count=1)
try:
    drone.connect()
    drone.takeoff()
    drone.move_up(63)
    rejected(drone.flip_forward, "flip collision")
    assert not drone.is_flying
    time.sleep(1.0)
    rejected(drone.takeoff, "invalid flight state")
    assert drone.get_height() < 15
    print("PASS admitted flip contacted fixture, cut all motors and latched takeoff rejection", flush=True)
finally:
    drone.end()
