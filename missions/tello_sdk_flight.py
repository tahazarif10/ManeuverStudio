"""Fly the simulated Tello using the stock DJITelloPy client."""

import os
import time

from djitellopy import Tello


def main():
    host = os.environ["MANEUVER_TELLO_HOST"]
    if host != "127.0.0.1":
        raise RuntimeError("The starter requires the local Maneuver Studio simulator.")
    drone = Tello(host=host, retry_count=1)
    drone.address = (host, int(os.environ["MANEUVER_TELLO_COMMAND_PORT"]))
    try:
        drone.connect()
        drone.takeoff()
        print(f"Hovering at {drone.query_height()} cm")
        time.sleep(2)
        # Discrete moves can take longer than DJITelloPy's default seven seconds.
        drone.send_control_command("forward 40", timeout=15)
        print("Forward 40 cm complete")
        drone.land()
        print("Touchdown confirmed")
    finally:
        drone.end()


if __name__ == "__main__":
    main()
