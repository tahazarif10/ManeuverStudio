"""Gate frame colors in the compiled model and real onboard camera."""

import unittest

import mujoco
import numpy as np

from simulation.model.course import build_scene, validate_course
from main import SCENE, Simulation


class GateColorTests(unittest.TestCase):
    def test_frame_color_is_only_a_hex_rgb_value_on_gates(self):
        gate = {"kind": "gate", "x": 3, "y": 0, "z": 1.65}
        for value in ("red", "#123", "#12345678", "#gg0055", 0, None):
            with self.subTest(value=value), self.assertRaisesRegex(ValueError, "#RRGGBB"):
                validate_course([{**gate, "frame_color": value}])
        with self.assertRaisesRegex(ValueError, "#RRGGBB"):
            validate_course([{**gate, "kind": "obstacle", "frame_color": "#AA0000"}])

    def test_onboard_pixels_change_for_only_the_custom_gate_material(self):
        gate = {"kind": "gate", "x": 3, "y": 1.05, "z": 1.65}
        neighbor = {**gate, "y": -1.05}

        def capture(course):
            scene = build_scene(SCENE, validate_course(course))
            sim = Simulation(scene_xml=scene)
            try:
                sim.data.qpos[2] = 1.65
                mujoco.mj_forward(sim.model, sim.data)
                return sim.frame(sim.forward_camera_id).astype(np.int16), sim.model
            finally:
                sim.close()

        baseline, original = capture([gate, neighbor])
        colored, custom = capture([{**gate, "frame_color": "#FF0000"}, neighbor])
        np.testing.assert_array_equal(custom.geom_size, original.geom_size)
        np.testing.assert_array_equal(custom.geom_pos, original.geom_pos)
        np.testing.assert_array_equal(custom.geom_contype, original.geom_contype)
        np.testing.assert_array_equal(custom.geom_conaffinity, original.geom_conaffinity)
        np.testing.assert_array_equal(custom.mat_rgba[custom.mat("gate_frame").id],
                                      original.mat_rgba[original.mat("gate_frame").id])
        for name in ("course_1_side_1", "course_1_bar_1"):
            self.assertEqual(custom.geom_matid[custom.geom(name).id], custom.mat("course_1_frame").id)
        self.assertEqual(custom.geom_matid[custom.geom("course_2_bar_1").id], custom.mat("gate_frame").id)

        blue, green, red = np.moveaxis(baseline, -1, 0)
        original_cyan = (blue > red + 25) & (green > red + 25)
        blue, green, red = np.moveaxis(colored, -1, 0)
        custom_red = (red > blue + 40) & (red > green + 40)
        # Require real cyan frame pixels to become red, while cyan pixels on
        # the adjacent gate remain byte-for-byte identical in the sensor image.
        center = baseline.shape[1] // 2
        self.assertGreater(np.count_nonzero((original_cyan & custom_red)[:, :center]), 50)
        neighbor_cyan = original_cyan[:, center:]
        self.assertGreater(np.count_nonzero(neighbor_cyan), 50)
        np.testing.assert_array_equal(colored[:, center:][neighbor_cyan], baseline[:, center:][neighbor_cyan])
