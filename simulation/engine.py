"""Preview the simulated quadcopter's cameras and detect the landing marker."""

import argparse
from contextlib import closing
from dataclasses import asdict
from datetime import datetime
import json
import math
from pathlib import Path
from runpy import run_path
import time
import xml.etree.ElementTree as ET

import cv2
import mujoco
import numpy as np

from simulation import ASSET_ROOT
from simulation.recordings.flight_log import FlightLog, read_frame, read_rows, read_session, restore_state
from simulation.control.flight_control import DirectRotorControl, QuadrotorControl, RotorControlInput
from simulation.course_judge import CourseJudge
from simulation.model.mjcf import load_scene_tree
from simulation.model.component_mounting import ComponentConfiguration, apply_component_configuration
from missions.landing import Mission
from simulation.model.robot_definition import RobotDefinition
from simulation.model.robot_registry import LEGACY_MODEL_ID, get_robot_model
from simulation.model.tello_camera_module import sensor_scene_options
from simulation.model.tello_tof_module import ModuleRangefinder
from simulation.control.virtual_sensors import DownwardRangefinder, IdealImu, add_downward_rangefinder, add_ideal_imu


SCENE = ASSET_ROOT / "scene.xml"
WIDTH = 640
HEIGHT = 480
STEPS_PER_FRAME = 8
WINDOW = "Robot Vision Lab"
COMPARISON_TOLERANCE = 0.0000005


class GraphicsInitializationError(RuntimeError):
    """MuJoCo could not create its renderer or OpenGL context."""


def create_renderer(model, *, width, height):
    try:
        return mujoco.Renderer(model, width=width, height=height)
    except (OSError, RuntimeError, mujoco.FatalError) as error:
        raise GraphicsInitializationError(
            "MuJoCo could not initialize OpenGL. Update or install the GPU manufacturer's driver "
            "and run in a local Windows session with OpenGL support. If running in Windows Sandbox, "
            "a virtual machine, or Remote Desktop, try a physical Windows PC with working OpenGL. "
            f"Renderer error: {error}"
        ) from error


class RotorSamples(list):
    """Per-step actuator controls for live propeller animation without replay tracing."""


class Simulation:
    """Owns the physical model and returns OpenCV-ready BGR frames."""

    def __init__(self, scene=None, mission=None, scene_xml=None, *, total_mass_kg=None,
                 battery=None, battery_position_m=None, imu_rate_hz=None,
                 downward_range=False, low_level_control=False, robot_model_id=None, controller_interface=None,
                 preview_only=False, render=True, component_configuration=None):
        if (battery is None) != (battery_position_m is None):
            raise ValueError("battery and battery mounting position must be supplied together")
        if battery is not None and total_mass_kg is not None:
            raise ValueError("total-mass override and battery attachment cannot be combined")
        self.robot_model = get_robot_model(robot_model_id)
        self.robot_model.require_mass_configuration(battery=battery, total_mass_kg=total_mass_kg)
        self.robot_model_id = self.robot_model.model_id
        scene = self.robot_model.scene_path if scene is None else Path(scene)
        definition = RobotDefinition.load(self.robot_model.manifest_path)
        if definition.robot_id != self.robot_model_id or definition.cameras.keys() != set(self.robot_model.camera_roles):
            raise ValueError(f"Robot registry and manifest disagree for {self.robot_model_id!r}")
        sensors = [name for name, enabled in (("imu", imu_rate_hz is not None), ("downward_range", downward_range)) if enabled]
        interface = None if preview_only else controller_interface or (
            "python_direct_rotor" if low_level_control else "python_mission")
        self.robot_model.require(controller=interface, sensors=sensors)
        if interface is not None and low_level_control != (interface != "python_mission"):
            raise ValueError(f"{interface} is incompatible with the requested flight control mode")
        # Older recordings can lack the registered forward camera.
        legacy_scene = scene_xml is None and scene.resolve() != self.robot_model.scene_path
        if component_configuration is not None:
            if self.robot_model_id != "ryze_tello" or component_configuration.robot_id != self.robot_model_id:
                raise ValueError("component configuration requires the matching Tello robot model")
            if battery is not None or total_mass_kg is not None:
                raise ValueError("component configuration cannot be combined with a mass override")
            component_configuration.validate_mode()
        has_installations = component_configuration is not None and component_configuration.has_installations
        if total_mass_kg is not None or battery is not None or imu_rate_hz is not None or downward_range or has_installations:
            tree = load_scene_tree(Path(scene)) if scene_xml is None else ET.fromstring(scene_xml)
            if battery is not None:
                definition.attach_battery(tree, battery, battery_position_m)
            elif total_mass_kg is not None:
                definition.apply_total_mass(tree, total_mass_kg)
            if has_installations:
                apply_component_configuration(tree, definition, self.robot_model.accessory_components,
                                              component_configuration)
            if imu_rate_hz is not None:
                add_ideal_imu(tree, definition.root_body)
            if downward_range:
                add_downward_rangefinder(tree, definition.root_body)
            scene_xml = ET.tostring(tree, encoding="unicode")
        self.component_configuration = component_configuration
        self.scene_xml = scene_xml
        self.model = (mujoco.MjModel.from_xml_path(str(scene)) if scene_xml is None
                      else mujoco.MjModel.from_xml_string(scene_xml))
        self.data = mujoco.MjData(self.model)
        mujoco.mj_forward(self.model, self.data)
        robot = definition.resolve(self.model, allow_missing_forward=legacy_scene and self.robot_model_id == LEGACY_MODEL_ID)
        self.robot_definition = definition
        self.robot_bindings = robot
        if not preview_only and (not robot.rotor_actuator_ids or len(robot.rotor_actuator_ids) != self.model.nu):
            raise ValueError(f"{self.robot_model_id}: flight requires all actuators to be registered as rotors")
        if interface in ("native_sil1", "native_sil2") and len(robot.rotor_actuator_ids) != 4:
            raise ValueError(f"{self.robot_model_id}: native SIL requires four rotor channels")
        if interface == "python_mission" and len(robot.rotor_actuator_ids) != 4:
            raise ValueError(f"{self.robot_model_id}: the Python mission controller requires four rotor channels")
        if interface == "native_sil2" and robot.forward_camera_id < 0:
            raise ValueError(f"{self.robot_model_id}: SIL2 requires a bound forward camera")
        self.drone_id = robot.root_body_id
        self._direct_control = (
            DirectRotorControl(self.model, robot.rotor_actuator_ids) if low_level_control else None
        )
        self.flight_control = (
            None if low_level_control or preview_only else QuadrotorControl(self.model, self.drone_id, robot.rotor_actuator_ids)
        )
        self.downward_camera_id = robot.downward_camera_id
        self.forward_camera_id = robot.forward_camera_id
        self.pad_id = mujoco.mj_name2id(self.model, mujoco.mjtObj.mjOBJ_GEOM, "landing_pad")
        self.leg_ids = robot.landing_contact_ids
        self.mission = Mission() if mission is None else mission
        self._imu = (IdealImu(self.model, imu_rate_hz, robot_model_id=self.robot_model_id)
                     if imu_rate_hz is not None else None)
        has_rangefinder = DownwardRangefinder.installed(self.model)
        if "downward_range" in self.robot_model.built_in_sensors and not has_rangefinder:
            raise ValueError(f"{self.robot_model_id} is missing its built-in range sensor")
        self._rangefinder = (DownwardRangefinder(self.model, robot_model_id=self.robot_model_id)
                             if has_rangefinder else None)
        self.imu_sample = None
        self.range_sample = None
        self._module_rangefinders = (ModuleRangefinder.all_from_model(self.model)
                                    if self.robot_model_id == "ryze_tello" else ())
        self.module_readings = {}
        self._onboard_scene_option = sensor_scene_options() if self._module_rangefinders else None
        self.guide_forward = getattr(self.mission, "guide_forward", None)
        if not preview_only and not low_level_control:
            role = "forward" if callable(self.guide_forward) else "downward"
            if role not in robot.camera_ids:
                raise ValueError(f"This mission needs a scene with a {role} camera.")
        self.scenario = None
        self.course = None
        self.renderer = create_renderer(self.model, height=HEIGHT, width=WIDTH) if render else None

    @property
    def module_sensors(self):
        return tuple(sensor.info for sensor in self._module_rangefinders)

    @property
    def robot_properties(self):
        """Return engineering properties from the effective compiled model."""
        return self.robot_bindings.engineering_properties(self.model)

    @property
    def horizontal_velocity_target(self):
        return np.zeros(2) if self._direct_control is not None else self.mission.horizontal_velocity_target

    @property
    def height_target(self):
        return 0.0 if self._direct_control is not None else self.mission.height_target

    @property
    def landing_state(self):
        return "Low-level control" if self._direct_control is not None else self.mission.landing_state

    @property
    def altitude(self):
        return float(self.data.xpos[self.drone_id, 2])

    @property
    def camera_available(self):
        outage = None if self.scenario is None else self.scenario["camera_dropout"]
        if outage is None:
            return True
        timestep = self.model.opt.timestep
        # Compare on the physics clock without accumulated floating-point drift.
        time_s = round(self.data.time / timestep) * timestep
        return not outage["start_s"] <= time_s < outage["end_s"]

    def advance_physics(self, commands, *, sensor_inputs=None):
        if isinstance(commands, RotorSamples):
            commands.append(self.data.ctrl.copy())
            commands = None
        if commands is not None:
            commands.append({
                "time_s": self.data.time,
                "rotor_ctrl": self.data.ctrl.tolist(),
                "body_wrench": self.data.xfrc_applied[self.drone_id].tolist(),
            })
            if sensor_inputs is not None:
                commands[-1]["sensor_inputs"] = asdict(sensor_inputs)
        time_s = self.data.time
        mujoco.mj_step(self.model, self.data)
        if self._direct_control is None:
            # mj_step evaluates the sensors at the start of the integration step.
            self._sample_sensors(time_s, notify_mission=True)
            if (commands is not None and "downward_range" in self.robot_model.built_in_sensors
                    and self.range_sample is not None):
                commands[-1]["sensor_inputs"] = {"downward_range": asdict(self.range_sample)}
        for sensor in self._module_rangefinders:
            sample = sensor.sample(self.data.sensordata, time_s)
            if sample is not None:
                self.module_readings[sample.sensor_id] = sample
                if commands is not None:
                    inputs = commands[-1].setdefault("sensor_inputs", {})
                    inputs.setdefault("module_sensors", []).append(asdict(sample))
        if self.course is not None:
            self.course.update(self)

    def _sample_sensors(self, time_s, *, notify_mission=False):
        imu = self._imu.sample(self.data.sensordata, time_s) if self._imu is not None else None
        range_sample = (
            self._rangefinder.sample(self.data.sensordata, time_s) if self._rangefinder is not None else None
        )
        if imu is not None:
            self.imu_sample = imu
        if range_sample is not None:
            self.range_sample = range_sample
        if notify_mission and (imu is not None or range_sample is not None):
            receive = getattr(self.mission, "on_sensor_sample", None)
            if callable(receive):
                for sample in (imu, range_sample):
                    if sample is not None:
                        receive(sample)

    def step(self, commands=None):
        """Apply rotor controls and advance one physics step."""
        if self._direct_control is not None:
            time_s = self.data.time
            if self._imu is not None or self._rangefinder is not None:
                mujoco.mj_forward(self.model, self.data)
                self._sample_sensors(time_s)
            dt = self.model.opt.timestep
            inputs = RotorControlInput(round(time_s / dt) * dt, self.imu_sample, self.range_sample)
            self._direct_control.apply(self.data, self.mission, inputs)
            measured = inputs if self._imu is not None or self._rangefinder is not None else None
            self.advance_physics(commands, sensor_inputs=measured)
            return
        if self.landing_state == "Landed":
            self.data.ctrl[:] = 0
            self.advance_physics(commands)
            return
        self.mission.advance(self.model.opt.timestep)
        if getattr(self.mission, "motors_armed", True) is False:
            self.data.ctrl[:] = 0
            self.advance_physics(commands)
            return
        height_error = self.height_target - self.altitude
        self.flight_control.apply(self.data, height_error, self.horizontal_velocity_target,
                                  getattr(self.mission, "heading_target_rad", None))
        self.advance_physics(commands)
        if self.mission.touchdown(self.on_pad()):
            self.data.ctrl[:] = 0

    def on_pad(self):
        if self.pad_id < 0:
            return False
        return any(
            contact.dist <= 0 and (
                (contact.geom1 == self.pad_id and contact.geom2 in self.leg_ids)
                or (contact.geom2 == self.pad_id and contact.geom1 in self.leg_ids)
            )
            for contact in self.data.contact
        )

    def guide(self, offset, forward=None):
        if self._direct_control is not None:
            return None
        if callable(self.guide_forward):
            if forward is None:
                forward = self.frame(self.forward_camera_id)
            fovy = self.model.cam_fovy[self.forward_camera_id]
            focal_px = forward.shape[0] / (2 * math.tan(math.radians(fovy) / 2))
            axes = self.data.cam_xmat[self.forward_camera_id].reshape(3, 3)
            return self.guide_forward(forward, self.altitude, self.data.qvel[:3].copy(),
                                      self.data.time, axes.copy(), focal_px)
        camera_axes = self.data.cam_xmat[self.downward_camera_id].reshape(3, 3)
        self.mission.guide(offset, self.altitude, self.data.qvel[:3].copy(),
                           self.data.time, camera_axes.copy())

    def frame(self, camera=None, *, scene_option=None):
        """Render the downward camera by default, or an explicitly selected camera."""
        if self.renderer is None:
            raise RuntimeError("Rendering is disabled for this simulation.")
        if camera is None:
            camera = self.downward_camera_id
            if camera < 0:
                raise ValueError(f"{self.robot_model_id} has no bound downward camera")
        elif isinstance(camera, str):
            camera = self.robot_bindings.camera_ids.get(camera, camera)
        option = self._onboard_scene_option if scene_option is None else scene_option
        self.renderer.update_scene(self.data, camera=camera, scene_option=option)
        if getattr(self, "mirror", None) and camera == self.forward_camera_id:
            from simulation.mirror import render_rgb
            return cv2.cvtColor(render_rgb(self.renderer, self.mirror, self.model, camera), cv2.COLOR_RGB2BGR)
        return cv2.cvtColor(self.renderer.render(), cv2.COLOR_RGB2BGR)

    def close(self):
        if self.renderer is not None:
            self.renderer.close()


def find_landing_marker(frame):
    """Return the white cross center in BGR image coordinates, or None."""
    hsv = cv2.cvtColor(frame, cv2.COLOR_BGR2HSV)
    # The drone shades the marker and pad as it approaches touchdown.
    white = cv2.inRange(hsv, (0, 0, 135), (179, 40, 255))
    cyan = cv2.inRange(hsv, (85, 100, 65), (100, 255, 255))
    contours, _ = cv2.findContours(white, cv2.RETR_EXTERNAL, cv2.CHAIN_APPROX_SIMPLE)
    height, width = white.shape
    for contour in sorted(contours, key=cv2.contourArea, reverse=True):
        area = cv2.contourArea(contour)
        if area < 80:
            break
        x, y, w, h = cv2.boundingRect(contour)
        if x < 3 or y < 3 or x + w + 3 > width or y + h + 3 > height:
            continue
        perimeter = cv2.arcLength(contour, True)
        corners = cv2.approxPolyDP(contour, 0.02 * perimeter, True)
        solidity = area / cv2.contourArea(cv2.convexHull(contour))
        if len(corners) != 12 or not 0.35 <= solidity <= 0.75:
            continue

        # Check that the pixels immediately outside the cross belong to the pad.
        region = np.zeros_like(white)
        cv2.drawContours(region, [contour], -1, 255, cv2.FILLED)
        rim = cv2.subtract(cv2.dilate(region, np.ones((7, 7), np.uint8)), region)
        if cv2.countNonZero(cv2.bitwise_and(rim, cyan)) < 0.55 * cv2.countNonZero(rim):
            continue
        moments = cv2.moments(contour)
        return (round(moments["m10"] / area), round(moments["m01"] / area))
    return None


def marker_offset(frame, center):
    if center is None:
        return None
    height, width = frame.shape[:2]
    return center[0] - width // 2, center[1] - height // 2


def observe(sim):
    if sim.downward_camera_id < 0:
        return None, None
    if not sim.camera_available:
        return np.zeros((HEIGHT, WIDTH, 3), dtype=np.uint8), None
    frame = sim.frame()
    return frame, find_landing_marker(frame)


def load_scenario(path):
    return parse_scenario(path.read_text(encoding="utf-8"))


def parse_scenario(source):
    scenario = json.loads(source)
    try:
        x, y = scenario["initial_offset_m"]
        outage = scenario["camera_dropout"]
        values = (x, y)
        if outage is not None:
            start, end = outage["start_s"], outage["end_s"]
            values += (start, end)
            if not 0 <= start < end:
                raise ValueError
        if not all(type(value) in (int, float) and math.isfinite(value) for value in values):
            raise ValueError
    except (KeyError, TypeError, ValueError, OverflowError) as error:
        raise ValueError("Provide two finite offsets and a dropout interval with 0 <= start_s < end_s.") from error
    return scenario


def draw_marker(frame, center):
    cv2.circle(frame, center, 8, (0, 0, 0), 4, cv2.LINE_AA)
    cv2.circle(frame, center, 8, (0, 255, 255), 2, cv2.LINE_AA)
    cv2.circle(frame, center, 2, (0, 0, 0), -1, cv2.LINE_AA)


def dashboard(sim, observation=None, landing_state=None):
    onboard, center = observe(sim) if observation is None else observation
    status = "Not found"
    if onboard is None:
        onboard = np.zeros((HEIGHT, WIDTH, 3), dtype=np.uint8)
        status = "Camera unavailable"
    if center is not None:
        draw_marker(onboard, center)
        dx, dy = marker_offset(onboard, center)
        status = f"dx {dx:+d} px  dy {dy:+d} px"
    overview = sim.frame("overview")
    for frame, label in (
        (onboard, f"Downward camera  |  Landing marker: {status}"),
        (overview, f"t {sim.data.time:.2f} s  |  Altitude {sim.altitude:.2f} m  |  {landing_state or sim.landing_state}"),
    ):
        cv2.rectangle(frame, (0, 0), (WIDTH, 39), (28, 24, 21), -1)
        cv2.putText(frame, label, (12, 26), cv2.FONT_HERSHEY_SIMPLEX,
                    0.65, (245, 245, 245), 1, cv2.LINE_AA)
    return np.hstack((onboard, overview))


def preview_key(delay):
    key = cv2.waitKey(delay)
    if key in (27, ord("q")) or cv2.getWindowProperty(WINDOW, cv2.WND_PROP_VISIBLE) < 1:
        return ord("q")
    return key


def run_live(sim, log, deadline, step_limit=None):
    steps = 0
    while (deadline is None or time.monotonic() < deadline) and (
        step_limit is None or steps < step_limit
    ):
        started = time.monotonic()
        batch = STEPS_PER_FRAME if step_limit is None else min(STEPS_PER_FRAME, step_limit - steps)
        commands = []
        for _ in range(batch):
            sim.step(commands)
        steps += batch
        observation = observe(sim)
        offset = marker_offset(*observation)
        forward = sim.frame(sim.forward_camera_id) if sim.forward_camera_id >= 0 else None
        gate = sim.guide(offset, forward)
        log.record(sim, observation[0], offset, commands, forward=forward, gate=gate)
        cv2.imshow(WINDOW, dashboard(sim, observation))
        remaining = batch * sim.model.opt.timestep - (time.monotonic() - started)
        if preview_key(max(1, round(remaining * 1000))) == ord("q"):
            break


def apply_recorded_steps(sim, row):
    for command in row["physics_steps"]:
        sim.data.ctrl[:] = command["rotor_ctrl"]
        sim.data.xfrc_applied[sim.drone_id] = command["body_wrench"]
        mujoco.mj_step(sim.model, sim.data)


def recorded_marker(frame, row):
    center = None
    offset = "dx -- px  dy -- px"
    if frame is not None and row["dx_px"] is not None:
        height, width = frame.shape[:2]
        dx, dy = row["dx_px"], row["dy_px"]
        center = width // 2 + dx, height // 2 + dy
        offset = f"dx {dx:+d} px  dy {dy:+d} px"
    return center, offset


def recorded_command(row):
    command = row["physics_steps"][-1]
    rotor = ", ".join(f"{value:.3f}" for value in command["rotor_ctrl"])
    force = ", ".join(f"{value:.3f}" for value in command["body_wrench"][:3])
    torque = ", ".join(f"{value:.3f}" for value in command["body_wrench"][3:])
    return command["time_s"], rotor, force, torque


def replay_hint(has_dropout):
    jump = "F: jump to camera dropout" if has_dropout else "No camera dropout in this recording"
    return f"{jump}  |  Space: pause/resume  |  N: next frame"


def replay_preview(sim, frame, row, has_dropout):
    center, offset = recorded_marker(frame, row)
    camera_status = ("No downward camera recorded" if frame is None else
                     "CAMERA DROPOUT" if row.get("camera_available") is False else "Recorded frame")
    command_time, rotor, force, torque = recorded_command(row)
    vx, vy = row["target_horizontal_velocity_m_s"]
    lines = (
        f"{camera_status}  |  t {row['time_s']:.3f} s  |  {offset}  |  Altitude {row['altitude_m']:.3f} m",
        f"Applied at {command_time:.3f} s  |  Rotors [{rotor}] N  |  Body force [{force}] N",
        f"Body torque [{torque}] N m  |  New targets: vx {vx:+.3f}, vy {vy:+.3f} m/s, altitude {row['target_altitude_m']:.3f} m",
        replay_hint(has_dropout),
    )
    preview = dashboard(sim, (frame, center), row["landing_state"])
    panel = np.full((112, preview.shape[1], 3), (28, 24, 21), dtype=np.uint8)
    for line_number, line in enumerate(lines):
        cv2.putText(panel, line, (12, 21 + 27 * line_number), cv2.FONT_HERSHEY_SIMPLEX,
                    0.62, (245, 245, 245), 1, cv2.LINE_AA)
    return np.vstack((preview, panel))


def comparison_column(frame, row, title):
    panel = np.full((176, WIDTH, 3), (28, 24, 21), dtype=np.uint8)
    if row is None:
        frame = np.zeros((HEIGHT, WIDTH, 3), dtype=np.uint8)
        lines = ("No recorded frame at this time",)
    else:
        center, offset = recorded_marker(frame, row)
        if center is not None:
            draw_marker(frame, center)
        if frame is None:
            frame = np.zeros((HEIGHT, WIDTH, 3), dtype=np.uint8)
            camera_status = "No downward camera recorded"
        else:
            camera_status = "CAMERA DROPOUT" if row.get("camera_available") is False else "Camera"
        command_time, rotor, force, torque = recorded_command(row)
        vx, vy = row["target_horizontal_velocity_m_s"]
        lines = (
            f"{camera_status}  |  {offset}",
            f"Altitude {row['altitude_m']:.3f} m  |  {row['landing_state']}",
            f"Rotors at {command_time:.3f} s  [{rotor}] N",
            f"Body force [{force}] N  |  Torque [{torque}] N m",
            f"Targets: vx {vx:+.3f}, vy {vy:+.3f} m/s  |  Altitude {row['target_altitude_m']:.3f} m",
        )
    cv2.putText(panel, title, (12, 24), cv2.FONT_HERSHEY_SIMPLEX,
                0.7, (255, 255, 255), 1, cv2.LINE_AA)
    for line_number, line in enumerate(lines):
        cv2.putText(panel, line, (12, 54 + 27 * line_number), cv2.FONT_HERSHEY_SIMPLEX,
                    0.55, (245, 245, 245), 1, cv2.LINE_AA)
    return np.vstack((panel[:34], frame, panel[34:]))


def comparison_delta(original, rerun):
    """Return whether telemetry differs and the signed deltas to display."""
    if original is None or rerun is None:
        return True, ("A frame is missing from one recording. Deltas unavailable.",)

    before_commands, after_commands = (
        np.array([step["rotor_ctrl"] + step["body_wrench"] for step in row["physics_steps"]])
        for row in (original, rerun)
    )
    rotor_count = len(original["physics_steps"][-1]["rotor_ctrl"])
    if before_commands.shape[1] != after_commands.shape[1]:
        return True, ("Actuator counts differ. Deltas unavailable.",)
    applied = after_commands[-1] - before_commands[-1]
    peaks = (np.max(np.abs(after_commands - before_commands), axis=0)
             if before_commands.shape == after_commands.shape else None)
    altitude = rerun["altitude_m"] - original["altitude_m"]
    target_height = rerun["target_altitude_m"] - original["target_altitude_m"]
    velocity = np.subtract(rerun["target_horizontal_velocity_m_s"],
                           original["target_horizontal_velocity_m_s"])
    dx, dy = (
        None if original[key] is None or rerun[key] is None else rerun[key] - original[key]
        for key in ("dx_px", "dy_px")
    )
    dx_text = "--" if dx is None else f"{dx:+d}"
    dy_text = "--" if dy is None else f"{dy:+d}"
    changed = (
        any(original[key] != rerun[key] for key in ("dx_px", "dy_px", "landing_state"))
        or original.get("camera_available", True) != rerun.get("camera_available", True)
        or peaks is None
        or np.any(peaks >= COMPARISON_TOLERANCE)
        or max(abs(altitude), abs(target_height), *np.abs(velocity)) >= COMPARISON_TOLERANCE
    )
    values = [f"{value:+.6f}" for value in applied]
    peak_text = "unavailable (step counts differ)" if peaks is None else (
        f"{max(peaks[:rotor_count], default=0):.6f} N rotor, "
        f"{max(peaks[rotor_count:rotor_count + 3]):.6f} N force, {max(peaks[rotor_count + 3:]):.6f} N m torque"
    )
    return changed, (
        f"dx {dx_text} px  |  dy {dy_text} px  |  Altitude {altitude:+.6f} m",
        f"Last rotors [{', '.join(values[:rotor_count])}] N  |  Force [{', '.join(values[rotor_count:rotor_count + 3])}] N",
        f"Last torque [{', '.join(values[rotor_count + 3:])}] N m  |  Peak absolute this frame: {peak_text}",
        f"Targets: vx {velocity[0]:+.6f}, vy {velocity[1]:+.6f} m/s  |  Altitude {target_height:+.6f} m",
    )


def first_replay_difference(path, comparison, timeline):
    for index, (_, original, rerun) in enumerate(timeline):
        changed, _ = comparison_delta(original, rerun)
        if changed or not np.array_equal(read_frame(path, original), read_frame(comparison, rerun)):
            return index
    return None


def comparison_preview(path, comparison, time_s, original, rerun, has_dropout, no_difference):
    before_frame = read_frame(path, original) if original is not None else None
    after_frame = read_frame(comparison, rerun) if rerun is not None else None
    changed, deltas = comparison_delta(original, rerun)
    image_changed = not np.array_equal(before_frame, after_frame)
    columns = np.hstack((comparison_column(before_frame, original, "Before  |  Original"),
                         comparison_column(after_frame, rerun, "After  |  Rerun")))
    footer = np.full((154, columns.shape[1], 3), (45, 37, 32), dtype=np.uint8)
    status = "DIFFERENCE" if changed or image_changed else "MATCH"
    image_status = "camera unavailable for comparison" if before_frame is None or after_frame is None else (
        "camera pixels differ" if image_changed else "camera pixels match"
    )
    jump = "No differences in these recordings" if no_difference else "D: first difference"
    lines = (
        f"t {time_s:.3f} s  |  {status}  |  {image_status}  |  Delta (After - Before)",
        *deltas,
        f"{jump}  |  {replay_hint(has_dropout)}",
    )
    for line_number, line in enumerate(lines):
        color = (100, 220, 255) if line_number == 0 and status == "DIFFERENCE" else (245, 245, 245)
        cv2.putText(footer, line, (12, 20 + 25 * line_number), cv2.FONT_HERSHEY_SIMPLEX,
                    0.6, color, 1, cv2.LINE_AA)
    return np.vstack((columns, footer))


def replay_timeline(path, comparison):
    rows = list(read_rows(path))
    if comparison is None:
        return [(row["time_s"], row, None) for row in rows]
    # Match simulation times to a microsecond to absorb floating-point drift.
    before = {round(row["time_s"] * 1_000_000): row for row in rows}
    after = {round(row["time_s"] * 1_000_000): row for row in read_rows(comparison)}
    return [(tick / 1_000_000, before.get(tick), after.get(tick))
            for tick in sorted(before.keys() | after.keys())]


def replay(sim, path, deadline, at_dropout=False, comparison=None, at_difference=False):
    timeline = replay_timeline(path, comparison)
    dropout = next(
        (i for i, (_, before, after) in enumerate(timeline)
         if any(row is not None and row.get("image") is not None and row.get("camera_available") is False
                for row in (before, after))),
        None,
    )
    if at_dropout and dropout is None:
        raise SystemExit("No camera dropout in this recording.")

    difference = None
    checked_difference = at_difference
    if at_difference:
        difference = first_replay_difference(path, comparison, timeline)
        if difference is None:
            raise SystemExit("No differences in these recordings.")
    paused = False
    index = 0
    seek = dropout if at_dropout else difference
    while index < len(timeline) and (deadline is None or time.monotonic() < deadline):
        if seek is not None:
            if comparison is None:
                restore_state(sim, read_session(path)["initial_state"])
                for prior_index in range(seek):
                    apply_recorded_steps(sim, timeline[prior_index][1])
            index = seek
            seek = None
            paused = True

        started = time.monotonic()
        time_s, before, after = timeline[index]
        if comparison is None:
            apply_recorded_steps(sim, before)
            frame = read_frame(path, before)
            preview = replay_preview(sim, frame, before, dropout is not None)
        else:
            preview = comparison_preview(path, comparison, time_s, before, after, dropout is not None,
                                         checked_difference and difference is None)
        cv2.imshow(WINDOW, preview)
        next_time = timeline[index + 1][0] if index + 1 < len(timeline) else time_s
        remaining = next_time - time_s
        key = preview_key(max(1, round((remaining - (time.monotonic() - started)) * 1000)))
        while True:
            if key == ord("q"):
                return
            if key == ord("f") and dropout is not None:
                seek = dropout
                break
            if key == ord("d") and comparison is not None:
                if not checked_difference:
                    difference = first_replay_difference(path, comparison, timeline)
                    checked_difference = True
                seek = index if difference is None else difference
                break
            if key == ord(" "):
                paused = not paused
            if not paused or key == ord("n"):
                index += 1
                break
            if deadline is not None and time.monotonic() >= deadline:
                return
            key = preview_key(30)


def load_mission(path):
    mission_class = run_path(str(path)).get("Mission")
    if not callable(mission_class):
        raise ValueError(f"{path} must define a Mission class")
    return mission_class()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mission", type=Path, help="Python mission file defining a Mission class.")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--snapshot", type=Path, help="Save a preview and exit.")
    mode.add_argument("--replay", type=Path, help="Replay recorded frames and physics inputs.")
    mode.add_argument("--rerun", type=Path, help="Run the recorded scene with the current controller.")
    parser.add_argument("--compare", type=Path, help="Show a rerun alongside the original replay.")
    jump = parser.add_mutually_exclusive_group()
    jump.add_argument("--at-dropout", action="store_true", help="Start replay paused at the first camera dropout.")
    jump.add_argument("--at-difference", action="store_true", help="Start comparison paused at the first difference.")
    parser.add_argument("--scenario", type=Path, help="Load an initial offset and timed camera dropout.")
    parser.add_argument("--record", type=Path, help="Recording directory for a live run.")
    parser.add_argument("--seconds", type=float, help="Close the live preview after this duration.")
    args = parser.parse_args()
    if args.seconds is not None and args.seconds <= 0:
        parser.error("--seconds must be positive")
    if args.record and (args.snapshot or args.replay):
        parser.error("--record requires a live run or --rerun")
    if args.scenario and (args.snapshot or args.replay or args.rerun):
        parser.error("--scenario requires a new live run")
    if args.at_dropout and not args.replay:
        parser.error("--at-dropout requires --replay")
    if args.compare and not args.replay:
        parser.error("--compare requires --replay")
    if args.at_difference and not args.compare:
        parser.error("--at-difference requires --compare")
    scenario = None
    if args.scenario:
        try:
            scenario = load_scenario(args.scenario)
        except (OSError, ValueError) as error:
            parser.error(f"{args.scenario}: {error}")

    source = args.replay or args.rerun
    metadata = read_session(source) if source else None
    if args.compare and read_session(args.compare)["robot_model_id"] != metadata["robot_model_id"]:
        parser.error("CLI comparison requires recordings of the same robot model")
    robot_model = get_robot_model(metadata["robot_model_id"] if metadata else None)
    scene = source / "scene.xml" if source else robot_model.scene_path
    if args.mission and args.replay:
        parser.error("--mission applies to a simulation run")
    mission = None
    if args.mission:
        mission = load_mission(args.mission)
    sim = Simulation(scene, mission, robot_model_id=robot_model.model_id, preview_only=bool(args.replay))
    try:
        if metadata:
            if "component_configuration" in metadata:
                # The recorded MJCF already contains the installed mass.
                sim.component_configuration = ComponentConfiguration.from_data(metadata["component_configuration"])
            restore_state(sim, metadata["initial_state"])
            if args.rerun:
                sim.data.xfrc_applied[sim.drone_id] = 0
                sim.scenario = metadata.get("scenario")
                if metadata.get("course"):
                    sim.course = CourseJudge(sim, metadata["course"])
        elif scenario is not None:
            sim.scenario = scenario
            sim.data.qpos[:2] += scenario["initial_offset_m"]
            mujoco.mj_forward(sim.model, sim.data)
        if args.snapshot:
            steps = round(3 / sim.model.opt.timestep)
            for start in range(0, steps, STEPS_PER_FRAME):
                sim.guide(marker_offset(*observe(sim)))
                for _ in range(min(STEPS_PER_FRAME, steps - start)):
                    sim.step()
            if not cv2.imwrite(str(args.snapshot), dashboard(sim)):
                raise OSError(f"Could not save {args.snapshot}")
            print(f"Saved {args.snapshot} at {sim.altitude:.2f} m")
            return

        cv2.namedWindow(WINDOW, cv2.WINDOW_NORMAL)
        height = 708 if args.compare else 518 if args.replay else 420
        cv2.resizeWindow(WINDOW, 1120, height)
        deadline = time.monotonic() + args.seconds if args.seconds else None
        try:
            if args.replay:
                replay(sim, args.replay, deadline, args.at_dropout, args.compare, args.at_difference)
            else:
                step_limit = None
                if args.rerun:
                    with closing(read_rows(args.rerun)) as rows:
                        step_limit = sum(len(row["physics_steps"]) for row in rows)
                record_path = args.record or (
                    SCENE.parent / ".cache" / "landings" / datetime.now().strftime("%Y%m%d-%H%M%S-%f")
                )
                log = FlightLog(record_path, sim, scene)
                try:
                    print(f"Recording: {record_path.resolve()}", flush=True)
                    run_live(sim, log, deadline, step_limit)
                finally:
                    log.close()
        finally:
            cv2.destroyAllWindows()
    finally:
        sim.close()
