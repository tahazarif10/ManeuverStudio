"""Rate-controlled flips using the simulated Tello's four bounded rotor forces."""

import math

import mujoco
import numpy as np


AXES = {"f": (0, 1, 0), "b": (0, -1, 0), "l": (-1, 0, 0), "r": (1, 0, 0)}


class Flip:
    def __init__(self, flight, direction):
        self.axis = np.array(AXES[direction], dtype=float)
        self.progress = 0.0
        self.rotating = False
        self.start = flight.time
        self.position = flight.position.copy()
        self.yaw = flight.yaw

    @staticmethod
    def clearance(flight):
        sim = flight.sim
        # Check the boost corridor. Contact detection remains active throughout
        # the maneuver, including obstacles between these admission rays.
        directions = ((1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1))
        groups = np.ones(6, dtype=np.uint8)
        geom = np.empty(1, dtype=np.int32)
        for direction in directions:
            distance = mujoco.mj_ray(sim.model, sim.data, flight.position, np.array(direction, dtype=float),
                                     groups, True, sim.drone_id, geom)
            if 0 <= distance < (0.65 if direction[2] else 0.45):
                return False
        return True

    @staticmethod
    def contact(flight):
        sim = flight.sim
        roots = sim.model.body_rootid[sim.model.geom_bodyid]
        root = sim.model.body_rootid[sim.drone_id]
        return any(contact.dist <= 0 and ((roots[contact.geom1] == root) != (roots[contact.geom2] == root))
                   for contact in sim.data.contact)

    def step(self, flight, commands):
        sim = flight.sim
        data, control = sim.data, sim.flight_control
        omega = data.qvel[3:6].copy()
        if not self.rotating and (data.qvel[2] >= 1.5 or flight.time - self.start >= .30):
            self.rotating = True
        hover = control.mass * control.gravity
        if self.rotating:
            remaining = math.tau - self.progress
            rate = math.copysign(min(16.0, 12 * abs(remaining), math.sqrt(2 * 90 * abs(remaining))), remaining)
            up = flight.rotation[2, 2]
            thrust = hover * (.30 if up < .65 else np.clip(1 - .5 * data.qvel[2], .70, 1.72))
        else:
            rate = 0.0
            thrust = hover * 1.65
        angular_acceleration = 24 * (self.axis * rate - omega)
        torque = control.inertia @ angular_acceleration + np.cross(omega, control.inertia @ omega)
        data.ctrl[control.rotor_ids] = np.clip(
            control.allocate @ np.r_[thrust, torque], control.minimum, control.maximum)
        sim.advance_physics(commands)
        if self.rotating:
            self.progress += float(self.axis @ (omega + data.qvel[3:6])) * sim.model.opt.timestep / 2
        return (abs(self.progress - math.tau) < .13 and flight.rotation[2, 2] > .93
                and np.linalg.norm(data.qvel[3:6]) < 2)
