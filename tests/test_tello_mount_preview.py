"""Focused tests for editor-only Tello mount interference and visuals."""

from contextlib import closing
import unittest

from simulation.engine import Simulation
from simulation.model.course import build_scene
from simulation.model.robot_definition import RobotDefinition
from simulation.model.robot_registry import get_robot_model
from simulation.model.sensor_mounting import CAMERA_ID, TOF_ID, PROFILES
from simulation.model.tello_mount_preview import add_preview_parts, check_placement, experimental_anchors, module_visual
from tests.test_tello_configuration_modes import TELLO, configuration, experiment


class RobotMountPreviewTests(unittest.TestCase):
    def setUp(self):
        self.robot = get_robot_model(TELLO)
        self.root = RobotDefinition.load(self.robot.manifest_path).root_body
        self.xml = build_scene(self.robot.scene_path, [], editable=True, world_preset="empty")

    def test_probe_rejects_body_overlap_and_restores_state(self):
        stock = configuration(mode="creative")
        with closing(Simulation(scene_xml=add_preview_parts(self.xml, self.root, stock),
                                 robot_model_id=TELLO, preview_only=True, render=False,
                                 component_configuration=stock)) as sim:
            self.assertAlmostEqual(sim.robot_properties["total_mass_kg"], .08)
            inside = {**experiment(), "position_m": [0, 0, 0]}
            with self.assertRaisesRegex(ValueError, "intersects"):
                check_placement(sim, inside)
            floating = {**experiment(), "position_m": [0, -.047, .035]}
            with self.assertRaisesRegex(ValueError, "disconnected"):
                check_placement(sim, floating)
            rotor = {**experiment(), "position_m": [.04125, .044, .017]}
            with self.assertRaisesRegex(ValueError, "rotor swept volume"):
                check_placement(sim, rotor)
            tentative = []
            for index, (anchor, module_id) in enumerate(zip(experimental_anchors(sim), (TOF_ID, CAMERA_ID, TOF_ID), strict=True)):
                x, y, z = anchor["surface_m"]
                profile = PROFILES[module_id]
                yaw = 2 ** -.5
                mounted = {**experiment(), "module_id": module_id, "sensor_id": f"module-{index}",
                           "position_m": [x, y, z + profile.dimensions_m[2] / 2],
                           "orientation_wxyz": [yaw, 0, 0, yaw] if module_id == TOF_ID else [1, 0, 0, 0]}
                check_placement(sim, mounted)
                tentative.append(mounted)
                self.assertGreater(len(module_visual(profile)), 2)
        assembled = configuration(mode="creative", experimental_attachments=tentative)
        with closing(Simulation(scene_xml=add_preview_parts(self.xml, self.root, assembled),
                                 robot_model_id=TELLO, preview_only=True, render=False,
                                 component_configuration=assembled)) as sim:
            for mounted in tentative:
                check_placement(sim, mounted)
            self.assertAlmostEqual(sim.robot_properties["total_mass_kg"], .085)

    def test_nose_presets_use_rotated_clearance_and_attach_to_shell(self):
        stock = configuration(mode="creative")
        with closing(Simulation(scene_xml=add_preview_parts(self.xml, self.root, stock),
                                 robot_model_id=TELLO, preview_only=True, render=False,
                                 component_configuration=stock)) as sim:
            shell = sim.model.geom("airframe")
            nose = shell.pos[0] + shell.size[0]
            s = 2 ** -.5
            for module_id, orientation in ((CAMERA_ID, [.5, -.5, .5, -.5]), (TOF_ID, [s, 0, s, 0])):
                depth = PROFILES[module_id].dimensions_m[2]
                mount = {**experiment(), "module_id": module_id, "sensor_id": "nose",
                         "position_m": [float(nose + depth / 2), *shell.pos[1:].tolist()],
                         "orientation_wxyz": orientation}
                check_placement(sim, mount)
                mount["position_m"][0] += .003
                with self.assertRaisesRegex(ValueError, "disconnected"):
                    check_placement(sim, mount)

    def test_visual_pieces_preserve_mass_and_reject_duplicate_position(self):
        mount = {**experiment(), "position_m": [.04, .065, .04],
                 "module_id": "raspberry-pi-camera-3", "sensor_id": "camera-test"}
        config = configuration(mode="creative", experimental_attachments=[mount])
        kwargs = dict(robot_model_id=TELLO, preview_only=True, render=False, component_configuration=config)
        with closing(Simulation(scene_xml=self.xml, **kwargs)) as physics, closing(Simulation(
            scene_xml=add_preview_parts(self.xml, self.root, config), **kwargs)) as preview:
            self.assertAlmostEqual(preview.robot_properties["total_mass_kg"], physics.robot_properties["total_mass_kg"])
            self.assertEqual(preview.robot_properties["principal_inertia_kg_m2"],
                             physics.robot_properties["principal_inertia_kg_m2"])
            duplicate = {**experiment(), "position_m": mount["position_m"]}
            with self.assertRaisesRegex(ValueError, "mounted sensor"):
                check_placement(preview, duplicate)
