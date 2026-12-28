"""Exercise model selection and compatibility without shipping a second robot."""

from contextlib import closing
from dataclasses import replace
import json
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
from xml.etree import ElementTree as ET

from simulation.engine import Simulation, observe
from simulation.model.mjcf import load_scene_tree
from simulation.model.robot_registry import get_robot_model
from simulation.recordings.flight_log import FlightLog, read_frame, read_session


ROOT = Path(__file__).resolve().parents[1]
WORKER = ROOT / "studio_worker.py"


class RobotRegistryTests(unittest.TestCase):
    def scratch(self):
        return Path(self.enterContext(TemporaryDirectory()))

    def run_worker(self, *args):
        return subprocess.run([sys.executable, "-B", str(WORKER), *map(str, args)],
                              input="", capture_output=True, text=True, timeout=30)

    def test_quadcopter_remains_the_default_with_unchanged_capabilities(self):
        models = json.loads((ROOT / "robots/registry.json").read_text(encoding="utf-8"))["models"]
        self.assertEqual([model["model_id"] for model in models], ["quadrotor", "ryze_tello"])
        quad = get_robot_model()
        self.assertIs(quad, get_robot_model("quadrotor"))
        self.assertEqual(quad.manifest_path, ROOT / "robots/quadrotor/robot.json")
        self.assertEqual(quad.scene_path, ROOT / "scene.xml")
        self.assertEqual(set(quad.camera_roles), {"downward", "forward"})
        self.assertEqual(quad.sensors, {"imu", "downward_range"})
        self.assertEqual(quad.controller_interfaces,
                         {"python_mission", "python_direct_rotor", "native_sil1", "native_sil2"})

    def test_unsupported_selection_is_rejected_before_loading_a_mission(self):
        scratch = self.scratch()
        mission = scratch / "controller.py"
        mission.write_text("raise AssertionError('mission was imported')\n", encoding="utf-8")
        result = self.run_worker("--robot-model", "unknown", "--mission", mission, "--record", scratch / "flight")
        self.assertEqual(result.returncode, 2)
        self.assertIn("Unsupported robot model ID: 'unknown'", result.stderr)
        self.assertNotIn("mission was imported", result.stderr)
        self.assertFalse((scratch / "flight").exists())

    def test_preview_reports_the_selected_model_and_camera_roles(self):
        result = self.run_worker("--edit-course", "--robot-preview", "--robot-model", "quadrotor")
        self.assertEqual(result.returncode, 0, result.stderr)
        preview = json.loads(result.stdout.splitlines()[0])["robot_preview"]
        self.assertEqual(preview["model_id"], "quadrotor")
        self.assertEqual(preview["motor_count"], 4)
        self.assertEqual(set(preview["cameras"]), {"downward", "forward"})
        self.assertGreater(preview["wheelbase_m"], 0)

    def test_legacy_recording_defaults_to_quadcopter(self):
        scratch = self.scratch()
        (scratch / "session.json").write_text('{"version": 1}', encoding="utf-8")
        self.assertEqual(read_session(scratch)["robot_model_id"], "quadrotor")

    def test_variable_rotor_count_and_missing_downward_camera_round_trip(self):
        quad = get_robot_model()
        scratch = self.scratch()
        manifest = scratch / "robot.json"
        manifest.write_text(json.dumps({
            "schema_version": 2, "robot_id": "test-rig", "root_body": "drone",
            "cameras": {"inspection": "forward"}, "rotor_actuator_sites": ["rotor_fl", "rotor_fr"],
            "landing_contact_geometries": ["leg_fl"],
        }), encoding="utf-8")
        rig = replace(quad, model_id="test-rig", manifest_path=manifest, camera_roles=("inspection",),
                      sensors=frozenset(), controller_interfaces=frozenset({"python_direct_rotor"}))
        scene = load_scene_tree(quad.scene_path)
        motors = scene.find("actuator")
        motors[:] = list(motors)[:2]
        scene_xml = ET.tostring(scene, encoding="unicode")

        class Controller:
            def __init__(self):
                self.commands = iter(([1, 2], [1, 2, 3, 4]))

            def rotor_commands(self, _):
                return next(self.commands)

        with patch("simulation.engine.get_robot_model", return_value=rig) as lookup:
            for options, message in (
                ({"low_level_control": False}, "controller interface"),
                ({"imu_rate_hz": 100, "low_level_control": True}, "sensor"),
            ):
                with self.assertRaisesRegex(ValueError, message):
                    Simulation(robot_model_id=rig.model_id, scene_xml=scene_xml, **options)
            with self.assertRaisesRegex(ValueError, "camera"):
                rig.require(cameras=("downward",))
            sim = Simulation(robot_model_id=rig.model_id, scene_xml=scene_xml,
                             mission=Controller(), low_level_control=True)
            lookup.assert_called_with("test-rig")

        path = scratch / "recording"
        with closing(sim), closing(FlightLog(path, sim, quad.scene_path)) as log:
            self.assertEqual(observe(sim), (None, None))
            self.assertEqual(len(sim.robot_bindings.landing_contact_ids), 1)
            self.assertEqual(set(sim.robot_properties["camera_vertical_fov_deg"]), {"inspection"})
            self.assertGreater(sim.frame("inspection").size, 0)
            commands = []
            sim.step(commands)
            sim.step(commands)
            self.assertEqual([step["rotor_ctrl"] for step in commands], [[1, 2], [0, 0]])
            row = log.record(sim, None, None, commands)
        self.assertEqual(read_session(path)["robot_model_id"], "test-rig")
        self.assertIsNone(read_frame(path, row))
