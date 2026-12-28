"""Tello Creative camera mounting, calibration and scope."""

from contextlib import closing
import unittest

import mujoco
import numpy as np

from simulation.engine import Simulation
from simulation.model.sensor_mounting import CAMERA_ID
from simulation.model.tello_camera_module import camera_sensor, FX, FY, HEIGHT, WIDTH
from tests.test_tello_configuration_modes import TELLO, configuration, experiment


class CameraModuleTests(unittest.TestCase):
    def setUp(self):
        self.mount = {"module_id": CAMERA_ID, "sensor_id": "tag-camera", "sample_rate_hz": 5,
                      "position_m": [.04, .035, .03], "orientation_wxyz": [.5, -.5, .5, -.5]}

    def test_package_intrinsics_and_stock_camera(self):
        kwargs = dict(robot_model_id=TELLO, preview_only=True, render=False)
        with closing(Simulation(**kwargs)) as stock, closing(Simulation(**kwargs,
            component_configuration=configuration(
                mode="creative", experimental_attachments=[experiment(), self.mount]))) as sim:
            self.assertAlmostEqual(sim.robot_properties["total_mass_kg"], .0845)
            package = sim.model.geom("component_tag-camera")
            np.testing.assert_allclose(package.size * 2, [.025, .024, .0115])
            self.assertEqual(int(package.contype[0]), 1)
            index, info = camera_sensor(sim.model)
            self.assertEqual((info.sensor_id, info.kind, info.unit), ("tag-camera", "camera", "rgb8"))
            self.assertEqual(tuple(sim.model.cam_resolution[index]), (WIDTH, HEIGHT))
            np.testing.assert_allclose(sim.model.cam_intrinsic[index, :2] * 100000, (FX, FY), rtol=2e-6)
            np.testing.assert_allclose(sim.model.cam_pos[index], [.04575, .035, .03])
            rotation = np.empty(9)
            mujoco.mju_quat2Mat(rotation, sim.model.cam_quat[index])
            np.testing.assert_allclose(-rotation.reshape((3, 3))[:, 2], [1, 0, 0], atol=1e-10)
            stock_id = stock.model.camera("tello_forward").id
            assembled_id = sim.model.camera("tello_forward").id
            for field in ("cam_pos", "cam_quat", "cam_fovy", "cam_resolution", "cam_intrinsic"):
                np.testing.assert_array_equal(getattr(stock.model, field)[stock_id],
                                              getattr(sim.model, field)[assembled_id])

    def test_one_camera_and_creative_only(self):
        with self.assertRaisesRegex(ValueError, "require Creative"):
            configuration(experimental_attachments=[self.mount])
        with self.assertRaisesRegex(ValueError, "Only one"):
            configuration(mode="creative", experimental_attachments=[self.mount, {**self.mount, "sensor_id": "other"}])
        with self.assertRaisesRegex(ValueError, "sample_rate_hz"):
            configuration(mode="creative", experimental_attachments=[{**self.mount, "sample_rate_hz": 2}])
