"""Synthetic attachment fixtures for the Tello component mounting API."""

from contextlib import closing
from dataclasses import replace
import math
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

import mujoco
import numpy as np

from simulation.engine import Simulation
from simulation.model.component_definition import ComponentProfile
from simulation.model.component_mounting import ComponentConfiguration, apply_component_configuration, load_slots
from simulation.model.robot_definition import RobotDefinition
from simulation.model.robot_registry import get_robot_model

TELLO = "ryze_tello"
SCENE = """<mujoco><worldbody><body name="fixture">
    <freejoint/>
    <geom name="chassis" type="box" size="0.1 0.1 0.1" mass="2"/>
    <geom name="stock_pack" type="box" size="0.02 0.02 0.02" mass="0.25" pos="0.2 0 0"
          contype="0" conaffinity="0"/>
</body></worldbody></mujoco>"""


def component(name, kind, category, mass, center, inertia, interface, status="compatible"):
    return ComponentProfile.from_data({
        "schema_version": 2, "component_id": name, "manufacturer": "Synthetic", "model": name,
        "component_type": kind, "category": category,
        "source": {"kind": "fixture", "url": "https://example.test/fixture"}, "mass_kg": mass,
        "mass_properties": {"center_of_mass_m": center, "inertia_diagonal_kg_m2": inertia},
        "compatibility": {TELLO: {"status": status, "reason": "Synthetic test data",
                                  "mounting": {"interfaces": {"attachment_id": interface}}}},
    })


def config(*pairs):
    return ComponentConfiguration.from_data({
        "schema_version": 1, "robot_id": TELLO,
        "installations": [{"slot_id": slot, "component_id": part} for slot, part in pairs],
    })


class TelloMountingTests(unittest.TestCase):
    def setUp(self):
        quarter_turn = [math.sqrt(0.5), 0, 0, math.sqrt(0.5)]
        slots = load_slots({
            "pack": {"component_type": "battery", "interface_id": "test-pack", "stock_geom": "stock_pack",
                     "position_m": [0.2, 0, 0], "orientation_wxyz": quarter_turn},
            "payload": {"component_type": "payload", "interface_id": "test-payload",
                        "position_m": [-0.1, 0, 0.2], "orientation_wxyz": [1, 0, 0, 0]},
        })
        self.definition = RobotDefinition(TELLO, 2, "fixture", {}, (), (), slots)
        self.pack = component("fixture-pack", "battery", "replacement", 1, [0.03, 0, 0],
                              [0.002, 0.003, 0.004], "test-pack")
        self.payload = component("fixture-payload", "payload", "add_on", 0.5, [0, 0, 0],
                                 [0.001, 0.001, 0.001], "test-payload")
        self.both = config(("pack", self.pack.component_id), ("payload", self.payload.component_id))

    def test_simulation_compiles_mass_center_and_rotated_inertia(self):
        fixture_model = replace(get_robot_model(TELLO), camera_roles=(), built_in_sensors=frozenset(),
                                accessory_components=(self.pack, self.payload))
        with patch("simulation.engine.get_robot_model", return_value=fixture_model), patch(
            "simulation.engine.RobotDefinition.load", return_value=self.definition
        ), closing(Simulation(robot_model_id=TELLO, preview_only=True, render=False, scene_xml=SCENE,
                              component_configuration=self.both)) as sim:
            model = sim.model
            self.assertEqual(model.body("fixture").mass.item(), 3.5)
            self.assertEqual(mujoco.mj_name2id(model, mujoco.mjtObj.mjOBJ_GEOM, "stock_pack"), -1)
            np.testing.assert_allclose(model.geom("component_pack").pos, [.2, .03, 0])
            masses = [2, 1, .5]
            centers = np.array([[0, 0, 0], [.2, .03, 0], [-.1, 0, .2]])
            center = np.average(centers, axis=0, weights=masses)
            np.testing.assert_allclose(model.body("fixture").ipos, center)
            own = [np.eye(3) * (2 * 0.1**2 * 2 / 3), np.diag([.003, .002, .004]), np.eye(3) * .001]
            expected = sum(own)
            for mass, delta in zip(masses, centers - center):
                expected += mass * ((delta @ delta) * np.eye(3) - np.outer(delta, delta))
            axes = np.empty(9)
            mujoco.mju_quat2Mat(axes, model.body("fixture").iquat)
            axes = axes.reshape(3, 3)
            actual = axes @ np.diag(model.body("fixture").inertia) @ axes.T
            np.testing.assert_allclose(actual, expected, atol=1e-10)

    def test_add_on_preserves_stock_and_duplicate_application_is_rejected(self):
        scene = ET.fromstring(SCENE)
        selected = config(("payload", self.payload.component_id))
        apply_component_configuration(scene, self.definition, (self.payload,), selected)
        compiled = mujoco.MjModel.from_xml_string(ET.tostring(scene, encoding="unicode"))
        self.assertAlmostEqual(compiled.body("fixture").mass.item(), 2.75)
        with self.assertRaisesRegex(ValueError, "already present"):
            apply_component_configuration(scene, self.definition, (self.payload,), selected)

    def test_rejects_bad_fit_and_preserves_scene_if_validation_fails(self):
        for part, message in (
            (replace(self.payload, category="replacement"), "requires category add_on"),
            (replace(self.payload, mass_properties=None), "inertia are required"),
            (replace(self.payload, compatibility=()), "unknown compatibility"),
            (replace(self.payload, compatibility=(replace(self.payload.compatibility[0], status="incompatible"),)),
             "incompatible compatibility"),
            (replace(self.payload, compatibility=(replace(self.payload.compatibility[0], mounting=None),)), "interface"),
        ):
            with self.subTest(message=message):
                scene = ET.fromstring(SCENE)
                before = ET.tostring(scene)
                with self.assertRaisesRegex(ValueError, message):
                    apply_component_configuration(scene, self.definition, (self.pack, part), self.both)
                self.assertEqual(ET.tostring(scene), before)

    def test_rejects_duplicate_occupancy_essential_removal_and_bad_inertia(self):
        with self.assertRaisesRegex(ValueError, "already occupied"):
            config(("pack", self.pack.component_id), ("pack", self.pack.component_id))
        with self.assertRaisesRegex(ValueError, "component_id"):
            config(("pack", None))
        with self.assertRaisesRegex(ValueError, "unsupported fields"):
            ComponentConfiguration.from_data({
                "schema_version": 1, "robot_id": TELLO, "installations": [],
                "remove": ["pack"],
            })
        with self.assertRaisesRegex(ValueError, "triangle inequalities"):
            component("bad-part", "payload", "add_on", 1, [0, 0, 0], [1, 1, 3], "test-payload")

    def test_saved_configurations_and_stock_reset_are_independent(self):
        with tempfile.TemporaryDirectory() as temp:
            path_a, path_b = Path(temp) / "flight-a.json", Path(temp) / "flight-b.json"
            self.both.save(path_a)
            second = config(("payload", self.payload.component_id))
            second.save(path_b)
            loaded = ComponentConfiguration.load(path_a)
            self.assertEqual(loaded, self.both)
            loaded.reset_to_stock().save(path_a)
            self.assertEqual(ComponentConfiguration.load(path_a), config())
            self.assertEqual(ComponentConfiguration.load(path_b), second)
            self.assertEqual(loaded, self.both)

    def test_stock_tello_is_identical_and_unmeasured_installs_are_rejected(self):
        kwargs = dict(robot_model_id=TELLO, preview_only=True, render=False)
        with closing(Simulation(**kwargs)) as original, closing(
            Simulation(component_configuration=self.both.reset_to_stock(), **kwargs)
        ) as stock:
            self.assertAlmostEqual(stock.model.body("tello").mass.item(), .08)
            for field in ("body_mass", "body_ipos", "body_inertia", "body_iquat"):
                np.testing.assert_array_equal(getattr(stock.model, field), getattr(original.model, field))
        with self.assertRaisesRegex(ValueError, "mounting transform is unknown"):
            Simulation(component_configuration=config(("propeller-fl", "ryze-tello-3044p-propellers")), **kwargs)
        with self.assertRaisesRegex(ValueError, "matching Tello"):
            Simulation(component_configuration=ComponentConfiguration("wrong-model"), **kwargs)
