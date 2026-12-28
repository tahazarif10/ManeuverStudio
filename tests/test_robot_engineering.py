"""Engineering readout and physical mass override regressions."""

from contextlib import closing
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

import mujoco
import numpy as np

from simulation.model.course import build_scene
from simulation.recordings.flight_log import FlightLog, read_rows, read_session, restore_state, save_state
from main import SCENE, Simulation, apply_recorded_steps


class RobotEngineeringTests(unittest.TestCase):
    def simulation(self, **kwargs):
        with patch("main.mujoco.Renderer", autospec=True):
            sim = Simulation(**kwargs)
        self.addCleanup(sim.close)
        return sim

    def test_default_properties_match_unmodified_compiled_scene(self):
        sim = self.simulation()
        original = mujoco.MjModel.from_xml_path(str(SCENE))
        properties = sim.robot_properties
        self.assertEqual(properties["total_mass_kg"], original.body_subtreemass[sim.drone_id])
        np.testing.assert_array_equal(properties["center_of_mass_body_m"], original.body_ipos[sim.drone_id])
        np.testing.assert_array_equal(properties["principal_inertia_kg_m2"], original.body_inertia[sim.drone_id])
        np.testing.assert_array_equal(properties["principal_axes_in_body_quat_wxyz"], original.body_iquat[sim.drone_id])
        for rotor, actuator in zip(properties["rotors"], sim.robot_bindings.rotor_actuator_ids, strict=True):
            site = original.actuator_trnid[actuator, 0]
            self.assertEqual(rotor["site"], original.site(int(site)).name)
            np.testing.assert_array_equal(rotor["position_body_m"], original.site_pos[site])
            np.testing.assert_array_equal(rotor["actuator_control_range_mj_units"], original.actuator_ctrlrange[actuator])
        self.assertEqual(properties["camera_vertical_fov_deg"], {
            "downward": original.cam_fovy[sim.downward_camera_id],
            "forward": original.cam_fovy[sim.forward_camera_id],
        })

    def test_override_scales_compiled_mass_and_inertia_and_replays(self):
        fixture = SCENE.parent / "projects" / "vision-gates.maneuver.json"
        course = json.loads(fixture.read_text(encoding="utf-8-sig"))["course"]
        scene_xml = build_scene(SCENE, course)
        baseline = self.simulation(scene_xml=scene_xml)
        root = baseline.drone_id
        target = 1.25
        effective = self.simulation(scene_xml=scene_xml, total_mass_kg=target)
        scale = target / baseline.model.body_mass[root]

        self.assertAlmostEqual(effective.model.body_mass[root], target)
        self.assertAlmostEqual(effective.robot_properties["total_mass_kg"], target)
        self.assertAlmostEqual(effective.flight_control.mass, target)
        np.testing.assert_allclose(effective.model.body_inertia[root], baseline.model.body_inertia[root] * scale)
        np.testing.assert_allclose(effective.flight_control.inertia, baseline.flight_control.inertia * scale)
        np.testing.assert_allclose(effective.model.body_ipos[root], baseline.model.body_ipos[root], atol=1e-14)
        np.testing.assert_allclose(effective.model.body_iquat[root], baseline.model.body_iquat[root], atol=1e-14)
        np.testing.assert_array_equal(effective.model.actuator_gear, baseline.model.actuator_gear)

        with TemporaryDirectory(prefix="robot-mass-") as folder:
            recording = Path(folder) / "recording"
            with closing(FlightLog(recording, effective, SCENE)) as log:
                commands = []
                effective.step(commands)
                log.record(effective, np.zeros((8, 8, 3), dtype=np.uint8), None, commands)
            replay = self.simulation(scene=recording / "scene.xml")
            self.assertEqual(replay.robot_properties, effective.robot_properties)
            restore_state(replay, read_session(recording)["initial_state"])
            row, = read_rows(recording)
            apply_recorded_steps(replay, row)
            np.testing.assert_allclose(save_state(replay), save_state(effective), rtol=0, atol=1e-12)

    def test_rejects_nonpositive_and_nonfinite_overrides_before_compilation(self):
        with patch("main.mujoco.MjModel", autospec=True) as model:
            for value in (0, -1, float("nan"), float("inf"), float("-inf"), True, "invalid"):
                with self.subTest(value=value):
                    with self.assertRaisesRegex(ValueError, "finite and positive"):
                        Simulation(total_mass_kg=value)
        model.from_xml_path.assert_not_called()
        model.from_xml_string.assert_not_called()
