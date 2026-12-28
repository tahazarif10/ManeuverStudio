"""Validated mass-only attachments to a robot body's named mounting slots."""

from dataclasses import asdict, dataclass, replace
import json
import math
import os
from pathlib import Path
import tempfile
import xml.etree.ElementTree as ET

import mujoco
import numpy as np

from simulation.model.component_definition import _object, _text, _vector
from simulation.model.sensor_mounting import CAMERA_ID, SensorMount
from simulation.model.tello_camera_module import add_camera
from simulation.model.tello_tof_module import add_optics


@dataclass(frozen=True)
class MountingSlot:
    slot_id: str
    component_type: str
    interface_id: str
    position_m: tuple[float, ...] | None
    orientation_wxyz: tuple[float, ...] | None
    stock_geom: str | None

    @classmethod
    def from_data(cls, slot_id, data):
        data = _object(data, f"slot {slot_id}", {
            "component_type", "interface_id", "position_m", "orientation_wxyz", "stock_geom",
        })
        position = data.get("position_m")
        rotation = data.get("orientation_wxyz")
        if position is not None:
            position = _vector(position, "slot.position_m", 3)
        if rotation is not None:
            rotation = _vector(rotation, "slot.orientation_wxyz", 4)
            if not math.isclose(math.hypot(*rotation), 1.0, abs_tol=1e-6):
                raise ValueError("slot.orientation_wxyz must be a unit quaternion")
        stock = data.get("stock_geom")
        return cls(_text(slot_id, "slot ID"), _text(data.get("component_type"), "slot.component_type"),
                   _text(data.get("interface_id"), "slot.interface_id"), position, rotation,
                   None if stock is None else _text(stock, "slot.stock_geom"))


def load_slots(data):
    if not isinstance(data, dict):
        raise ValueError("mounting_slots must be an object keyed by slot ID")
    slots = tuple(MountingSlot.from_data(slot_id, slot) for slot_id, slot in data.items())
    stock = [slot.stock_geom for slot in slots if slot.stock_geom is not None]
    if len(stock) != len(set(stock)):
        raise ValueError("a stock geometry cannot occupy multiple slots")
    return slots


@dataclass(frozen=True)
class ComponentConfiguration:
    robot_id: str
    installations: tuple[tuple[str, str], ...] = ()
    mode: str = "realistic"
    experimental_attachments: tuple[SensorMount, ...] = ()

    @property
    def has_installations(self):
        return bool(self.installations or self.experimental_attachments)

    def validate_mode(self):
        if self.mode not in ("realistic", "creative"):
            raise ValueError("component configuration mode must be realistic or creative")
        if self.mode == "realistic" and self.experimental_attachments:
            raise ValueError("experimental attachments require Creative mode")
        if self.experimental_attachments and self.robot_id != "ryze_tello":
            raise ValueError("Experimental sensor modules require a Tello project")
        if sum(part.module_id == CAMERA_ID for part in self.experimental_attachments) > 1:
            raise ValueError("Only one experimental camera can be installed")
        occupied = [slot for slot, _ in self.installations]
        occupied.extend(part.slot_id for part in self.experimental_attachments)
        if len(occupied) != len(set(occupied)):
            raise ValueError("a mounting slot is already occupied")

    @classmethod
    def from_data(cls, data):
        data = _object(data, "component configuration", {
            "schema_version", "robot_id", "installations", "mode", "experimental_attachments",
        })
        if type(data.get("schema_version")) is not int or data["schema_version"] != 1:
            raise ValueError("component configuration requires schema_version 1")
        installs = data.get("installations")
        if not isinstance(installs, list):
            raise ValueError("installations must be a list")
        entries = []
        for item in installs:
            item = _object(item, "installation", {"slot_id", "component_id"})
            slot = _text(item.get("slot_id"), "slot_id")
            part = _text(item.get("component_id"), "component_id")
            entries.append((slot, part))
        experimental = data.get("experimental_attachments", [])
        if not isinstance(experimental, list):
            raise ValueError("experimental_attachments must be a list")
        config = cls(_text(data.get("robot_id"), "robot_id"), tuple(entries), data.get("mode", "realistic"),
                     tuple(SensorMount.from_data(item) for item in experimental))
        config.validate_mode()
        return config

    @classmethod
    def load(cls, path):
        return cls.from_data(json.loads(Path(path).read_text(encoding="utf-8")))

    def to_data(self):
        return {
            "schema_version": 1,
            "robot_id": self.robot_id,
            "mode": self.mode,
            "experimental_attachments": [part.to_data() for part in self.experimental_attachments],
            "installations": [{"slot_id": slot, "component_id": part} for slot, part in self.installations],
        }

    def save(self, path):
        path = Path(path)
        data = self.to_data()
        self.from_data(data)
        pending = None
        try:
            with tempfile.NamedTemporaryFile(mode="w", encoding="utf-8", dir=path.parent, delete=False) as file:
                pending = Path(file.name)
                json.dump(data, file, indent=2)
                file.write("\n")
            os.replace(pending, path)
        finally:
            if pending is not None:
                pending.unlink(missing_ok=True)

    def reset_to_stock(self):
        return ComponentConfiguration(self.robot_id, mode=self.mode)


def _mass_geom(slot, label, mass_kg, physical):
    if slot.position_m is None or slot.orientation_wxyz is None:
        raise ValueError(f"{slot.slot_id}: mounting transform is unknown")
    if mass_kg is None or physical is None:
        raise ValueError(f"{label}: mass, center of mass and inertia are required")

    # A homogeneous ellipsoid with these semiaxes has the exact supplied
    # mass and diagonal inertia. Its axes coincide with the attachment axes.
    moments = physical.inertia_diagonal_kg_m2
    squares = [5 * (moments[(i + 1) % 3] + moments[(i + 2) % 3] - moment) / (2 * mass_kg)
               for i, moment in enumerate(moments)]
    if not all(math.isfinite(value) and value > 0 for value in squares):
        raise ValueError(f"{label}: inertia must satisfy the strict triangle inequalities")
    rotation = np.array(slot.orientation_wxyz)
    rotation /= np.linalg.norm(rotation)
    offset = np.empty(3)
    mujoco.mju_rotVecQuat(offset, np.asarray(physical.center_of_mass_m), rotation)

    def values(items):
        return " ".join(format(value, ".17g") for value in items)

    position = np.asarray(slot.position_m) + offset
    if not np.all(np.isfinite(position)):
        raise ValueError(f"{label}: transformed center of mass must be finite")
    return ET.Element("geom", name=f"component_{slot.slot_id}", type="ellipsoid",
                      pos=values(position),
                      quat=values(rotation), size=values(math.sqrt(value) for value in squares),
                      mass=format(mass_kg, ".17g"), contype="0", conaffinity="0",
                      group="3", rgba="0 0 0 0")


def plan_component_configuration(scene, definition, profiles, configuration):
    """Validate all overrides before changing the scene."""
    if configuration.robot_id != definition.robot_id:
        raise ValueError("component configuration belongs to a different robot model")
    configuration.validate_mode()
    if not configuration.has_installations:
        return None, []

    bodies = [body for body in scene.iter("body") if body.get("name") == definition.root_body]
    if len(bodies) != 1:
        raise ValueError("component mounting requires one robot root body")
    body = bodies[0]
    compiler = scene.find("compiler")
    if (body.find("inertial") is not None or
            (compiler is not None and compiler.get("inertiafromgeom") == "false")):
        raise ValueError("component mounting requires mass and inertia inferred from geometry")
    first, last = map(int, compiler.get("inertiagrouprange", "0 5").split()) if compiler is not None else (0, 5)
    slots = {slot.slot_id: slot for slot in definition.mounting_slots}
    catalog = {part.component_id: part for part in profiles}
    changes = []

    def queue(slot, geom):
        if not first <= int(geom.get("group", "0")) <= last:
            raise ValueError("compiler excludes the component inertia geometry group")
        slot_id = slot.slot_id
        if any(existing.get("name") == geom.get("name") for existing in scene.iter("geom")):
            raise ValueError(f"mounting slot {slot_id!r} is already present in the scene")
        old = None
        if slot.stock_geom is not None:
            existing = [item for item in body.findall("geom") if item.get("name") == slot.stock_geom]
            if (len(existing) != 1 or existing[0].get("mass") is None
                    or any(existing[0].get(field) != "0" for field in ("contype", "conaffinity"))):
                raise ValueError(f"{slot_id}: stock mass geometry is missing or is not a mass-only proxy")
            old = existing[0]
            if any(previous is old for previous, _ in changes):
                raise ValueError("a stock geometry cannot be replaced twice")
        changes.append((old, geom))

    for slot_id, component_id in configuration.installations:
        slot = slots.get(slot_id)
        part = catalog.get(component_id)
        if slot is None or part is None:
            raise ValueError(f"unknown mounting slot or component: {slot_id!r}, {component_id!r}")
        fit = part.compatibility_for(configuration.robot_id)
        if fit.status != "compatible":
            raise ValueError(f"{component_id}: {fit.status} compatibility: {fit.reason}")
        category = "replacement" if slot.stock_geom is not None else "add_on"
        if part.category != category or part.component_type != slot.component_type:
            raise ValueError(f"{component_id}: {slot_id} requires category {category} and type {slot.component_type}")
        geom = _mass_geom(slot, component_id, part.mass_kg, part.mass_properties)
        if fit.mounting is None or dict(fit.mounting.interfaces).get("attachment_id") != slot.interface_id:
            raise ValueError(f"{component_id}: attachment interface does not match {slot_id}")
        queue(slot, geom)

    for mount in configuration.experimental_attachments:
        mount = SensorMount.from_data(mount.to_data())
        if mount.sensor_id in slots:
            raise ValueError(f"{mount.sensor_id}: sensor ID is reserved for a manufacturer mounting slot")
        posed = MountingSlot(mount.sensor_id, mount.profile.kind, "experimental", mount.position_m, mount.orientation_wxyz, None)

        def values(items):
            return " ".join(format(value, ".17g") for value in items)

        queue(posed, ET.Element("geom", name=f"component_{mount.sensor_id}", type="box",
                                size=values(length / 2 for length in mount.profile.dimensions_m),
                                pos=values(posed.position_m), quat=values(posed.orientation_wxyz),
                                mass=format(mount.profile.mass_kg, ".17g"), rgba=mount.profile.color,
                                contype="1", conaffinity="1", group="0"))

    return body, changes


def apply_component_configuration(scene, definition, profiles, configuration):
    """Apply validated overrides to a fresh MJCF tree before MuJoCo compilation."""
    body, changes = plan_component_configuration(scene, definition, profiles, configuration)
    for old, geom in changes:
        if old is not None:
            body.remove(old)
        body.append(geom)
    for mount in configuration.experimental_attachments:
        if mount.module_id == CAMERA_ID:
            add_camera(body, mount)
        else:
            add_optics(scene, body, mount)
