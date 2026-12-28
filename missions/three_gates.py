"""Sample course mission using a timed straight flight in simulation."""

import numpy as np


class Mission:
    def __init__(self):
        self.horizontal_velocity_target = np.zeros(2)
        self.height_target = 1.65
        self.landing_state = "Racing"

    def guide(self, offset, altitude, velocity, time_s, camera_axes):
        self.horizontal_velocity_target[0] = 0.65 if 2.5 <= time_s < 10.0 else 0

    def advance(self, timestep):
        pass

    def touchdown(self, on_pad):
        return False
