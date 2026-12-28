"""Measure the optional ideal IMU against real MuJoCo physics."""

from dataclasses import FrozenInstanceError, fields
import unittest
from unittest.mock import patch

import mujoco
import numpy as np

from main import Simulation
from simulation.control.virtual_sensors import ImuSample


class SensorReceiver:
    def __init__(self):
        self.samples = []

    def on_sensor_sample(self, sample):
        self.samples.append(sample)


class IdealImuTests(unittest.TestCase):
    def simulation(self, **kwargs):
        with patch("main.mujoco.Renderer", autospec=True):
            sim = Simulation(**kwargs)
        self.addCleanup(sim.close)
        return sim

    def set_airborne(self, sim, yaw_rate=0):
        sim.data.qpos[2] = 4
        sim.data.qvel[5] = yaw_rate
        mujoco.mj_forward(sim.model, sim.data)

    def test_stationary_measures_support_against_gravity(self):
        sim = self.simulation(imu_rate_hz=100)
        for _ in range(400):
            sim.advance_physics(None)
        sample = sim.imu_sample
        self.assertTrue(sample.valid)
        np.testing.assert_allclose(sample.acceleration_m_s2, [0, 0, 9.81], atol=1e-6)
        np.testing.assert_allclose(sample.angular_velocity_rad_s, [0, 0, 0], atol=1e-8)

    def test_free_fall_measures_zero_specific_acceleration(self):
        sim = self.simulation(imu_rate_hz=100)
        self.set_airborne(sim)
        sim.advance_physics(None)
        self.assertLess(sim.data.qvel[2], 0)
        np.testing.assert_allclose(sim.imu_sample.acceleration_m_s2, [0, 0, 0], atol=1e-9)
        np.testing.assert_allclose(sim.imu_sample.angular_velocity_rad_s, [0, 0, 0], atol=1e-9)

    def test_rotation_is_measured_along_body_axes(self):
        sim = self.simulation(imu_rate_hz=100)
        self.set_airborne(sim)
        half_angle = np.pi / 4
        sim.data.qpos[3:7] = [np.cos(half_angle), np.sin(half_angle), 0, 0]
        sim.data.qvel[3:6] = [0, 0, 2]
        mujoco.mj_forward(sim.model, sim.data)
        sim.advance_physics(None)
        np.testing.assert_allclose(sim.imu_sample.angular_velocity_rad_s, [0, 0, 2], atol=1e-9)

    def test_samples_use_simulation_ticks_and_are_deterministic(self):
        def flight():
            receiver = SensorReceiver()
            sim = self.simulation(imu_rate_hz=50, mission=receiver)
            self.set_airborne(sim, yaw_rate=1.5)
            for index in range(26):
                sim.data.ctrl[:] = [2 + 0.01 * index, 2, 2, 2]
                sim.advance_physics(None)
            self.assertIs(sim.imu_sample, receiver.samples[-1])
            return receiver.samples

        first = flight()
        self.assertEqual(first, flight())
        np.testing.assert_allclose([sample.time_s for sample in first],
                                   [0, .02, .04, .06, .08, .10, .12], rtol=0, atol=1e-12)
        self.assertTrue(all(sample.sample_rate_hz == 50 and sample.valid for sample in first))
        sample = first[0]
        self.assertEqual((sample.sensor_id, sample.schema_version), ("quadrotor.imu", 1))
        self.assertEqual({field.name for field in fields(ImuSample)}, {
            "sensor_id", "schema_version", "time_s", "sample_rate_hz", "valid", "frame",
            "acceleration_m_s2", "angular_velocity_rad_s",
        })
        with self.assertRaises(FrozenInstanceError):
            sample.valid = False

    def test_disabled_preserves_legacy_scene_and_does_not_emit_samples(self):
        receiver = SensorReceiver()
        sim = self.simulation(mission=receiver)
        sim.advance_physics(None)
        self.assertEqual(sim.model.nsensor, 0)
        self.assertIsNone(sim.imu_sample)
        self.assertEqual(receiver.samples, [])

    def test_rejects_invalid_and_off_tick_sample_rates(self):
        for rate in (0, -10, float("inf"), float("nan"), True, 60, 201):
            with self.subTest(rate=rate), self.assertRaisesRegex(ValueError, "finite positive|whole number"):
                self.simulation(imu_rate_hz=rate)
