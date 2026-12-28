"""Shipped model catalog shared by the simulator and desktop."""
from dataclasses import dataclass
from functools import cache
import json
from pathlib import Path

from simulation import ASSET_ROOT
from simulation.model.component_definition import ComponentProfile

LEGACY_MODEL_ID = "quadrotor"


@dataclass(frozen=True)
class RobotModel:
    model_id: str
    display_name: str
    manifest_path: Path
    scene_path: Path
    camera_roles: tuple[str, ...]
    sensors: frozenset[str]
    controller_interfaces: frozenset[str]
    built_in_battery_mass_kg: float | None = None
    built_in_sensors: frozenset[str] = frozenset()
    preview_azimuth_offset_deg: float = 0.0
    stock_components: tuple[ComponentProfile, ...] = ()
    accessory_components: tuple[ComponentProfile, ...] = ()

    def require_mass_configuration(self, *, battery=None, total_mass_kg=None):
        if self.built_in_battery_mass_kg is not None and (battery is not None or total_mass_kg is not None):
            raise ValueError(f"{self.model_id} uses its modeled battery and does not support mass overrides")

    def require(self, *, controller=None, cameras=(), sensors=()):
        if controller is not None and controller not in self.controller_interfaces:
            raise ValueError(f"{self.model_id} does not support controller interface {controller!r}")
        for role in cameras:
            if role not in self.camera_roles:
                raise ValueError(f"{self.model_id} does not support the {role!r} camera")
        for sensor in sensors:
            if sensor not in self.sensors:
                raise ValueError(f"{self.model_id} does not support sensor {sensor!r}")


def _validate_components(model):
    stock = model.stock_components
    profiles = stock + model.accessory_components
    if len({component.component_id for component in profiles}) != len(profiles):
        raise ValueError(f"{model.model_id}: duplicate component ID")
    for component in profiles:
        access = component.sdk_access
        if access is not None and access.video_roles and (
            component.component_type != "camera" or not set(access.video_roles) <= set(model.camera_roles)
        ):
            raise ValueError(f"{model.model_id}: {component.component_id} references an unsupported video role")
    for component in model.accessory_components:
        if component.category not in ("replacement", "add_on"):
            raise ValueError(f"{model.model_id}: {component.component_id} is not a replacement or add-on")
    for component in stock:
        if component.category != "stock" or component.compatibility_for(model.model_id).status != "compatible":
            raise ValueError(f"{model.model_id}: {component.component_id} is not a compatible stock component")
    batteries = [component for component in stock if component.component_type == "battery"]
    if batteries and (len(batteries) != 1 or batteries[0].mass_kg is None
                      or batteries[0].mass_kg != model.built_in_battery_mass_kg):
        # The registry mass is also consumed by Studio. Validate its existing
        # value against the catalog and leave the installed mass in MJCF.
        raise ValueError(f"{model.model_id}: stock battery mass must match the modeled battery")


@cache
def _catalog():
    root = ASSET_ROOT.resolve()
    data = json.loads((root / "robots" / "registry.json").read_text(encoding="utf-8"))

    def asset(relative):
        path = (root / relative).resolve()
        if Path(relative).is_absolute() or not path.is_relative_to(root) or not path.is_file():
            raise ValueError(f"Invalid robot asset path: {relative!r}")
        return path

    models = {}
    for entry in data["models"]:
        stock = tuple(ComponentProfile.load(asset(path)) for path in entry.get("stock_components", ()))
        accessories = tuple(ComponentProfile.load(asset(path)) for path in entry.get("accessory_components", ()))
        model = RobotModel(entry["model_id"], entry["display_name"], asset(entry["manifest"]),
                           asset(entry["scene"]), tuple(entry["camera_roles"]),
                           frozenset(entry["sensors"]), frozenset(entry["controller_interfaces"]),
                           entry.get("built_in_battery_mass_kg"), frozenset(entry.get("built_in_sensors", ())),
                           entry.get("preview_azimuth_offset_deg", 0.0), stock, accessories)
        _validate_components(model)
        if not model.model_id or model.model_id in models:
            raise ValueError(f"Invalid or duplicate robot model ID: {model.model_id!r}")
        models[model.model_id] = model
    if data["default_model_id"] not in models or LEGACY_MODEL_ID not in models:
        raise ValueError("The default and legacy robots must be registered")
    return data["default_model_id"], models


def get_robot_model(model_id=None):
    default, models = _catalog()
    model_id = default if model_id is None else model_id
    if not isinstance(model_id, str) or model_id not in models:
        raise ValueError(f"Unsupported robot model ID: {model_id!r}")
    return models[model_id]
