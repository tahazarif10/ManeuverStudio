"""Translate simulated Tello maneuvers into the existing rotor controller's setpoints."""

from contextlib import closing, contextmanager
import math

import mujoco
import numpy as np

from simulation.control.flight_control import HORIZONTAL_VELOCITY_GAIN
from simulation.engine import Simulation
from simulation.control.tello_routes import Arc, Line
from simulation.control.tello_flip import AXES, Flip


DIRECTIONS = {
    "forward": (1, 0, 0), "back": (-1, 0, 0),
    "left": (0, 1, 0), "right": (0, -1, 0),
    "up": (0, 0, 1), "down": (0, 0, -1),
}
TURN_SIGN = {"cw": -1, "ccw": 1}
ROUTES = {"go", "curve"}
YAW_RATE_RAD_S = math.radians(90)
DESCENT_M_S = 0.6
SETTLE_S = 0.20
MIN_FLIGHT_HEIGHT_M = 0.10
MAX_FLIGHT_HEIGHT_M = 30.0
RC_HORIZONTAL_M_S = 0.60
RC_VERTICAL_M_S = 0.5
RC_YAW_RAD_S = math.radians(90)
ROUTE_ACCEL_M_S2 = 0.75
ROUTE_MAX_REFERENCE_ERROR_M = 0.10


class TelloFlight:
    sim: Simulation
    ground_id: int
    route: Line | Arc | None

    def __init__(self):
        self.landing_state = "Landed"
        self.height_target = 0.0
        self.horizontal_velocity_target = np.zeros(2)
        self.heading_target_rad = 0.0
        self.goal = np.zeros(3)
        self.goal_yaw = 0.0
        self.yaw = 0.0
        self.travel_speed = 0.60
        self.flight_time_s = 0.0
        self.deadline = None
        self.settled_since = None
        self.rc_velocity = None
        self.route = None
        self.flip = None
        self.recovering_flip = False
        self.motors_idling = False
        self.route_distance = 0.0
        self.route_speed = 0.0
        self.emergency_latched = False
        self.rotation = np.empty((3, 3))

    @classmethod
    @contextmanager
    def open(cls, *, scene_xml=None, render=False, component_configuration=None):
        flight = cls()
        with closing(Simulation(robot_model_id="ryze_tello", mission=flight, render=render, scene_xml=scene_xml,
                                component_configuration=component_configuration)) as sim:
            flight.sim = sim
            flight.ground_id = sim.model.geom("ground").id
            flight.origin_z = flight.position[2]
            flight.update_rotation()
            try:
                yield flight
            finally:
                sim.data.ctrl[:] = 0

    @property
    def position(self):
        return self.sim.data.qpos[:3]

    @property
    def time(self):
        return self.sim.data.time

    @property
    def airborne(self):
        return self.landing_state not in ("Landed", "Stopped")

    def guide_forward(self, *_):
        # The Tello mission uses no images. Keep the existing forward-camera mission role.
        return None

    def begin(self, name, value=0):
        state = self.landing_state
        if name == "takeoff" and state == "Landed":
            self.motors_idling = False
            self.origin_z = self.position[2]
            self.hold_current_pose()
            self.goal[2] += 0.60
            self.start("Taking off", 0.30, 6.0)
        elif name == "land" and state == "Hovering":
            self.land()
        elif name in DIRECTIONS and state == "Hovering":
            x, y, z = DIRECTIONS[name]
            c, s = math.cos(self.yaw), math.sin(self.yaw)
            distance = value / 100
            goal = self.position + distance * np.array([c * x - s * y, s * x + c * y, z])
            if not MIN_FLIGHT_HEIGHT_M <= goal[2] - self.origin_z <= MAX_FLIGHT_HEIGHT_M:
                return "error height limit"
            if self.rc_velocity is not None:
                self.hold_current_pose()
            self.goal[:] = goal
            peak = min(self.travel_speed, math.sqrt(distance * ROUTE_ACCEL_M_S2))
            profile_time = distance / peak + peak / ROUTE_ACCEL_M_S2
            # Allow the terminal position loop to decay to the existing 12 mm tolerance.
            settle_time = math.log(max(1, peak / (1.8 * .012))) + SETTLE_S
            self.start("Moving", self.travel_speed, profile_time + settle_time)
        elif name in TURN_SIGN and state == "Hovering":
            turn = TURN_SIGN[name] * math.radians(value)
            if self.rc_velocity is not None:
                self.hold_current_pose()
            self.goal_yaw = self.yaw + turn
            self.heading_target_rad = self.yaw
            self.start("Turning", self.travel_speed, abs(turn) / YAW_RATE_RAD_S + 4.0)
        else:
            return "error invalid flight state"
        return None

    def begin_route(self, points_cm, speed_cm_s):
        if self.landing_state != "Hovering":
            return "error invalid flight state"

        start = self.position.copy()
        c, s = math.cos(self.yaw), math.sin(self.yaw)
        # Wire coordinates use forward, left, and up relative to the starting heading.
        axes = np.array(((c, s, 0), (-s, c, 0), (0, 0, 1)))
        points = [start + (np.array(point) / 100) @ axes for point in points_cm]
        return self.begin_world_route(points, speed_cm_s)

    def begin_world_route(self, points, speed_cm_s):
        if self.landing_state != "Hovering":
            return "error invalid flight state"
        start = self.position.copy()
        try:
            if np.linalg.norm(points[-1] - start) < .02:
                return "error route endpoint too close"
            route = Line(start, points[0]) if len(points) == 1 else Arc(start, *points)
        except ValueError as error:
            return f"error {error}"
        if any(not MIN_FLIGHT_HEIGHT_M - 1e-9 <= z - self.origin_z <= MAX_FLIGHT_HEIGHT_M + 1e-9
               for z in route.altitudes):
            return "error height limit"

        speed = speed_cm_s / 100
        self.hold_current_pose()
        self.goal[:] = points[-1]
        self.route = route
        self.route_distance = self.route_speed = 0.0
        self.start("Moving", speed, 1.65 * route.length / speed + 6.0)
        return None

    def begin_flip(self, direction, battery):
        if not isinstance(direction, str) or direction not in AXES:
            return "error invalid flip direction"
        if self.landing_state != "Hovering" or self.rc_velocity is not None:
            return "error flip requires stable hover"
        if battery < 50:
            return "error battery too low for flip"
        if self.position[2] - self.origin_z < .9 or not Flip.clearance(self, direction):
            return "error insufficient flip clearance"
        if self.rotation[2, 2] < .985 or np.linalg.norm(self.sim.data.qvel[:3]) > .12:
            return "error flip requires stable hover"
        self.hold_current_pose()
        self.flip = Flip(self, direction)
        self.start("Flipping", self.travel_speed, 8.0)
        return None

    def stop_motion(self):
        if self.landing_state not in ("Hovering", "Moving", "Turning"):
            return "error invalid flight state"
        target = self.horizontal_brake_target()
        self.hold_current_pose()
        self.goal[:2] = target
        self.start("Braking", self.travel_speed, 4)
        return None

    def idle_motors(self, enabled):
        if self.landing_state != "Landed" or self.emergency_latched:
            return "error motor idle requires landed Tello"
        self.motors_idling = enabled
        return "ok"

    def advance_route(self, route, dt):
        reference, _ = route.sample(self.route_distance)
        if np.linalg.norm(reference - self.position) > ROUTE_MAX_REFERENCE_ERROR_M:
            self.route_speed = 0.0
        else:
            remaining = route.length - self.route_distance
            self.route_speed = min(self.speed_limit, self.route_speed + ROUTE_ACCEL_M_S2 * dt,
                                   math.sqrt(2 * ROUTE_ACCEL_M_S2 * remaining))
            self.route_distance = min(route.length, self.route_distance + dt * self.route_speed)

        if self.route_distance >= route.length:
            self.route = None
            self.height_target = self.goal[2]
            self.horizontal_velocity_target[:] = 0
            return
        reference, direction = route.sample(self.route_distance)
        velocity = 1.8 * (reference[:2] - self.position[:2]) + self.route_speed * direction[:2]
        self.horizontal_velocity_target[:] = velocity * min(1.0, self.speed_limit / max(np.linalg.norm(velocity), 1e-9))
        self.height_target = reference[2]

    def start(self, state, speed, timeout):
        self.landing_state = state
        self.speed_limit = speed
        self.deadline = self.time + timeout
        self.settled_since = None

    def hold_current_pose(self):
        self.route = None
        self.flip = None
        self.recovering_flip = False
        self.rc_velocity = None
        self.goal[:] = self.position
        self.height_target = self.position[2]
        self.goal_yaw = self.yaw
        self.heading_target_rad = self.yaw

    def land(self):
        if self.airborne and self.landing_state not in ("Descending", "Emergency"):
            self.hold_current_pose()
            # Descend toward the scene floor. Valid foot contacts stop descent on higher supports.
            self.goal[2] = self.sim.data.geom_xpos[self.ground_id, 2] - 0.04
            self.start("Descending", DESCENT_M_S,
                       max(0.0, self.position[2] - self.goal[2]) / DESCENT_M_S + 4.0)

    def set_rc(self, channels):
        if self.landing_state != "Hovering":
            return "error invalid flight state"
        if not any(channels):
            self.stop_rc()
            return "ok"

        right, forward, up, clockwise = (value / 100 for value in channels)
        if self.rc_velocity is None:
            self.hold_current_pose()
        elif not (right or forward) and any(self.rc_velocity[:2]):
            self.goal[:2] = self.horizontal_brake_target()

        self.rc_velocity = (forward * RC_HORIZONTAL_M_S, -right * RC_HORIZONTAL_M_S,
                            up * RC_VERTICAL_M_S, -clockwise * RC_YAW_RAD_S)
        return "ok"

    def horizontal_brake_target(self):
        # Integrate the nominal velocity-loop braking curve. Returning to the
        # packet-time position would reverse after the vehicle has already braked.
        return self.position[:2] + self.sim.data.qvel[:2] / HORIZONTAL_VELOCITY_GAIN

    def stop_rc(self):
        if self.rc_velocity is not None:
            target = self.horizontal_brake_target()
            self.hold_current_pose()
            self.goal[:2] = target

    def advance(self, dt):
        if self.route is not None:
            self.advance_route(self.route, dt)
            return
        if self.rc_velocity is not None:
            forward, left, up, yaw_rate = self.rc_velocity
            floor = self.origin_z + MIN_FLIGHT_HEIGHT_M
            ceiling = self.origin_z + MAX_FLIGHT_HEIGHT_M
            self.height_target = float(np.clip(self.height_target + up * dt, floor, ceiling))
            self.heading_target_rad += yaw_rate * dt
            if forward or left:
                c, s = math.cos(self.yaw), math.sin(self.yaw)
                self.horizontal_velocity_target[:] = (c * forward - s * left, s * forward + c * left)
                return
        delta = 1.8 * (self.goal[:2] - self.position[:2])
        speed = np.linalg.norm(delta)
        target = delta * min(1.0, self.speed_limit / max(speed, 1e-9))
        if self.landing_state == "Moving" or self.landing_state == "Hovering":
            distance = speed / 1.8
            limit = min(self.speed_limit, math.sqrt(2 * ROUTE_ACCEL_M_S2 * distance))
            target = delta - .55 * self.sim.data.qvel[:2]
            target *= min(1., limit / max(np.linalg.norm(target), 1e-9))
            if self.landing_state == "Moving" and np.linalg.norm(target) > np.linalg.norm(self.horizontal_velocity_target):
                change = target - self.horizontal_velocity_target
                target = self.horizontal_velocity_target + change * min(
                    1., ROUTE_ACCEL_M_S2 * dt / max(np.linalg.norm(change), 1e-9))
        self.horizontal_velocity_target[:] = target
        if self.rc_velocity is not None:
            return

        vertical_step = self.speed_limit * dt
        self.height_target += float(np.clip(self.goal[2] - self.height_target, -vertical_step, vertical_step))
        yaw_step = YAW_RATE_RAD_S * dt
        self.heading_target_rad += float(np.clip(self.goal_yaw - self.heading_target_rad, -yaw_step, yaw_step))

    def touchdown(self, _on_pad):
        if self.landing_state != "Descending":
            return False
        sim = self.sim
        if not sim.data.ncon or np.linalg.norm(sim.data.qvel[:3]) > .18 or np.linalg.norm(sim.data.qvel[3:6]) > math.radians(10):
            return False
        feet = set()
        for contact in self.sim.data.contact:
            if contact.dist > 0 or contact.efc_address < 0:
                continue
            foot, support = contact.geom2, contact.geom1
            normal_z = contact.frame[2]  # geom1 toward geom2
            if foot not in sim.leg_ids:
                foot, support = support, foot
                normal_z = -normal_z
            body = sim.model.geom_bodyid[support]
            if foot not in sim.leg_ids or normal_z < .8 or sim.model.body_weldid[body] != 0:
                continue
            if sim.model.body_mocapid[sim.model.body_rootid[body]] >= 0:
                continue
            feet.add(foot)
            if len(feet) >= 2:
                self.landing_state = "Landed"
                return True
        return False

    def update_rotation(self):
        mujoco.mju_quat2Mat(self.rotation.ravel(), self.sim.data.qpos[3:7])
        wrapped = math.atan2(self.rotation[1, 0], self.rotation[0, 0])
        self.yaw += math.remainder(wrapped - self.yaw, math.tau)

    def step(self, commands=None):
        if self.airborne and not self.emergency_latched:
            self.flight_time_s += self.sim.model.opt.timestep
        if self.flip is not None:
            finished = self.flip.step(self, commands)
        elif self.motors_idling:
            control = self.sim.flight_control
            hover = control.mass * control.gravity
            self.sim.data.ctrl[control.rotor_ids] = np.clip(
                control.allocate @ np.array([.15 * hover, 0, 0, 0]), control.minimum, control.maximum)
            self.sim.advance_physics(commands)
            finished = False
        else:
            finished = False
            self.sim.step(commands)
        self.update_rotation()
        if (self.flip is not None or self.recovering_flip) and Flip.contact(self):
            self.emergency_stop()
            return "error flip collision"
        if self.flip is not None:
            if finished:
                flip = self.flip
                self.hold_current_pose()
                self.goal[:] = flip.position
                self.goal_yaw = self.yaw + math.remainder(flip.yaw - self.yaw, math.tau)
                self.recovering_flip = True
                self.landing_state = "Recovering flip"
            elif self.time - self.flip.start > 1.6:
                self.emergency_stop()
                return "error flip recovery failed"
            return None
        if self.landing_state == "Emergency" and self.emergency_is_resting():
            self.landing_state = "Stopped"
        if self.deadline is None:
            return None
        if self.landing_state == "Landed" or self.settled():
            if self.landing_state != "Landed":
                self.landing_state = "Hovering"
            self.recovering_flip = False
            self.deadline = None
            return "ok"
        if self.time >= self.deadline:
            if self.landing_state == "Descending":
                self.disarm()
            else:
                self.land()
            return "error timeout"
        return None

    def settled(self):
        if self.landing_state == "Descending" or self.route is not None:
            return False
        aiming = (abs(self.height_target - self.goal[2]) <= 0.005
                  and abs(self.heading_target_rad - self.goal_yaw) <= math.radians(0.05))
        position_tolerance, yaw_tolerance, speed_tolerance = (
            (.020, 3.0, .04) if self.recovering_flip else (.012, .5, .025))
        close = (np.linalg.norm(self.goal - self.position) <= position_tolerance
                 and abs(self.goal_yaw - self.yaw) <= math.radians(yaw_tolerance))
        slow = (np.linalg.norm(self.sim.data.qvel[:3]) <= speed_tolerance
                and np.linalg.norm(self.sim.data.qvel[3:6]) <= math.radians(5))
        if not (aiming and close and slow):
            self.settled_since = None
            return False
        if self.settled_since is None:
            self.settled_since = self.time
        return self.time - self.settled_since >= SETTLE_S

    def emergency_stop(self):
        if self.emergency_latched:
            return
        was_airborne = self.airborne
        self.hold_current_pose()
        self.disarm()
        self.emergency_latched = True
        if was_airborne:
            self.landing_state = "Emergency"

    def emergency_is_resting(self):
        velocity = self.sim.data.qvel
        if np.linalg.norm(velocity[:3]) > 0.18 or np.linalg.norm(velocity[3:6]) > math.radians(10):
            return False
        model = self.sim.model
        roots = model.body_rootid[model.geom_bodyid]
        root = model.body_rootid[self.sim.drone_id]
        return any(contact.dist <= 0 and ((roots[contact.geom1] == root) != (roots[contact.geom2] == root))
                   for contact in self.sim.data.contact)

    def disarm(self):
        self.motors_idling = False
        self.landing_state = "Stopped"
        self.motors_armed = False
        self.sim.data.ctrl[:] = 0
        self.deadline = None
