"""Ordering and ownership checks for the live MuJoCo integration boundary."""

from contextlib import closing
import unittest
from unittest.mock import Mock, patch

import mujoco
import numpy as np

from simulation.engine import Simulation, apply_recorded_steps
from simulation.recordings.flight_log import restore_state, save_state


class PhysicsBackendTests(unittest.TestCase):
    def test_reset_preserves_live_model_and_data(self):
        with closing(Simulation(render=False)) as sim:
            model, data = sim.model, sim.data
            initial = save_state(sim)
            sim.step()
            self.assertGreater(data.time, 0)
            sim.physics.reset()
            self.assertIs(sim.physics.model, model)
            self.assertIs(sim.physics.data, data)
            np.testing.assert_array_equal(save_state(sim), initial)

    def test_forward_step_and_restore_order(self):
        calls = Mock()
        for name in ("mj_forward", "mj_step", "mj_setState"):
            real = getattr(mujoco, name)
            calls.attach_mock(self.enterContext(patch.object(mujoco, name, wraps=real)), name)

        def check(*expected):
            self.assertEqual([call[0] for call in calls.mock_calls], list(expected))
            calls.reset_mock()

        with closing(Simulation(render=False, imu_rate_hz=100)) as sim:
            check("mj_forward")
            initial = save_state(sim)
            commands = []
            sim.step(commands)
            check("mj_step")
            restore_state(sim, initial)
            check("mj_setState", "mj_forward", "mj_setState")
            apply_recorded_steps(sim, {"physics_steps": commands})
            check("mj_step")

        controller = Mock()
        controller.rotor_commands.return_value = [0.0] * 4
        for rate in (None, 100):
            with closing(Simulation(render=False, low_level_control=True, mission=controller,
                                    imu_rate_hz=rate)) as sim:
                check("mj_forward")
                sim.step()
                if rate is None:
                    check("mj_step")
                else:
                    check("mj_forward", "mj_step")
