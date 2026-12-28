"""Original loopback fixture for red-gate segmentation and HighGUI shutdown."""

import os
import time

import cv2
import numpy as np
from djitellopy import Tello


def main():
    print(f"Controller PID: {os.getpid()}", flush=True)
    drone = Tello(host="127.0.0.1")
    try:
        drone.connect()
        drone.streamon()
        reader = drone.get_frame_read()
        deadline = time.monotonic() + 24
        while time.monotonic() < deadline:
            rgb = reader.frame
            if rgb is None:
                time.sleep(.025)
                continue
            image = cv2.resize(rgb, (640, 480), interpolation=cv2.INTER_AREA)
            hsv = cv2.cvtColor(image, cv2.COLOR_RGB2HSV)
            hue, saturation, value = cv2.split(hsv)
            red = ((hue <= 9) | (hue >= 170)) & (saturation >= 115) & (value >= 60)
            mask = red.astype(np.uint8) * 255
            display = cv2.cvtColor(image, cv2.COLOR_RGB2BGR)
            if cv2.countNonZero(mask) >= 200:
                x, y, width, height = cv2.boundingRect(mask)
                point = x + width // 2, y + height // 2
                cv2.drawMarker(display, point, (0, 255, 0))
                print(f"Gate: {point}", flush=True)
            cv2.imshow("Frame", display)
            cv2.imshow("Mask", mask)
            if cv2.waitKey(35) & 0xFF == ord("q"):
                return
        raise TimeoutError("HighGUI did not receive q")
    finally:
        try:
            drone.end()
        finally:
            cv2.destroyAllWindows()


if __name__ == "__main__":
    main()
