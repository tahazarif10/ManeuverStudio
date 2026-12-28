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
    def clearance(flight, direction):
        sim = flight.sim
        # Cover the boost, rotation and recovery corridor, including the
        # aircraft's footprint. Project obstacle bounds into maneuver axes.
        x, y, _ = AXES[direction]
        c, s = math.cos(flight.yaw), math.sin(flight.yaw)
        side = (c*x - s*y, s*x + c*y)
        basis = np.array([[side[1], -side[0], 0], [*side, 0], [0, 0, 1]])
        half = np.array([.40, .18, .425])
        center = flight.position + basis.T @ np.array([.05, 0, .245])
        for g in range(sim.model.ngeom):
            if (sim.model.body_rootid[sim.model.geom_bodyid[g]] == sim.drone_id
                    or not (sim.model.geom_contype[g] or sim.model.geom_conaffinity[g])):
                continue
            rotation = sim.data.geom_xmat[g].reshape(3, 3)
            if sim.model.geom_type[g] == mujoco.mjtGeom.mjGEOM_PLANE:
                normal = rotation[:, 2]
                if normal @ (center - sim.data.geom_xpos[g]) <= abs(basis @ normal) @ half:
                    return False
                continue
            offset, radius = sim.model.geom_aabb[g].reshape(2, 3)
            delta = sim.data.geom_xpos[g] + rotation @ offset - center
            # Separating-axis test for the two oriented boxes.
            axes = np.vstack((basis, rotation.T, np.cross(basis[:, None], rotation.T).reshape(-1, 3)))
            if not np.any(abs(axes @ delta) > abs(axes @ basis.T) @ half + abs(axes @ rotation) @ radius):
                return False
        # Retain the existing lateral and overhead clearance requirements.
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
        if not self.rotating and (data.qvel[2] >= 2.2 or flight.time - self.start >= .32):
            self.rotating = True
        hover = control.mass * control.gravity
        if self.rotating:
            remaining = math.tau - self.progress
            rate = math.copysign(min(16.0, 12 * abs(remaining), math.sqrt(2 * 90 * abs(remaining))), remaining)
            thrust = hover * (1.7 if self.progress > 5.85 and data.qvel[2] < -.25 else .18)
        else:
            rate = 0.0
            thrust = hover * 1.85
        angular_acceleration = 24 * (self.axis * rate - omega)
        torque = control.inertia @ angular_acceleration + np.cross(omega, control.inertia @ omega)
        motors = control.allocate @ np.r_[thrust, torque]
        # Shift collective first to preserve the requested differential torque.
        collective = control.allocate[:, 0]
        shift = np.clip(0., np.max((control.minimum - motors) / collective), np.min((control.maximum - motors) / collective))
        data.ctrl[control.rotor_ids] = np.clip(motors + shift * collective, control.minimum, control.maximum)
        sim.advance_physics(commands)
        if self.rotating:
            self.progress += float(self.axis @ (omega + data.qvel[3:6])) * sim.model.opt.timestep / 2
        return (abs(self.progress - math.tau) < .13 and flight.rotation[2, 2] > .93
                and data.qvel[2] > -.35 and np.linalg.norm(data.qvel[3:6]) < 2)
