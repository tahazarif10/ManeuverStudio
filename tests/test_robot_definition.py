"""Validate the quadrotor manifest and its bindings to compiled MJCF."""

import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
import xml.etree.ElementTree as ET

import mujoco

from simulation.model.mjcf import load_scene_tree
from main import SCENE
from simulation.model.robot_definition import QUADROTOR_MANIFEST, RobotDefinition


class RobotDefinitionTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.model = mujoco.MjModel.from_xml_path(str(SCENE))

    def load_variant(self, **changes):
        data = json.loads(QUADROTOR_MANIFEST.read_text(encoding="utf-8"))
        data.update(changes)
        with TemporaryDirectory() as directory:
            path = Path(directory) / "robot.json"
            path.write_text(json.dumps(data), encoding="utf-8")
            return RobotDefinition.load(path)

    def test_quadrotor_manifest_resolves_current_model(self):
        definition = RobotDefinition.load()
        bindings = definition.resolve(self.model)
        self.assertEqual((definition.robot_id, definition.schema_version), ("quadrotor", 1))
        self.assertEqual(bindings.root_body_id, self.model.body("drone").id)
        self.assertEqual(bindings.downward_camera_id, self.model.camera("downward").id)
        self.assertEqual(bindings.forward_camera_id, self.model.camera("forward").id)
        self.assertEqual(bindings.rotor_actuator_ids, (0, 1, 2, 3))
        self.assertEqual(bindings.landing_contact_ids,
                         {self.model.geom(f"leg_{corner}").id for corner in ("fl", "fr", "rr", "rl")})

    def test_invalid_manifest_fields_are_rejected(self):
        for field, value in (
            ("schema_version", 3),
            ("schema_version", True),
            ("robot_id", ""),
            ("root_body", []),
            ("cameras", {"downward": "downward"}),
            ("rotor_actuator_sites", ["rotor_fl"] * 4),
            ("landing_contact_geometries", ["leg_fl"]),
        ):
            with self.subTest(field=field, value=value):
                with self.assertRaisesRegex(ValueError, field):
                    self.load_variant(**{field: value})

    def test_missing_or_unrelated_model_references_are_rejected(self):
        for changes, message in (
            ({"root_body": "absent"}, "missing body"),
            ({"cameras": {"downward": "absent", "forward": "forward"}}, "missing camera"),
            ({"cameras": {"downward": "overview", "forward": "forward"}}, "must be attached"),
            ({"rotor_actuator_sites": ["absent", "rotor_fr", "rotor_rr", "rotor_rl"]}, "missing site"),
            ({"landing_contact_geometries": ["absent", "leg_fr", "leg_rr", "leg_rl"]}, "missing geom"),
            ({"landing_contact_geometries": ["landing_pad", "leg_fr", "leg_rr", "leg_rl"]}, "must be attached"),
        ):
            with self.subTest(changes=changes):
                definition = self.load_variant(**changes)
                with self.assertRaisesRegex(ValueError, message):
                    definition.resolve(self.model)

    def test_rotor_bindings_follow_sites_when_actuators_are_reordered(self):
        scene = load_scene_tree(SCENE)
        actuators = scene.find("actuator")
        actuators[:] = reversed(list(actuators))
        model = mujoco.MjModel.from_xml_string(ET.tostring(scene, encoding="unicode"))
        self.assertEqual(RobotDefinition.load().resolve(model).rotor_actuator_ids, (3, 2, 1, 0))

    def test_missing_and_ambiguous_rotor_actuators_are_rejected(self):
        for count in (0, 2):
            scene = load_scene_tree(SCENE)
            actuators = scene.find("actuator")
            rotor = actuators.find("motor[@site='rotor_fl']")
            if count == 0:
                actuators.remove(rotor)
            else:
                ET.SubElement(actuators, rotor.tag, rotor.attrib)
            model = mujoco.MjModel.from_xml_string(ET.tostring(scene, encoding="unicode"))
            with self.subTest(count=count):
                with self.assertRaisesRegex(ValueError, f"rotor_fl.*found {count}"):
                    RobotDefinition.load().resolve(model)

    def test_legacy_scene_can_omit_forward_camera(self):
        scene = load_scene_tree(SCENE)
        body = scene.find("worldbody/body[@name='drone']")
        body.remove(body.find("camera[@name='forward']"))
        model = mujoco.MjModel.from_xml_string(ET.tostring(scene, encoding="unicode"))
        definition = RobotDefinition.load()
        with self.assertRaisesRegex(ValueError, "missing camera 'forward'"):
            definition.resolve(model)
        self.assertEqual(definition.resolve(model, allow_missing_forward=True).forward_camera_id, -1)
