"""Position and attitude control for the simulated four-rotor drone."""

from dataclasses import dataclass
from numbers import Real

import mujoco
import numpy as np

from simulation.control.virtual_sensors import ImuSample, RangeSample


HORIZONTAL_VELOCITY_GAIN = 2.0
MAX_HORIZONTAL_ACCELERATION = 1.0
ATTITUDE_GAIN = 100.0
ANGULAR_DAMPING = 16.0


@dataclass(frozen=True, slots=True)
class RotorControlInput:
    time_s: float
    imu: ImuSample | None
    downward_range: RangeSample | None
    schema_version: int = 1


class DirectRotorControl:
    """Apply one bounded command for the configured rotors, or zero all rotors for this step."""

    def __init__(self, model, rotor_ids):
        self.rotor_ids = np.asarray(rotor_ids)
        self.limits = model.actuator_ctrlrange[self.rotor_ids].copy()
        if (not model.actuator_ctrllimited[self.rotor_ids].all()
                or not np.isfinite(self.limits).all()
                or not np.all((self.limits[:, 0] <= 0) & (0 <= self.limits[:, 1]))):
            raise ValueError("low-level control requires finite rotor limits that include zero")

    def apply(self, data, mission, inputs):
        try:
            command = mission.rotor_commands(inputs)
            valid = (isinstance(command, (tuple, list, np.ndarray)) and len(command) == len(self.rotor_ids)
                     and all(isinstance(value, Real) and not isinstance(value, bool)
                             and lower <= value <= upper
                             for value, (lower, upper) in zip(command, self.limits)))
            data.ctrl[self.rotor_ids] = command if valid else 0
        except Exception:
            # Controller errors must never carry a previous thrust command forward.
            data.ctrl[self.rotor_ids] = 0


class QuadrotorControl:
    def __init__(self, model, drone_id, rotor_ids):
        body = model.body(drone_id)
        self.mass = body.mass.item()
        inertia_axes = np.empty(9)
        mujoco.mju_quat2Mat(inertia_axes, body.iquat)
        axes = inertia_axes.reshape(3, 3)
        self.inertia = axes @ np.diag(body.inertia) @ axes.T
        columns = []
        self.rotor_ids = np.asarray(rotor_ids)
        for rotor_id in self.rotor_ids:
            site = model.actuator_trnid[rotor_id, 0]
            gear = model.actuator_gear[rotor_id]
            force = gear[:3]
            moment_arm = model.site_pos[site] - body.ipos
            columns.append(np.r_[force[2], np.cross(moment_arm, force) + gear[3:]])
        self.allocate = np.linalg.pinv(np.column_stack(columns))
        self.minimum, self.maximum = model.actuator_ctrlrange[self.rotor_ids].T
        self.body_id = drone_id
        self.gravity = -model.opt.gravity[2]

    def apply(self, data, height_error, horizontal_target, heading_rad=None):
        horizontal = HORIZONTAL_VELOCITY_GAIN * (horizontal_target - data.qvel[:2])
        magnitude = np.linalg.norm(horizontal)
        if magnitude > MAX_HORIZONTAL_ACCELERATION:
            horizontal *= MAX_HORIZONTAL_ACCELERATION / magnitude

        vertical = max(0.0, self.gravity + 6.0 * height_error - 4.0 * data.qvel[2])
        desired_up = np.r_[horizontal, max(vertical, self.gravity / 2)]
        desired_up /= np.linalg.norm(desired_up)
        heading = [1.0, 0.0, 0.0] if heading_rad is None else [np.cos(heading_rad), np.sin(heading_rad), 0.0]
        desired_left = np.cross(desired_up, heading)
        desired_left /= np.linalg.norm(desired_left)
        desired_front = np.cross(desired_left, desired_up)
        rotation = data.xmat[self.body_id].reshape(3, 3)
        desired = np.stack((desired_front, desired_left, desired_up))
        error_world = 0.5 * np.sum(np.cross(rotation.T, desired), axis=0)
        omega = data.qvel[3:6]
        angular_acceleration = ATTITUDE_GAIN * (rotation.T @ error_world) - ANGULAR_DAMPING * omega
        torque = self.inertia @ angular_acceleration + np.cross(omega, self.inertia @ omega)
        thrust = self.mass * vertical / max(rotation[2, 2], 0.65)
        data.ctrl[self.rotor_ids] = np.clip(self.allocate @ np.r_[thrust, torque], self.minimum, self.maximum)
