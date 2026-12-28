"""Take off, hold position and land using the simulator's provisional controller."""

import numpy as np


class Mission:
    def __init__(self):
        self.elapsed_s = 0.0
        self.height_target = 0.021
        self.horizontal_velocity_target = np.zeros(2)
        self.landing_state = "Taking off"
        self.range_m = None

    def advance(self, dt):
        self.elapsed_s += dt
        if self.elapsed_s < 3.0:
            self.height_target = 0.021 + (0.60 - 0.021) * self.elapsed_s / 3.0
        elif self.elapsed_s < 6.0:
            self.landing_state = "Hovering"
            self.height_target = 0.60
        else:
            self.landing_state = "Descending"
            self.height_target = max(-0.02, 0.60 - 0.18 * (self.elapsed_s - 6.0))

    def guide_forward(self, *_):
        # The validation maneuver uses no image processing or firmware emulation.
        return None

    def on_sensor_sample(self, sample):
        if sample.sensor_id == "ryze_tello.range.downward":
            self.range_m = sample.distance_m if sample.valid else None

    def touchdown(self, _on_pad):
        if self.landing_state == "Descending" and self.range_m is not None and self.range_m <= 0.008:
            self.landing_state = "Landed"
            return True
        return False
