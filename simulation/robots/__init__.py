"""Built-in implementations for models already authorized by the asset registry."""

from simulation.model.robot_registry import LEGACY_MODEL_ID
from .quadcopter import Quadcopter, RotorSamples
from .tello import Tello


MODULES = {LEGACY_MODEL_ID: Quadcopter, "ryze_tello": Tello}


def create_robot(model, options):
    factory = MODULES.get(model.model_id)
    # Existing custom direct-rotor rigs share the flight bindings.
    if factory is None and "python_direct_rotor" in model.controller_interfaces:
        factory = Quadcopter
    if factory is None:
        raise ValueError(f"No robot module registered for {model.model_id!r}")
    if not options.preview_only:
        model.require(controller=options.controller_interface)
    return factory(model, options)

# Names historically imported from main / simulation.engine.
compatibility_exports = {
    name: getattr(quadcopter, name) for name in (
        "DirectRotorControl", "QuadrotorControl", "RotorControlInput", "Mission", "load_scene_tree",
        "DownwardRangefinder", "IdealImu", "add_downward_rangefinder", "add_ideal_imu",
    )
}
compatibility_exports.update({name: getattr(tello, name) for name in (
    "apply_component_configuration", "sensor_scene_options", "ModuleRangefinder",
)})
