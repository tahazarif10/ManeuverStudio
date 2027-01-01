"""Shared flight assembly and control phases, independent of the execution loop."""

from dataclasses import asdict
import math
from pathlib import Path
import xml.etree.ElementTree as ET

import numpy as np

from missions.landing import Mission
from simulation.control.flight_control import DirectRotorControl, QuadrotorControl, RotorControlInput
from simulation.control.virtual_sensors import DownwardRangefinder, IdealImu, add_downward_rangefinder, add_ideal_imu
from simulation.model.mjcf import load_scene_tree
from simulation.model.robot_definition import RobotDefinition
from simulation.model.robot_registry import LEGACY_MODEL_ID
from .base import RobotModule


class RotorSamples(list):
    """Per-step actuator controls for live propeller animation without replay tracing."""


class Quadcopter(RobotModule):
    def assemble(self, scene, scene_xml):
        opts = self.options
        battery, battery_position_m = opts.battery, opts.battery_position_m
        total_mass_kg = opts.total_mass_kg
        imu_rate_hz, downward_range = opts.imu_rate_hz, opts.downward_range
        component_configuration = opts.component_configuration
        preview_only, low_level_control = opts.preview_only, opts.low_level_control
        controller_interface = opts.controller_interface
        if (battery is None) != (battery_position_m is None):
            raise ValueError("battery and battery mounting position must be supplied together")
        if battery is not None and total_mass_kg is not None:
            raise ValueError("total-mass override and battery attachment cannot be combined")
        self.robot_model.require_mass_configuration(battery=battery, total_mass_kg=total_mass_kg)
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
            self.validate_components(component_configuration)
        has_installations = component_configuration is not None and component_configuration.has_installations
        if total_mass_kg is not None or battery is not None or imu_rate_hz is not None or downward_range or has_installations:
            tree = load_scene_tree(Path(scene)) if scene_xml is None else ET.fromstring(scene_xml)
            if battery is not None:
                definition.attach_battery(tree, battery, battery_position_m)
            elif total_mass_kg is not None:
                definition.apply_total_mass(tree, total_mass_kg)
            if has_installations:
                self.install_components(tree, definition, component_configuration)
            if imu_rate_hz is not None:
                add_ideal_imu(tree, definition.root_body)
            if downward_range:
                add_downward_rangefinder(tree, definition.root_body)
            scene_xml = ET.tostring(tree, encoding="unicode")
        self.component_configuration = component_configuration
        self.robot_definition = definition
        self.interface = interface
        self.allow_missing_forward = legacy_scene and self.robot_model_id == LEGACY_MODEL_ID
        return scene_xml

    def validate_components(self, configuration):
        raise ValueError("component configuration requires the matching Tello robot model")

    def install_components(self, tree, definition, configuration):
        raise NotImplementedError

    def bind(self, state):
        super().bind(state)
        interface = self.interface
        preview_only, low_level_control = self.options.preview_only, self.options.low_level_control
        imu_rate_hz, mission = self.options.imu_rate_hz, self.options.mission
        robot = self.robot_definition.resolve(self.model, allow_missing_forward=self.allow_missing_forward)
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
        self.pad_id = self.state.geom_id("landing_pad")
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
        self.module_readings = {}
        self.bind_modules()
        self.guide_forward = getattr(self.mission, "guide_forward", None)
        if not preview_only and not low_level_control:
            role = "forward" if callable(self.guide_forward) else "downward"
            if role not in robot.camera_ids:
                raise ValueError(f"This mission needs a scene with a {role} camera.")

        self.needs_forward = self._direct_control is not None and (self._imu is not None or self._rangefinder is not None)

    def bind_modules(self):
        self._module_rangefinders = ()
        self._onboard_scene_option = None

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

    def prepare_step(self):
        if self._direct_control is not None:
            return self._apply_direct_control(), None
        return None, self._check_touchdown if self._apply_mission_control() else None

    def apply_recorded(self, command):
        self.data.ctrl[:] = command["rotor_ctrl"]
        self.data.xfrc_applied[self.drone_id] = command["body_wrench"]

    def record_inputs(self, commands, sensor_inputs):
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
        return commands

    def after_step(self, time_s, commands):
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

    def _apply_direct_control(self):
        time_s = self.data.time
        if self._imu is not None or self._rangefinder is not None:
            self._sample_sensors(time_s)
        dt = self.model.opt.timestep
        inputs = RotorControlInput(round(time_s / dt) * dt, self.imu_sample, self.range_sample)
        self._direct_control.apply(self.data, self.mission, inputs)
        return inputs if self._imu is not None or self._rangefinder is not None else None

    def _apply_mission_control(self):
        """Apply controls and indicate whether touchdown should be checked after integration."""
        if self.landing_state == "Landed":
            self.data.ctrl[:] = 0
            return False
        self.mission.advance(self.model.opt.timestep)
        if getattr(self.mission, "motors_armed", True) is False:
            self.data.ctrl[:] = 0
            return False
        height_error = self.height_target - self.altitude
        self.flight_control.apply(self.data, height_error, self.horizontal_velocity_target,
                                  getattr(self.mission, "heading_target_rad", None))
        return True

    def _check_touchdown(self):
        if self.mission.touchdown(self.on_pad()):
            self.data.ctrl[:] = 0

    def on_pad(self):
        if self.pad_id < 0:
            return False
        return self.state.touching(self.pad_id, self.leg_ids)

    def guide(self, offset, forward, frame):
        if self._direct_control is not None:
            return None
        if callable(self.guide_forward):
            if forward is None:
                forward = frame(self.forward_camera_id)
            fovy = self.model.cam_fovy[self.forward_camera_id]
            focal_px = forward.shape[0] / (2 * math.tan(math.radians(fovy) / 2))
            axes = self.data.cam_xmat[self.forward_camera_id].reshape(3, 3)
            return self.guide_forward(forward, self.altitude, self.data.qvel[:3].copy(),
                                      self.data.time, axes.copy(), focal_px)
        camera_axes = self.data.cam_xmat[self.downward_camera_id].reshape(3, 3)
        self.mission.guide(offset, self.altitude, self.data.qvel[:3].copy(),
                           self.data.time, camera_axes.copy())
