"""Named scalar inputs for hinge and slide joints. No production robot is registered here."""

from dataclasses import dataclass, field
import json
from math import isfinite
from numbers import Real
from typing import Literal

import mujoco

from .base import RobotModule


@dataclass(frozen=True)
class Actuator:
    name: str
    joint: str
    mode: Literal["position", "velocity", "effort"]


@dataclass(frozen=True)
class JointState:
    position: float
    velocity: float


@dataclass(frozen=True)
class BodyWrench:
    force: tuple[float, float, float]
    torque: tuple[float, float, float]


@dataclass(frozen=True)
class PhysicalInputs:
    channels: dict[str, float]
    wrenches: dict[str, BodyWrench] = field(default_factory=dict)


def _finite(value):
    return isinstance(value, Real) and not isinstance(value, bool) and isfinite(value)


class JointRobot(RobotModule):
    """A module declares names and modes. The compiled scene supplies indices and limits."""

    actuators: tuple[Actuator, ...] = ()
    bodies: tuple[str, ...] = ()

    def assemble(self, scene, scene_xml):
        manifest = json.loads(self.robot_model.manifest_path.read_text(encoding="utf-8"))
        if manifest["robot_id"] != self.robot_model_id:
            raise ValueError("Robot registry and manifest disagree")
        opts = self.options
        if not opts.preview_only and (not opts.controller_interface or not callable(opts.mission)):
            raise ValueError("A registered controller and a callable input provider are required")
        if (opts.low_level_control or opts.downward_range or opts.imu_rate_hz is not None
                or any(v is not None for v in (opts.total_mass_kg, opts.battery, opts.battery_position_m,
                                                opts.component_configuration))):
            raise ValueError("Unsupported joint robot options")
        return scene_xml

    def bind(self, state):
        super().bind(state)
        model = state.model
        if len(set(self.bodies)) != len(self.bodies) or not all(self.bodies):
            raise ValueError("Body names must be nonempty and unique")
        self._bodies = {name: model.body(name).id for name in self.bodies}
        self._joints = {}
        self._channels = {}
        for spec in self.actuators:
            if not spec.name or not spec.joint:
                raise ValueError("Expected named actuators and joints")
            actuator = model.actuator(spec.name).id
            joint = model.joint(spec.joint).id
            if (model.actuator_trntype[actuator] != mujoco.mjtTrn.mjTRN_JOINT
                    or model.actuator_trnid[actuator, 0] != joint
                    or model.jnt_type[joint] not in (mujoco.mjtJoint.mjJNT_HINGE, mujoco.mjtJoint.mjJNT_SLIDE)):
                raise ValueError(f"Invalid scalar joint binding for {spec.name}")
            # Standard MJCF position and velocity servos have distinct affine bias terms.
            gain = model.actuator_gainprm[actuator, 0]
            kp, kv = model.actuator_biasprm[actuator, 1:3]
            bias = model.actuator_biastype[actuator]
            if bias == mujoco.mjtBias.mjBIAS_NONE:
                mode = "effort"
            elif bias == mujoco.mjtBias.mjBIAS_AFFINE and gain > 0 and kp == -gain:
                mode = "position"
            elif bias == mujoco.mjtBias.mjBIAS_AFFINE and gain > 0 and kp == 0 and kv == -gain:
                mode = "velocity"
            else:
                raise ValueError(f"Unsupported actuator {spec.name}")
            if spec.mode != mode or spec.name in self._channels:
                raise ValueError(f"Invalid actuator declaration for {spec.name}")
            self._channels[spec.name] = actuator
            self._joints[spec.joint] = (model.jnt_qposadr[joint], model.jnt_dofadr[joint])
        if len(self._channels) != model.nu:
            raise ValueError("Every actuator must be declared")

    @property
    def joint_state(self):
        return {name: JointState(float(self.data.qpos[q]), float(self.data.qvel[v]))
                for name, (q, v) in self._joints.items()}

    def prepare_step(self):
        self._apply(self.options.mission(self.data.time, self.joint_state))
        return None, None

    def _apply(self, inputs):
        if inputs.channels.keys() != self._channels.keys() or inputs.wrenches.keys() - self._bodies.keys():
            raise ValueError("Unknown body or mismatched actuator channels")
        for name, value in inputs.channels.items():
            index = self._channels[name]
            lower, upper = self.model.actuator_ctrlrange[index]
            if not _finite(value) or (self.model.actuator_ctrllimited[index] and not lower <= value <= upper):
                raise ValueError(f"Invalid command for {name}")
        for wrench in inputs.wrenches.values():
            for vector in (wrench.force, wrench.torque):
                if len(vector) != 3 or not all(map(_finite, vector)):
                    raise ValueError("Expected three finite force and torque components")
        # Validate the entire frame before mutating physics. Wrenches last one input frame.
        for name, index in self._channels.items():
            self.data.ctrl[index] = inputs.channels[name]
        for name, index in self._bodies.items():
            wrench = inputs.wrenches.get(name)
            self.data.xfrc_applied[index] = (*wrench.force, *wrench.torque) if wrench else 0

    def record_inputs(self, commands, sensor_inputs):
        if commands is not None:
            commands.append({
                "time_s": self.data.time,
                "channels": {name: float(self.data.ctrl[i]) for name, i in self._channels.items()},
                "wrenches": {name: self.data.xfrc_applied[i].tolist() for name, i in self._bodies.items()},
            })

    def apply_recorded(self, command):
        self._apply(PhysicalInputs(command["channels"], {
            name: BodyWrench(tuple(values[:3]), tuple(values[3:]))
            for name, values in command["wrenches"].items()
        }))
