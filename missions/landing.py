"""Camera-guided landing mission. All distances are metres and times are seconds."""

import numpy as np


ALIGNMENT_TOLERANCE_PX = 3
PIXEL_VELOCITY_GAIN = 0.004
MAX_HORIZONTAL_SPEED = 0.30
LANDING_STABLE_SECONDS = 0.6
LANDING_SPEED = 0.22
LANDING_ABORT_OFFSET_PX = 7
LANDING_STABLE_SPEED = 0.04
LANDING_HEIGHT_TOLERANCE = 0.035
MIN_LANDING_TARGET = 0.25


class Mission:
    """Produces altitude and horizontal velocity targets for the flight controller."""

    def __init__(self):
        self.horizontal_velocity_target = np.zeros(2)
        self.height_target = 1.65
        self.landing_state = "Aligning"
        self.stable_since = None

    def advance(self, timestep):
        if self.landing_state == "Descending":
            self.height_target = max(MIN_LANDING_TARGET, self.height_target - LANDING_SPEED * timestep)

    def touchdown(self, on_pad):
        if self.landing_state == "Descending" and on_pad:
            self.landing_state = "Landed"
            self.horizontal_velocity_target.fill(0)
            return True
        return False

    def update_landing(self, distance, altitude, velocity, time_s):
        if self.landing_state == "Descending":
            if distance > LANDING_ABORT_OFFSET_PX:
                self.height_target = altitude
                self.landing_state = "Holding"
                self.stable_since = None
            return

        stable = (
            distance <= ALIGNMENT_TOLERANCE_PX
            and abs(altitude - self.height_target) <= LANDING_HEIGHT_TOLERANCE
            and np.linalg.norm(velocity) <= LANDING_STABLE_SPEED
        )
        if not stable:
            self.stable_since = None
        elif self.stable_since is None:
            self.stable_since = time_s
        elif time_s - self.stable_since >= LANDING_STABLE_SECONDS:
            self.landing_state = "Descending"

    def guide(self, offset, altitude, velocity, time_s, camera_axes):
        """Consume a camera observation and update the targets for the next steps."""
        self.horizontal_velocity_target.fill(0)
        if self.landing_state == "Landed":
            return
        distance = np.inf if offset is None else np.linalg.norm(offset)
        self.update_landing(distance, altitude, velocity, time_s)
        if offset is None or distance <= ALIGNMENT_TOLERANCE_PX:
            return
        dx, dy = offset
        # Camera +Y points up, while the image's row coordinate increases down.
        world_direction = camera_axes[:2, 0] * dx - camera_axes[:2, 1] * dy
        target = PIXEL_VELOCITY_GAIN * world_direction
        speed = np.linalg.norm(target)
        if speed > MAX_HORIZONTAL_SPEED:
            target *= MAX_HORIZONTAL_SPEED / speed
        self.horizontal_velocity_target[:] = target
