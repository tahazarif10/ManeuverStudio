"""Laboratory initial poses are body origins, in metres and degrees."""
import math
import unittest

import numpy as np

from simulation.control.tello_flight import TelloFlight
from simulation.scene_composition import compose_scene
from simulation.model.robot_registry import get_robot_model
from simulation.model.tello_world import validate_resting_pose


class TelloWorldPoseTests(unittest.TestCase):
    def scene(self, z):
        return compose_scene(get_robot_model("ryze_tello"), [],
                             world_preset="tello_laboratory", robot_pose=(-1.3, -.4, z, 70))

    def test_floor_pose_and_optical_axis(self):
        with TelloFlight.open(scene_xml=self.scene(.02)) as flight:
            validate_resting_pose(flight.sim)
            np.testing.assert_allclose(flight.position, [-1.3, -.4, .02], atol=1e-8)
            self.assertAlmostEqual(math.degrees(flight.yaw), 70)
            camera = flight.sim.forward_camera_id
            axis = -flight.sim.data.cam_xmat[camera].reshape(3, 3)[:, 2]
            self.assertAlmostEqual(math.degrees(math.atan2(axis[1], axis[0])), 70)

    def test_rejects_unsupported_and_intersecting_poses(self):
        for z in (.018, .028):
            with self.subTest(z=z), TelloFlight.open(scene_xml=self.scene(z)) as flight:
                groups = flight.sim.model.geom_group.copy()
                with self.assertRaisesRegex(ValueError, "Initial pose"):
                    validate_resting_pose(flight.sim)
                np.testing.assert_array_equal(flight.sim.model.geom_group, groups)
