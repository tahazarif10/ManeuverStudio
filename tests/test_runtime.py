"""A live session has one advancement path, including callbacks and replay."""

from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
import unittest
from unittest.mock import patch

from simulation.engine import RotorSamples, Simulation, apply_recorded_steps
from simulation.runtime import SimulationRuntime
from simulation.tello_sdk import TelloFlight, TelloSdk, command_socket


class RuntimeTests(unittest.TestCase):
    def test_session_rejects_second_owner_and_backend_bypass(self):
        with closing(Simulation(render=False)) as sim:
            with self.assertRaises(RuntimeError):
                SimulationRuntime(sim)
            with self.assertRaises(RuntimeError):
                sim.physics.step()
            self.assertEqual(sim.data.time, 0)
            sim.step()
            self.assertEqual(sim.data.time, sim.model.opt.timestep)

    def test_nested_and_concurrent_steps_do_not_advance_or_append(self):
        with closing(Simulation(render=False, imu_rate_hz=100)) as sim, ThreadPoolExecutor(1) as pool:
            commands = []
            dt = sim.model.opt.timestep

            def before_step(_):
                with self.assertRaises(RuntimeError):
                    sim.step(commands)
                with self.assertRaises(RuntimeError):
                    pool.submit(sim.advance_physics, commands).result(timeout=2)
                self.assertEqual(sim.data.time, 0)
                self.assertEqual(commands, [])

            def after_step(_):
                with self.assertRaises(RuntimeError):
                    apply_recorded_steps(sim, {"physics_steps": commands})
                self.assertEqual(sim.data.time, dt)

            with patch.object(sim.mission, "advance", side_effect=before_step) as before, \
                    patch.object(sim.mission, "on_sensor_sample", side_effect=after_step, create=True) as after:
                sim.step(commands)
                before.assert_called_once()
                after.assert_called()
            self.assertEqual(len(commands), 1)
            self.assertEqual(sim.data.time, dt)

    def test_failed_controller_releases_only_its_session(self):
        with closing(Simulation(render=False)) as first, closing(Simulation(render=False)) as second:
            def fail(_):
                second.step()
                raise ValueError("controller failure")

            with patch.object(first.mission, "advance", side_effect=fail):
                with self.assertRaisesRegex(ValueError, "controller failure"):
                    first.step()
            self.assertEqual(first.data.time, 0)
            self.assertEqual(second.data.time, second.model.opt.timestep)
            first.step()
            self.assertEqual(first.data.time, first.model.opt.timestep)

    def test_replay_advances_once_per_record_without_controller(self):
        with closing(Simulation(render=False)) as sim:
            row = {"physics_steps": [{"rotor_ctrl": [0.0] * 4, "body_wrench": [1.0] * 6}] * 3}
            with patch.object(sim.mission, "advance", side_effect=AssertionError):
                apply_recorded_steps(sim, row)
            self.assertEqual(sim.data.time, 3 * sim.model.opt.timestep)
            self.assertEqual(sim.data.xfrc_applied[sim.drone_id].tolist(), [1.0] * 6)

    def test_sdk_batch_advances_four_times(self):
        for factory in (list, RotorSamples):
            with self.subTest(factory=factory), command_socket(0, 8890) as udp, TelloFlight.open() as flight:
                worker = TelloSdk(udp, flight, video_enabled=False)
                batches = []
                self.assertTrue(worker.serve(lambda: bool(batches), batches.append, batch_factory=factory))
                self.assertEqual(len(batches), 1)
                self.assertEqual(len(batches[0]), 4)
                self.assertEqual(flight.time, 4 * flight.sim.model.opt.timestep)
