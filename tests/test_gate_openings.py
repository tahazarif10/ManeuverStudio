"""Custom gate openings in compiled scenes and race scoring."""

import math
from types import SimpleNamespace
import unittest

import mujoco
import numpy as np

from simulation.model.course import build_scene, validate_course
from simulation.course_judge import CourseJudge
from main import SCENE


class GateOpeningTests(unittest.TestCase):
    def gate(self, **changes):
        return {
            "kind": "gate", "x": 2.0, "y": 0.3, "z": 1.3,
            "opening_width_m": 1.8, "opening_height_m": 0.8, **changes,
        }

    def simulation(self, gate, *, editable=False):
        objects = validate_course([gate])
        model = mujoco.MjModel.from_xml_string(build_scene(SCENE, objects, editable=editable))
        data = mujoco.MjData(model)
        mujoco.mj_forward(model, data)
        return SimpleNamespace(model=model, data=data, drone_id=model.body("drone").id)

    def test_opening_and_frame_thickness_match_in_live_and_editor_geometry(self):
        frame_half_thickness = 0.045
        for yaw in (0, 37):
            gate = self.gate(yaw_deg=yaw)
            center = np.array([gate["x"], gate["y"], gate["z"]])
            angle = math.radians(yaw)
            sideways = np.array([-math.sin(angle), math.cos(angle), 0])
            for editable in (False, True):
                with self.subTest(yaw=yaw, editable=editable):
                    sim = self.simulation(gate, editable=editable)
                    for sign in (-1, 1):
                        upright = sim.model.geom(f"course_1_side_{sign}")
                        rail = sim.model.geom(f"course_1_bar_{sign}")
                        np.testing.assert_allclose(upright.size, [0.045, 0.045, 0.49])
                        np.testing.assert_allclose(rail.size, [0.045, 0.9, 0.045])
                        np.testing.assert_allclose(
                            sim.data.geom_xpos[upright.id], center + sign * (0.9 + frame_half_thickness) * sideways,
                            atol=1e-12,
                        )
                        np.testing.assert_allclose(
                            sim.data.geom_xpos[rail.id], center + [0, 0, sign * (0.4 + frame_half_thickness)],
                            atol=1e-12,
                        )
                        np.testing.assert_allclose(sim.data.geom_xmat[rail.id].reshape(3, 3)[:, 1],
                                                   sideways, atol=1e-12)

    def test_crossing_uses_custom_opening_in_gate_local_coordinates(self):
        for yaw in (0, 37):
            gate = self.gate(yaw_deg=yaw)
            angle = math.radians(yaw)
            normal = np.array([math.cos(angle), math.sin(angle), 0])
            sideways = np.array([-math.sin(angle), math.cos(angle), 0])
            for lateral, height, expected in ((0.75, 0.35, 1), (0.95, 0, 0), (0, 0.45, 0), (0, -0.45, 0)):
                with self.subTest(yaw=yaw, lateral=lateral, height=height):
                    sim = self.simulation(gate)
                    crossing = np.array([gate["x"], gate["y"], gate["z"] + height]) + lateral * sideways
                    sim.data.qpos[:3] = crossing - 0.2 * normal
                    judge = CourseJudge(sim, [gate])
                    sim.data.qpos[:3] = crossing + 0.2 * normal
                    sim.data.time = sim.model.opt.timestep
                    mujoco.mj_forward(sim.model, sim.data)
                    judge.update(sim)
                    self.assertEqual(judge.passed, expected)
                    if expected:
                        self.assertAlmostEqual(judge.finish_s, sim.model.opt.timestep / 2)
                    else:
                        self.assertIsNone(judge.finish_s)

    def test_dimensions_and_ground_clearance_are_validated(self):
        for changes, message in (
            ({"opening_width_m": 0}, "finite positive"),
            ({"opening_width_m": True}, "finite positive"),
            ({"opening_height_m": -1}, "finite positive"),
            ({"opening_height_m": float("nan")}, "finite positive"),
            ({"opening_height_m": float("inf")}, "finite positive"),
            ({"kind": "obstacle"}, "finite positive"),
            ({"opening_height_m": 2, "z": 1.08}, "above the ground"),
        ):
            with self.subTest(changes=changes):
                with self.assertRaisesRegex(ValueError, message):
                    validate_course([self.gate(**changes)])
        validate_course([self.gate(opening_height_m=2, z=1.09)])
