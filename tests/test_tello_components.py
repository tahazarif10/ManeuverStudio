"""Validation of the standard Tello component profile."""

from copy import deepcopy
from dataclasses import replace
import json
import unittest

from simulation import ASSET_ROOT
from simulation.engine import Simulation
from simulation.model.component_definition import ComponentProfile
from simulation.model.robot_registry import _validate_components, get_robot_model


TELLO = "ryze_tello"
PROFILE = ASSET_ROOT / "components" / "profiles" / "ryze-tello-flight-battery.json"


class TelloComponentTests(unittest.TestCase):
    def setUp(self):
        self.data = json.loads(PROFILE.read_text(encoding="utf-8"))

    def test_stock_battery_has_documented_ratings_and_unknowns(self):
        stock = next(part for part in get_robot_model(TELLO).stock_components if part.component_type == "battery")
        self.assertEqual(stock, ComponentProfile.load(PROFILE))
        self.assertEqual((stock.category, stock.component_type), ("stock", "battery"))
        self.assertEqual((stock.mass_kg, stock.mass_tolerance_kg), (0.025, 0.002))
        electrical = dict(stock.electrical)
        self.assertEqual((electrical["chemistry"], electrical["nominal_voltage_v"],
                          electrical["capacity_ah"], electrical["energy_wh"]), ("LiPo", 3.8, 1.1, 4.18))
        self.assertIsNone(stock.dimensions_lwh_m)
        self.assertIsNone(electrical["configuration"])
        fit = stock.compatibility_for(TELLO)
        self.assertEqual(fit.status, "compatible")
        self.assertIsNone(fit.mounting.position_m)
        self.assertIsNone(fit.mounting.orientation_wxyz)
        self.assertIsNone(dict(fit.mounting.interfaces)["electrical"])
        self.assertEqual(stock.compatibility_for("unlisted_robot").status, "unknown")

    def test_accepts_all_categories_and_explicit_compatibility_states(self):
        for category, status in (("stock", "compatible"), ("replacement", "unknown"), ("add_on", "incompatible")):
            with self.subTest(category=category):
                data = deepcopy(self.data)
                data["category"] = category
                data["compatibility"][TELLO] = {"status": status, "reason": "Schema fixture"}
                data["dimensions_lwh_m"] = [0.05, 0.02, 0.01]
                profile = ComponentProfile.from_data(data)
                self.assertEqual(profile.dimensions_lwh_m, (0.05, 0.02, 0.01))
                self.assertEqual(profile.compatibility_for(TELLO).status, status)

    def test_mounting_accepts_body_pose(self):
        mount = self.data["compatibility"][TELLO]["mounting"]
        mount.update(position_m=[-0.01, 0, 0.005], orientation_wxyz=[1, 0, 0, 0])
        parsed = ComponentProfile.from_data(self.data).compatibility_for(TELLO).mounting
        self.assertEqual(parsed.position_m, (-0.01, 0, 0.005))
        self.assertEqual(parsed.orientation_wxyz, (1, 0, 0, 0))

    def test_rejects_bad_ratings_dimensions_categories_and_source(self):
        cases = (("mass_kg", True), ("mass_tolerance_kg", 0.026), ("dimensions_lwh_m", [1, 2, -1]),
                 ("electrical", {"nominal_voltage_v": float("inf")}), ("category", "battery"),
                 ("source", {"kind": "manufacturer", "url": "http://example.test"}))
        for key, value in cases:
            with self.subTest(key=key):
                with self.assertRaises(ValueError):
                    ComponentProfile.from_data({**self.data, key: value})

    def test_rejects_bad_mounting_and_missing_compatibility_reason(self):
        fit = self.data["compatibility"][TELLO]
        for field, value in (("orientation_wxyz", [0, 0, 0, 0]), ("position_m", [1, 2, False])):
            with self.subTest(field=field):
                bad = {**fit, "mounting": {**fit["mounting"], field: value}}
                with self.assertRaises(ValueError):
                    ComponentProfile.from_data({**self.data, "compatibility": {TELLO: bad}})
        del fit["reason"]
        with self.assertRaisesRegex(ValueError, "reason"):
            ComponentProfile.from_data(self.data)

    def test_registry_rejects_duplicate_wrong_category_and_inconsistent_mass(self):
        model = get_robot_model(TELLO)
        stock = next(part for part in model.stock_components if part.component_type == "battery")
        for entries in ((stock, stock), (replace(stock, category="replacement"),),
                        (replace(stock, mass_kg=0.024),)):
            with self.subTest(entries=entries):
                with self.assertRaises(ValueError):
                    _validate_components(replace(model, stock_components=entries))

    def test_catalog_lists_stock_sensors_and_official_accessories(self):
        from installer.package_payload import PROJECT_FILES

        model = get_robot_model(TELLO)
        self.assertEqual({part.component_type for part in model.stock_components},
                         {"battery", "camera", "vision_positioning_system", "range_sensor", "imu"})
        self.assertEqual({(part.component_type, part.category) for part in model.accessory_components},
                         {("propeller", "replacement"), ("propeller_guard", "add_on")})
        parts = (*model.stock_components, *model.accessory_components)
        self.assertEqual([part.mass_kg for part in parts if part.mass_kg is not None], [0.025])
        for part in parts:
            with self.subTest(component=part.component_id):
                ref = f"components/profiles/{part.component_id}.json"
                self.assertIn(ref, PROJECT_FILES)
                self.assertEqual(ComponentProfile.load(ASSET_ROOT / ref), part)
                fit = part.compatibility_for(TELLO)
                self.assertEqual(fit.status, "compatible")
                self.assertIsNone(fit.mounting.position_m)
                self.assertIsNone(fit.mounting.orientation_wxyz)

    def test_sdk_profiles_distinguish_video_range_and_imu_telemetry(self):
        model = get_robot_model(TELLO)
        parts = {p.component_type: p for p in (*model.stock_components, *model.accessory_components)}
        access = {kind: part.sdk_access for kind, part in parts.items() if part.sdk_access is not None}
        self.assertEqual({kind: sdk.video_roles for kind, sdk in access.items() if sdk.video_roles},
                         {"camera": ("forward",)})
        self.assertEqual(access["vision_positioning_system"].commands, ())
        self.assertEqual(access["vision_positioning_system"].state_fields, ())
        self.assertEqual(access["range_sensor"].commands, ("tof?",))
        self.assertEqual(access["range_sensor"].state_fields, ("tof",))
        self.assertEqual(access["imu"].commands, ("attitude?", "acceleration?"))
        self.assertIsNone(dict(parts["camera"].specifications)["field_of_view_axis"])
        self.assertIsNone(dict(parts["range_sensor"].specifications)["hardware_range_max_m"])
        self.assertIsNone(dict(parts["imu"].specifications)["raw_sample_rate_hz"])
        self.assertEqual(dict(parts["propeller"].specifications)["nominal_diameter_m"], 0.0762)

    def test_registry_rejects_an_unsupported_video_role(self):
        model = get_robot_model(TELLO)
        for component_type, role in (("camera", "downward"), ("vision_positioning_system", "forward")):
            with self.subTest(component_type=component_type, role=role):
                part = next(p for p in model.stock_components if p.component_type == component_type)
                unverified = replace(part, sdk_access=replace(part.sdk_access, video_roles=(role,)))
                stock = tuple(unverified if p == part else p for p in model.stock_components)
                with self.assertRaisesRegex(ValueError, "unsupported video role"):
                    _validate_components(replace(model, stock_components=stock))

    def test_rejects_malformed_specifications_and_sdk_lists(self):
        for section in (
            {"specifications": {"sample_rate_hz": float("nan")}},
            {"sdk_access": {"version": "1.3", "source_url": "https://example.test", "reason": "Fixture",
                            "video_roles": "forward"}},
            {"sdk_access": {"version": "1.3", "source_url": "https://example.test", "reason": "Fixture",
                            "commands": ["tof?", "tof?"]}},
        ):
            with self.subTest(section=section):
                with self.assertRaises(ValueError):
                    ComponentProfile.from_data({**self.data, **section})

    def test_installed_pack_cannot_be_applied_again(self):
        model = get_robot_model(TELLO)
        with self.assertRaisesRegex(ValueError, "modeled battery"):
            Simulation(robot_model_id=TELLO, battery=model.stock_components[0], battery_position_m=(0, 0, 0))
