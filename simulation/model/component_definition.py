"""Load local component catalog entries without importing the simulator.

Schema 1 supports battery definitions and custom overlays. An overlay names
its manufacturer base by ID, carries its own provenance, and supplies only
the specification fields it changes. Pass the loaded base to load().
Schema 2 describes components and robot-specific fit without authorizing an
attachment or changing a loaded model.
"""

from dataclasses import dataclass
import hashlib
import json
import math
from pathlib import Path
import re
from urllib.parse import urlsplit
from uuid import uuid4


def _object(value, field, allowed):
    if not isinstance(value, dict):
        raise ValueError(f"{field} must be an object")
    unknown = value.keys() - allowed
    if unknown:
        raise ValueError(f"{field} has unsupported fields: {', '.join(sorted(unknown))}")
    return value


def _text(value, field):
    if not isinstance(value, str) or not value.strip() or value != value.strip():
        raise ValueError(f"{field} must be nonempty text without surrounding whitespace")
    return value


def _positive(value, field):
    try:
        if type(value) in (int, float) and math.isfinite(value) and value > 0:
            return float(value)
    except OverflowError:
        pass
    raise ValueError(f"{field} must be a finite positive number")


@dataclass(frozen=True)
class ComponentSource:
    kind: str
    url: str | None = None
    note: str | None = None


@dataclass(frozen=True)
class BatterySpecification:
    chemistry: str
    configuration: str
    nominal_voltage_v: float
    capacity_ah: float
    approximate_mass_kg: float
    approximate_dimensions_lwh_m: tuple[float, float, float]
    advertised_discharge_c: float
    connector: str

    @classmethod
    def from_data(cls, data, base=None):
        fields = cls.__dataclass_fields__
        values = {
            field: getattr(base, field)
            for field in fields
        } if base is not None else {}
        values.update(_object(data, "specification", fields.keys()))
        dimensions = values.get("approximate_dimensions_lwh_m")
        if not isinstance(dimensions, (list, tuple)) or len(dimensions) != 3:
            raise ValueError("approximate_dimensions_lwh_m must contain length, width, and height")
        values["approximate_dimensions_lwh_m"] = tuple(
            _positive(dimension, "approximate_dimensions_lwh_m") for dimension in dimensions
        )
        for field in ("nominal_voltage_v", "capacity_ah", "approximate_mass_kg", "advertised_discharge_c"):
            values[field] = _positive(values.get(field), field)
        for field in ("chemistry", "connector", "configuration"):
            values[field] = _text(values.get(field), field)
        if not re.fullmatch(r"[1-9][0-9]*S[1-9][0-9]*P", values["configuration"]):
            raise ValueError("configuration must use positive series and parallel counts, such as 3S1P")
        return cls(**values)


@dataclass(frozen=True)
class ComponentDefinition:
    component_id: str
    schema_version: int
    category: str
    manufacturer: str
    model: str
    sku: str
    source: ComponentSource
    specification: BatterySpecification
    base_component_id: str | None = None
    display_name: str | None = None

    @classmethod
    def load(cls, path, *, base=None, manufacturer_directory=None):
        """Read and validate a manufacturer entry or a custom overlay."""
        try:
            data = json.loads(Path(path).read_text(encoding="utf-8"))
            if isinstance(data, dict) and "base_sha256" in data:
                base, _ = cls._pinned_base(manufacturer_directory, data.get("base_component_id"),
                                           data["base_sha256"])
            return cls._from_data(data, base)
        except ValueError as error:
            raise ValueError(f"{path}: {error}") from error

    @classmethod
    def _pinned_base(cls, directory, component_id, expected_hash):
        if directory is None or not isinstance(component_id, str) or not re.fullmatch(
                r"[a-z0-9]+(?:-[a-z0-9]+)*", component_id):
            raise ValueError("a valid manufacturer base is required")
        raw = (Path(directory) / f"{component_id}.json").read_bytes()
        digest = hashlib.sha256(raw).hexdigest()
        if expected_hash != digest:
            raise ValueError(f"pinned manufacturer definition has changed: {component_id}")
        return cls._from_data(json.loads(raw), None), digest

    @classmethod
    def create_battery_variant(cls, directory, manufacturer_directory, *, base_id, base_sha256,
                               display_name, specification):
        """Validate and create a new local definition without replacing any entry."""
        base, digest = cls._pinned_base(manufacturer_directory, base_id, base_sha256)
        component_id = f"custom-{uuid4().hex}"
        data = {
            "component_id": component_id,
            "schema_version": 1,
            "category": "battery",
            "base_component_id": base_id,
            "base_sha256": digest,
            "display_name": display_name,
            "source": {"kind": "custom", "note": "User-created battery variant"},
            "specification": specification,
        }
        cls._from_data(data, base)
        directory = Path(directory)
        directory.mkdir(parents=True, exist_ok=True)
        path = directory / f"{component_id}.json"
        with path.open("x", encoding="utf-8") as output:
            json.dump(data, output, indent=2, allow_nan=False)
            output.write("\n")
        return path

    @classmethod
    def _from_data(cls, data, base):
        shared = {"component_id", "schema_version", "category", "source", "specification"}
        variant_fields = {"base_component_id", "base_sha256", "display_name"}
        data = _object(data, "component", shared | {"manufacturer", "model", "sku"} | variant_fields)
        component_id = data.get("component_id")
        if not isinstance(component_id, str) or not re.fullmatch(r"[a-z0-9]+(?:-[a-z0-9]+)*", component_id):
            raise ValueError("component_id must use lowercase letters, digits, and hyphen separators")
        version = data.get("schema_version")
        if type(version) is not int or version != 1:
            raise ValueError(f"unsupported schema_version {version!r}")
        category = data.get("category")
        if category != "battery":
            raise ValueError(f"unsupported component category {category!r}")

        if "base_component_id" in data:
            _object(data, "custom component", shared | variant_fields)
            base_id = data["base_component_id"]
            if (base is None or base.source.kind != "manufacturer" or base.component_id != base_id
                    or base.category != category):
                raise ValueError("base_component_id must identify the supplied manufacturer definition")
            if component_id == base_id:
                raise ValueError("custom component_id must differ from its base_component_id")
            source = _object(data.get("source"), "source", {"kind", "note"})
            if source.get("kind") != "custom":
                raise ValueError("custom component source.kind must be custom")
            return cls(component_id, version, category, base.manufacturer, base.model, base.sku,
                       ComponentSource("custom", note=_text(source.get("note"), "source.note")),
                       BatterySpecification.from_data(data.get("specification"), base.specification), base_id,
                       _text(data["display_name"], "display_name") if "display_name" in data else None)

        _object(data, "manufacturer component", shared | {"manufacturer", "model", "sku"})
        source = _object(data.get("source"), "source", {"kind", "url"})
        if source.get("kind") != "manufacturer":
            raise ValueError("manufacturer component source.kind must be manufacturer")
        url = _text(source.get("url"), "source.url")
        parts = urlsplit(url)
        if parts.scheme != "https" or not parts.hostname or any(char.isspace() for char in url):
            raise ValueError("source.url must be an HTTPS URL")
        return cls(component_id, version, category, _text(data.get("manufacturer"), "manufacturer"),
                   _text(data.get("model"), "model"), _text(data.get("sku"), "sku"),
                   ComponentSource("manufacturer", url=url),
                   BatterySpecification.from_data(data.get("specification")))


def _vector(value, field, length, *, positive=False):
    if not isinstance(value, list) or len(value) != length:
        raise ValueError(f"{field} must have {length} numeric values")
    if positive:
        return tuple(_positive(item, field) for item in value)
    try:
        if all(type(item) in (int, float) and math.isfinite(item) for item in value):
            return tuple(float(item) for item in value)
    except OverflowError:
        pass
    raise ValueError(f"{field} must have finite numeric values")


@dataclass(frozen=True)
class Mounting:
    position_m: tuple[float, ...] | None
    orientation_wxyz: tuple[float, ...] | None
    interfaces: tuple[tuple[str, str | None], ...]

    @classmethod
    def from_data(cls, data):
        data = _object(data, "mounting", {"position_m", "orientation_wxyz", "interfaces"})
        pos = data.get("position_m")
        quat = data.get("orientation_wxyz")
        if pos is not None:
            pos = _vector(pos, "mounting.position_m", 3)
        if quat is not None:
            quat = _vector(quat, "mounting.orientation_wxyz", 4)
            if not math.isclose(math.hypot(*quat), 1.0, abs_tol=1e-6):
                raise ValueError("mounting.orientation_wxyz must be a unit quaternion")
        interfaces = data.get("interfaces", {})
        if not isinstance(interfaces, dict):
            raise ValueError("mounting.interfaces must be an object")
        return cls(pos, quat, tuple(
            (_text(name, "interface name"), None if value is None else _text(value, f"interface {name}"))
            for name, value in interfaces.items()
        ))


@dataclass(frozen=True)
class ComponentCompatibility:
    robot_id: str
    status: str
    reason: str
    mounting: Mounting | None


def _sdk_list(value, field):
    if not isinstance(value, list):
        raise ValueError(f"{field} must be a list")
    items = tuple(_text(item, field) for item in value)
    if len(set(items)) != len(items):
        raise ValueError(f"{field} must not contain duplicates")
    return items


@dataclass(frozen=True)
class ComponentSdkAccess:
    version: str
    source_url: str
    reason: str
    video_roles: tuple[str, ...] = ()
    commands: tuple[str, ...] = ()
    state_fields: tuple[str, ...] = ()

    @classmethod
    def from_data(cls, data):
        data = _object(data, "sdk_access", set(cls.__dataclass_fields__))
        url = _text(data.get("source_url"), "sdk_access.source_url")
        parsed = urlsplit(url)
        if parsed.scheme != "https" or not parsed.hostname or any(char.isspace() for char in url):
            raise ValueError("sdk_access.source_url must be an HTTPS URL")
        return cls(_text(data.get("version"), "sdk_access.version"), url,
                   _text(data.get("reason"), "sdk_access.reason"),
                   *(_sdk_list(data.get(field, []), f"sdk_access.{field}")
                     for field in ("video_roles", "commands", "state_fields")))


def _specification(value, field):
    if value is None or type(value) is bool:
        return value
    if isinstance(value, str):
        return _text(value, field)
    try:
        if type(value) in (int, float) and math.isfinite(value):
            return value
    except OverflowError:
        pass
    raise ValueError(f"{field} must be text, a boolean, a finite number, or null")


@dataclass(frozen=True)
class ComponentMassProperties:
    """Center and principal moments expressed along the attachment frame axes."""

    center_of_mass_m: tuple[float, ...]
    inertia_diagonal_kg_m2: tuple[float, ...]

    @classmethod
    def from_data(cls, data):
        data = _object(data, "mass_properties", set(cls.__dataclass_fields__))
        center = _vector(data.get("center_of_mass_m"), "mass_properties.center_of_mass_m", 3)
        inertia = _vector(data.get("inertia_diagonal_kg_m2"), "mass_properties.inertia_diagonal_kg_m2", 3, positive=True)
        a, b, c = sorted(inertia)
        if c - b >= a:
            raise ValueError("mass_properties inertia must satisfy the strict triangle inequalities")
        return cls(center, inertia)


@dataclass(frozen=True)
class ComponentProfile:
    """Schema 2 metadata. Loading a profile never changes an airframe or adds mass."""

    component_id: str
    manufacturer: str
    model: str
    component_type: str
    category: str
    source: ComponentSource
    dimensions_lwh_m: tuple[float, ...] | None
    mass_kg: float | None
    mass_tolerance_kg: float | None
    electrical: tuple[tuple[str, str | float | None], ...]
    compatibility: tuple[ComponentCompatibility, ...]
    specifications: tuple[tuple[str, str | int | float | bool | None], ...] = ()
    sdk_access: ComponentSdkAccess | None = None
    mass_properties: ComponentMassProperties | None = None

    def compatibility_for(self, robot_id):
        for entry in self.compatibility:
            if entry.robot_id == robot_id:
                return entry
        return ComponentCompatibility(robot_id, "unknown", "No compatibility evidence is recorded.", None)

    @classmethod
    def load(cls, path):
        return cls.from_data(json.loads(Path(path).read_text(encoding="utf-8")))

    @classmethod
    def from_data(cls, data):
        data = _object(data, "component profile", set(cls.__dataclass_fields__) | {"schema_version"})
        if type(data.get("schema_version")) is not int or data["schema_version"] != 2:
            raise ValueError("component profile requires schema_version 2")
        component_id = _text(data.get("component_id"), "component_id")
        if not re.fullmatch(r"[a-z0-9]+(?:-[a-z0-9]+)*", component_id):
            raise ValueError("component_id must use lowercase letters, digits, and hyphen separators")
        component_type = _text(data.get("component_type"), "component_type")
        if not re.fullmatch(r"[a-z][a-z0-9_]*", component_type):
            raise ValueError("component_type must be a lowercase identifier")
        category = data.get("category")
        if category not in ("stock", "replacement", "add_on"):
            raise ValueError("category must be stock, replacement, or add_on")

        source = _object(data.get("source"), "source", {"kind", "url", "note"})
        kind = _text(source.get("kind"), "source.kind")
        url = _text(source.get("url"), "source.url")
        parts = urlsplit(url)
        if parts.scheme != "https" or not parts.hostname or any(char.isspace() for char in url):
            raise ValueError("source.url must be an HTTPS URL")
        note = source.get("note")
        if note is not None:
            note = _text(note, "source.note")

        dimensions = data.get("dimensions_lwh_m")
        if dimensions is not None:
            dimensions = _vector(dimensions, "dimensions_lwh_m", 3, positive=True)
        mass = data.get("mass_kg")
        tolerance = data.get("mass_tolerance_kg")
        if mass is not None:
            mass = _positive(mass, "mass_kg")
        if tolerance is not None:
            tolerance = _positive(tolerance, "mass_tolerance_kg")
            if mass is None or tolerance >= mass:
                raise ValueError("mass_tolerance_kg must be less than the nominal mass_kg")

        numeric = {"nominal_voltage_v", "capacity_ah", "energy_wh", "max_charging_power_w"}
        electrical = _object(data.get("electrical", {}), "electrical", numeric | {"chemistry", "configuration"})
        ratings = tuple((name, None if value is None else
                         _positive(value, f"electrical.{name}") if name in numeric else
                         _text(value, f"electrical.{name}")) for name, value in electrical.items())

        entries = data.get("compatibility", {})
        if not isinstance(entries, dict):
            raise ValueError("compatibility must be an object keyed by robot ID")
        compatibility = []
        for robot_id, info in entries.items():
            _text(robot_id, "robot ID")
            info = _object(info, f"compatibility.{robot_id}", {"status", "reason", "mounting"})
            status = info.get("status")
            if status not in ("compatible", "incompatible", "unknown"):
                raise ValueError(f"unsupported compatibility status for {robot_id}")
            mount = info.get("mounting")
            compatibility.append(ComponentCompatibility(
                robot_id, status, _text(info.get("reason"), f"compatibility.{robot_id}.reason"),
                None if mount is None else Mounting.from_data(mount)
            ))

        specifications = data.get("specifications", {})
        if not isinstance(specifications, dict):
            raise ValueError("specifications must be an object")
        measurements = tuple((_text(name, "specification name"), _specification(value, f"specifications.{name}"))
                             for name, value in specifications.items())
        sdk_access = data.get("sdk_access")
        if sdk_access is not None:
            sdk_access = ComponentSdkAccess.from_data(sdk_access)
        properties = data.get("mass_properties")
        if properties is not None:
            if mass is None:
                raise ValueError("mass_properties requires a known mass_kg")
            properties = ComponentMassProperties.from_data(properties)
        return cls(component_id, _text(data.get("manufacturer"), "manufacturer"),
                   _text(data.get("model"), "model"), component_type, category,
                   ComponentSource(kind, url=url, note=note), dimensions, mass, tolerance,
                   ratings, tuple(compatibility), measurements, sdk_access, properties)
