"""Per-session robot hooks. Only the runtime integrates the bound state."""

from dataclasses import dataclass
from typing import Callable

from simulation.model.robot_registry import RobotModel
from simulation.physics import PhysicsState


@dataclass(frozen=True)
class RobotOptions:
    mission: object = None
    controller_interface: str | None = None
    preview_only: bool = False
    low_level_control: bool = False
    total_mass_kg: float | None = None
    battery: object = None
    battery_position_m: object = None
    imu_rate_hz: int | None = None
    downward_range: bool = False
    component_configuration: object = None


class RobotModule:
    needs_forward = False
    animated_propellers = False

    def __init__(self, model: RobotModel, options: RobotOptions):
        self.robot_model = model
        self.robot_model_id = model.model_id
        self.options = options

    def assemble(self, scene, scene_xml):
        """Resolve the requested controller and return the effective XML or None for a file."""
        raise NotImplementedError

    def bind(self, state: PhysicsState):
        self.state = state
        self.model, self.data = state.model, state.data

    def prepare_step(self) -> tuple[object | None, Callable[[], None] | None]:
        """Apply controls and return optional recorded inputs and a post-step action."""
        raise NotImplementedError

    def record_inputs(self, commands, sensor_inputs):
        raise NotImplementedError

    def after_step(self, time_s, commands):
        """Sample devices after integration using the pre-step timestamp."""

    def apply_recorded(self, command):
        raise NotImplementedError

    def recording_metadata(self):
        return {}


def simulated_mass_properties(sim):
    properties = sim.robot_properties
    return {key: properties[key] for key in ("total_mass_kg", "center_of_mass_body_m",
                                             "principal_inertia_kg_m2", "principal_axes_in_body_quat_wxyz")}
