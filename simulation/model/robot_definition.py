"""Versioned bindings between a robot and its compiled MJCF model."""

from dataclasses import dataclass
import json
import math
from pathlib import Path
import xml.etree.ElementTree as ET

import mujoco

from simulation import ASSET_ROOT
from simulation.model.component_definition import ComponentDefinition
from simulation.model.component_mounting import MountingSlot, load_slots


QUADROTOR_MANIFEST = ASSET_ROOT / "robots" / "quadrotor" / "robot.json"
BATTERY_GEOM = "battery_payload"


def positive_mass_kg(value):
    """Parse a finite, positive total mass in kilograms."""
    try:
        mass = float(value) if not isinstance(value, bool) else math.nan
    except (TypeError, ValueError, OverflowError):
        mass = math.nan
    if not math.isfinite(mass) or mass <= 0:
        raise ValueError("total mass must be finite and positive (kg)")
    return mass


def _name(value):
    return isinstance(value, str) and bool(value) and value == value.strip()


@dataclass(frozen=True)
class RobotBindings:
    root_body_id: int
    camera_ids: dict[str, int]
    rotor_actuator_ids: tuple[int, ...]
    landing_contact_ids: frozenset[int]

    @property
    def downward_camera_id(self):
        return self.camera_ids.get("downward", -1)

    @property
    def forward_camera_id(self):
        return self.camera_ids.get("forward", -1)

    def engineering_properties(self, model):
        body = model.body(self.root_body_id)
        rotors = []
        for actuator_id in self.rotor_actuator_ids:
            site = model.site(int(model.actuator_trnid[actuator_id, 0]))
            rotors.append({
                "site": site.name,
                "position_body_m": site.pos.tolist(),
                "actuator_control_range_mj_units": (
                    model.actuator_ctrlrange[actuator_id].tolist()
                    if model.actuator_ctrllimited[actuator_id] else None
                ),
            })
        cameras = {
            role: float(model.cam_fovy[index])
            for role, index in self.camera_ids.items()
        }
        return {
            "total_mass_kg": float(model.body_subtreemass[self.root_body_id]),
            "center_of_mass_body_m": body.ipos.tolist(),
            "principal_inertia_kg_m2": body.inertia.tolist(),
            "principal_axes_in_body_quat_wxyz": body.iquat.tolist(),
            "rotors": rotors,
            "camera_vertical_fov_deg": cameras,
        }


@dataclass(frozen=True)
class RobotDefinition:
    robot_id: str
    schema_version: int
    root_body: str
    cameras: dict[str, str]
    rotor_sites: tuple[str, ...]
    landing_contacts: tuple[str, ...]
    mounting_slots: tuple[MountingSlot, ...] = ()

    @classmethod
    def load(cls, path=QUADROTOR_MANIFEST):
        try:
            data = json.loads(Path(path).read_text(encoding="utf-8"))
        except (UnicodeError, json.JSONDecodeError) as error:
            raise ValueError(f"{path}: invalid robot definition JSON") from error

        if not isinstance(data, dict):
            raise ValueError(f"{path}: robot definition must be an object")
        version = data.get("schema_version")
        if type(version) is not int or version not in (1, 2):
            raise ValueError(f"{path}: unsupported robot schema_version {version!r}")
        robot_id, root_body = data.get("robot_id"), data.get("root_body")
        if not _name(robot_id) or not _name(root_body):
            raise ValueError(f"{path}: robot_id and root_body must be nonempty names")
        cameras = data.get("cameras")
        if (not isinstance(cameras, dict)
                or (version == 1 and cameras.keys() != {"downward", "forward"})
                or not all(_name(role) and _name(name) for role, name in cameras.items())
                or len(cameras) != len(set(cameras.values()))):
            raise ValueError(f"{path}: invalid or duplicate cameras for robot schema {version}")
        rotor_sites = data.get("rotor_actuator_sites")
        contacts = data.get("landing_contact_geometries")
        for field, values in (("rotor_actuator_sites", rotor_sites),
                              ("landing_contact_geometries", contacts)):
            if (not isinstance(values, list) or not all(_name(value) for value in values)
                    or len(values) != len(set(values)) or (version == 1 and len(values) != 4)):
                raise ValueError(f"{path}: invalid or duplicate names in {field}")
        slots = load_slots(data.get("mounting_slots", {})) if version == 2 else ()
        return cls(robot_id, version, root_body, cameras, tuple(rotor_sites), tuple(contacts), slots)

    @property
    def downward_camera(self):
        return self.cameras.get("downward")

    @property
    def forward_camera(self):
        return self.cameras.get("forward")

    def attach_battery(self, scene, battery, position_m):
        """Add a uniform-density box aligned with the robot body's axes."""
        if not isinstance(battery, ComponentDefinition) or battery.category != "battery":
            raise ValueError("battery attachment requires a validated battery component")
        if (not isinstance(position_m, (tuple, list)) or len(position_m) != 3
                or not all(type(value) in (int, float) and math.isfinite(value) for value in position_m)):
            raise ValueError("battery mounting position must contain three finite body-frame coordinates in metres")
        body = scene.find(f"./worldbody/body[@name='{self.root_body}']")
        if body is None or body.find("inertial") is not None:
            raise ValueError("battery attachment requires a root body with inertia inferred from geoms")
        if scene.find(f".//geom[@name='{BATTERY_GEOM}']") is not None:
            raise ValueError("scene already contains a battery attachment")
        spec = battery.specification
        ET.SubElement(body, "geom", {
            "name": BATTERY_GEOM,
            "type": "box",
            "pos": " ".join(map(str, position_m)),
            "size": " ".join(str(length / 2) for length in spec.approximate_dimensions_lwh_m),
            "mass": str(spec.approximate_mass_kg),
        })

    def apply_total_mass(self, scene, mass_kg):
        mass = positive_mass_kg(mass_kg)
        body = scene.find(f"./worldbody/body[@name='{self.root_body}']")
        if body is None or body.find("body") is not None or body.find("inertial") is not None:
            raise ValueError("total-mass override requires a single geom-based robot body")
        if body.find(f"geom[@name='{BATTERY_GEOM}']") is not None:
            raise ValueError("total-mass override and battery attachment cannot be combined")

        # Physical geoms have explicit masses. Visual geoms can inherit zero mass.
        defaults = {
            default.get("class"): default.find("geom")
            for default in scene.findall(".//default[@class]")
        }
        physical_geoms = []
        for geom in body.findall("geom"):
            value = geom.get("mass")
            if value is None:
                default = defaults.get(geom.get("class"))
                if default is None or float(default.get("mass", "nan")) != 0:
                    raise ValueError("total-mass override requires explicit masses for physical geoms")
                continue
            geom_mass = float(value)
            if not math.isfinite(geom_mass) or geom_mass < 0:
                raise ValueError("robot geom mass must be finite and nonnegative")
            physical_geoms.append((geom, geom_mass))

        original = math.fsum(geom_mass for _, geom_mass in physical_geoms)
        if not physical_geoms or original <= 0:
            raise ValueError("robot must have positive mass before applying an override")
        for geom, geom_mass in physical_geoms:
            geom.set("mass", repr(mass * (geom_mass / original)))

    def resolve(self, model, *, allow_missing_forward=False):
        def find(kind, name, *, optional=False):
            index = mujoco.mj_name2id(model, kind, name)
            if index < 0 and not optional:
                raise ValueError(f"{self.robot_id}: missing {kind.name.removeprefix('mjOBJ_').lower()} {name!r}")
            return index

        def require_attachment(index, body_ids, name):
            if index >= 0 and body_ids[index] != body:
                raise ValueError(f"{self.robot_id}: {name!r} must be attached to {self.root_body!r}")

        body = find(mujoco.mjtObj.mjOBJ_BODY, self.root_body)
        if body == 0:
            raise ValueError(f"{self.robot_id}: root body cannot be the world")
        cameras = {}
        for role, name in self.cameras.items():
            index = find(mujoco.mjtObj.mjOBJ_CAMERA, name, optional=allow_missing_forward and role == "forward")
            require_attachment(index, model.cam_bodyid, name)
            if index >= 0:
                cameras[role] = index

        actuators = []
        for name in self.rotor_sites:
            site = find(mujoco.mjtObj.mjOBJ_SITE, name)
            require_attachment(site, model.site_bodyid, name)
            matches = [
                index for index in range(model.nu)
                if model.actuator_trntype[index] == mujoco.mjtTrn.mjTRN_SITE
                and model.actuator_trnid[index, 0] == site
            ]
            if len(matches) != 1:
                raise ValueError(f"{self.robot_id}: expected one site actuator for {name!r}, found {len(matches)}")
            actuators.append(matches[0])

        contacts = set()
        for name in self.landing_contacts:
            geom = find(mujoco.mjtObj.mjOBJ_GEOM, name)
            require_attachment(geom, model.geom_bodyid, name)
            contacts.add(geom)
        return RobotBindings(body, cameras, tuple(actuators), frozenset(contacts))
