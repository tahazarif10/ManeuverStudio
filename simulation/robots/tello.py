"""Tello component assembly, module sensors and flight-recording metadata."""

from dataclasses import asdict

from simulation.model.component_mounting import ComponentConfiguration, apply_component_configuration
from simulation.model.tello_camera_module import camera_sensor, sensor_scene_options
from simulation.model.tello_tof_module import ModuleRangefinder
from .base import simulated_mass_properties
from .quadcopter import Quadcopter


class Tello(Quadcopter):
    animated_propellers = True

    def validate_components(self, configuration):
        if configuration.robot_id != self.robot_model_id:
            raise ValueError("component configuration requires the matching Tello robot model")
        if self.options.battery is not None or self.options.total_mass_kg is not None:
            raise ValueError("component configuration cannot be combined with a mass override")
        configuration.validate_mode()

    def install_components(self, tree, definition, configuration):
        apply_component_configuration(tree, definition, self.robot_model.accessory_components, configuration)

    def bind_modules(self):
        self._module_rangefinders = ModuleRangefinder.all_from_model(self.model)
        self._onboard_scene_option = sensor_scene_options() if self._module_rangefinders else None

    def recording_metadata(self):
        configuration = self.component_configuration or ComponentConfiguration(self.robot_model_id)
        metadata = {"component_configuration": configuration.to_data(),
                    "robot_mass_properties": simulated_mass_properties(self)}
        sensors = list(self.module_sensors)
        camera = camera_sensor(self.model)
        if camera is not None:
            sensors.append(camera[1])
        if sensors:
            metadata["module_sensors"] = [asdict(sensor) for sensor in sensors]
        return metadata
