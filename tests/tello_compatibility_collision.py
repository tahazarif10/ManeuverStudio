"""Verify that a known obstruction is rejected before the maneuver starts."""

from djitellopy import Tello

from tello_compatibility_api import rejected


drone = Tello(retry_count=1)
try:
    drone.connect()
    drone.takeoff()
    drone.move_up(63)
    rejected(drone.flip_forward, "insufficient flip clearance")
    assert drone.is_flying and drone.query_height() > 85
    drone.land()
    print("PASS obstructed flip rejected in hover; normal landing available", flush=True)
finally:
    drone.end()
