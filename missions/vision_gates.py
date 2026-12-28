"""Use the forward camera to align with cyan gates and fly through them."""

import cv2
import numpy as np


GATE_OUTER_WIDTH = 1.48  # metres, for monocular distance estimation


def find_gate(frame):
    """Return the bounds of the largest complete cyan gate in the image."""
    hsv = cv2.cvtColor(frame, cv2.COLOR_BGR2HSV)
    mask = cv2.inRange(hsv, (79, 85, 65), (101, 255, 255))
    contours, _ = cv2.findContours(mask, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
    height, width = mask.shape
    for contour in sorted(contours, key=cv2.contourArea, reverse=True):
        x, y, w, h = cv2.boundingRect(contour)
        if w < 35:
            continue
        if x < 3 or y < 3 or x + w + 3 >= width or y + h + 3 >= height:
            if w > 100 and h > 70:
                # A clipped near gate can enclose a farther, complete frame.
                return None
            continue
        if not 0.65 <= w / h <= 1.6:
            continue
        if (cv2.contourArea(contour) < 0.70 * w * h
                or cv2.countNonZero(mask[y:y + h, x:x + w]) > 0.65 * w * h):
            continue
        return x, y, w, h
    return None


class Mission:
    def __init__(self):
        self.horizontal_velocity_target = np.zeros(2)
        self.height_target = 1.65
        self.landing_state = "Takeoff"
        self.crossed = 0
        self.remaining = 0.0
        self.previous_time = None
        self.missing_since = None
        self.backed_up = 0.0

    def guide_forward(self, frame, altitude, velocity, time_s, axes, focal_px):
        dt = 0 if self.previous_time is None else time_s - self.previous_time
        self.previous_time = time_s
        self.horizontal_velocity_target.fill(0)
        if self.crossed == 3:
            self.landing_state = "Gates complete"
            return
        if self.landing_state == "Takeoff":
            if abs(altitude - self.height_target) > 0.07 or abs(velocity[2]) > 0.10:
                return
        if self.landing_state == "Acquiring next gate" and abs(velocity[0]) > 0.12:
            return
        if self.remaining > 0:
            # The frame leaves the field of view up close. Finish that crossing
            # using measured forward velocity, then acquire a fresh image target.
            self.remaining -= max(velocity[0], 0) * dt
            if self.remaining > 0:
                self.horizontal_velocity_target[0] = np.clip(2.0 * self.remaining, 0.12, 0.70)
                return
            self.crossed += 1
            self.landing_state = "Gates complete" if self.crossed == 3 else "Acquiring next gate"
            return

        gate = find_gate(frame)
        if gate is None:
            self.landing_state = "Searching for gate"
            if self.missing_since is None:
                self.missing_since = time_s
                self.backed_up = 0.0
            self.backed_up += max(-velocity[0], 0) * dt
            if time_s - self.missing_since > 0.3 and self.backed_up < 0.27:
                self.horizontal_velocity_target[0] = -0.22
            return
        self.missing_since = None
        self.landing_state = f"Aligning with gate {self.crossed + 1}"
        x, y, width, height = gate
        dx = x + (width - frame.shape[1]) / 2
        dy = y + (height - frame.shape[0]) / 2
        ray = -axes[:, 2] + dx / focal_px * axes[:, 0] - dy / focal_px * axes[:, 1]
        distance = focal_px * GATE_OUTER_WIDTH / width
        lateral = distance * ray[1]
        gate_height = altitude + 0.025 + distance * ray[2]
        self.height_target += np.clip(gate_height - self.height_target, -0.02, 0.02) * 0.4
        self.horizontal_velocity_target[1] = np.clip(1.4 * lateral, -0.55, 0.55)
        if distance <= 1.08 and abs(lateral) < 0.09 and abs(velocity[1]) < 0.15:
            # Include the camera's offset and clear the rear rotors before
            # correcting sideways toward the next gate.
            self.remaining = distance + 0.60
            self.landing_state = f"Crossing gate {self.crossed + 1}"
            self.horizontal_velocity_target[:] = (0.70, 0)
        elif abs(lateral) < 0.28:
            self.horizontal_velocity_target[0] = np.clip(1.1 * (distance - 0.97), 0.0, 0.70)
        return {
            "box": [x, y, width, height],
            "dx_px": dx,
            "dy_px": dy,
            "lateral_m": float(lateral),
            "vertical_m": float(gate_height - altitude),
        }

    def advance(self, timestep):
        pass

    def touchdown(self, on_pad):
        return False
