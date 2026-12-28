"""Tello Robot workspace data contracts."""

from contextlib import closing
import unittest

from simulation.engine import Simulation
from simulation.model.component_mounting import ComponentConfiguration
from simulation.model.component_preview import tello_component_preview
from simulation.model.course import build_scene
from simulation.model.robot_registry import get_robot_model


TELLO = "ryze_tello"


class TelloRobotComponentPreviewTests(unittest.TestCase):
    def test_preview_catalog_reports_physics_and_blocks_uncalibrated_slots(self):
        robot = get_robot_model(TELLO)
        xml = build_scene(robot.scene_path, [], editable=True, world_preset="empty")
        config = ComponentConfiguration(TELLO)
        with closing(Simulation(robot_model_id=TELLO, scene_xml=xml, preview_only=True, render=False)) as sim:
            packet = tello_component_preview(sim, xml, config)
        self.assertAlmostEqual(packet["mass_kg"], 0.08)
        self.assertEqual(len(packet["center_m"]), 3)
        self.assertTrue(all(moment > 0 for moment in packet["inertia"]))
        self.assertEqual(len(packet["catalog"]), 7)
        self.assertEqual(len(packet["slots"]), 9)
        for slot in packet["slots"]:
            self.assertFalse(slot["calibrated"])
            self.assertTrue(all(candidate["reason"] for candidate in slot["candidates"]))
        self.assertEqual(packet["configuration"], config.to_data())

    def test_preview_marks_compiled_points_without_inventing_sensor_poses(self):
        robot = get_robot_model(TELLO)
        xml = build_scene(robot.scene_path, [], editable=True, world_preset="empty")
        with closing(Simulation(robot_model_id=TELLO, scene_xml=xml, preview_only=True, render=False)) as sim:
            packet = tello_component_preview(sim, xml, ComponentConfiguration(TELLO))
            points = packet["anchors"]
            self.assertEqual(points["ryze-tello-forward-camera"], sim.data.cam_xpos[sim.forward_camera_id].tolist())
            self.assertEqual(points["ryze-tello-flight-battery"], points["battery-bay"])
            self.assertIn("ryze-tello-downward-tof", points)
            self.assertNotIn("ryze-tello-imu", points)
            self.assertNotIn("propeller-guard-fl", points)
