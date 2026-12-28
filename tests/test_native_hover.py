"""Opt-in C++17 hover acceptance checks against real MuJoCo physics.

Set MANEUVER_NATIVE_HOVER_GXX to the installed GCC C++ compiler path.
"""

from contextlib import closing
import math
import os
from pathlib import Path
import subprocess
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

import mujoco
import numpy as np

from simulation.recordings.flight_log import FlightLog, read_rows
from main import SCENE, Simulation
from simulation.control.native_sil import NativeController
from tests.native_test_compiler import find_gxx


GXX = find_gxx("MANEUVER_NATIVE_HOVER_GXX")
SOURCE = SCENE.parent / "examples" / "native_sil_hover.cpp"


@unittest.skipUnless(GXX, "set MANEUVER_NATIVE_HOVER_GXX to run the native hover acceptance tests")
class NativeHoverTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        scratch = Path(cls.enterClassContext(TemporaryDirectory(prefix="native-hover-")))
        cls.scratch = scratch
        cls.executable = scratch / ("hover.exe" if os.name == "nt" else "hover")
        result = subprocess.run(
            [GXX, "-std=c++17", "-O2", "-Wall", "-Wextra", "-Wpedantic", "-static",
             str(SOURCE), "-o", str(cls.executable)],
            cwd=scratch, capture_output=True, text=True, timeout=45,
        )
        if result.returncode:
            raise RuntimeError(result.stderr)

    def flight(self, name, *, disturbed=False):
        recording = self.scratch / name
        history = []
        with NativeController(self.executable) as controller:
            with patch("main.mujoco.Renderer", autospec=True):
                sim = Simulation(mission=controller, low_level_control=True, downward_range=True,
                                 imu_rate_hz=100)
            with closing(sim):
                if disturbed:
                    q = np.empty(4)
                    mujoco.mju_euler2Quat(q, np.radians([4, -3, 0]), "xyz")
                    sim.data.qpos[3:7] = q
                    mujoco.mj_forward(sim.model, sim.data)
                dt = sim.model.opt.timestep
                frame = np.zeros((2, 2, 3), dtype=np.uint8)
                with closing(FlightLog(recording, sim, SCENE)) as log:
                    commands = []
                    for tick in range(round(5.2 / dt)):
                        if disturbed and tick == round(1.5 / dt):
                            # Apply an external angular impulse while airborne.
                            sim.data.qvel[3:5] += [1.15, -0.85]
                        sim.step(commands)
                        # Ground truth is read only here, outside the controller.
                        rotation = sim.data.xmat[sim.drone_id].reshape(3, 3)
                        roll = math.degrees(math.atan2(rotation[2, 1], rotation[2, 2]))
                        pitch = math.degrees(math.asin(np.clip(-rotation[2, 0], -1, 1)))
                        history.append((sim.range_sample.time_s, sim.range_sample.distance_m,
                                        roll, pitch, float(sim.data.xpos[sim.drone_id, 2])))
                        if len(commands) == 8:
                            log.record(sim, frame, None, commands)
                            commands = []
                    if commands:
                        log.record(sim, frame, None, commands)
            self.assertIsNone(controller.failure)

        steps = [command for row in read_rows(recording) for command in row["physics_steps"]]
        self.assertEqual(len(steps), len(history))
        self.assertTrue(any(max(step["rotor_ctrl"]) > 0 for step in steps))
        self.assertTrue(all(0 <= rotor <= 8 for step in steps for rotor in step["rotor_ctrl"]))
        for step in steps:
            sensors = step["sensor_inputs"]
            self.assertAlmostEqual(step["time_s"], sensors["time_s"])
            self.assertEqual(sensors["time_s"], sensors["downward_range"]["time_s"])
            self.assertLessEqual(sensors["imu"]["time_s"], sensors["time_s"])
        return history

    def assert_hover(self, history, name):
        window = [row for row in history if 3 <= row[0] <= 5]
        # A complete, consecutive 2 s interval at the 200 Hz physics cadence.
        np.testing.assert_allclose([row[0] for row in window], np.linspace(3, 5, 401),
                                   atol=1e-12, rtol=0)
        self.assertTrue(all(row[1] is not None for row in window))
        values = np.asarray(window)
        distance = values[:, 1]
        roll_max, pitch_max = np.max(np.abs(values[:, 2:4]), axis=0)
        self.assertTrue(np.all(np.abs(distance - 0.8) <= 0.10))
        self.assertLessEqual(max(roll_max, pitch_max), 5)
        self.assertGreater(window[0][4] - history[0][4], 0.2)
        print(f"{name} [3.00, 5.00] s: range {min(distance):.6f} to {max(distance):.6f} m, "
              f"max |roll| {roll_max:.4f}°, max |pitch| {pitch_max:.4f}°", flush=True)

    def test_takes_off_and_holds_a_two_second_hover(self):
        self.assert_hover(self.flight("level"), "level takeoff")

    def test_recovers_from_initial_tilt_and_airborne_impulse(self):
        history = self.flight("disturbed", disturbed=True)
        self.assertGreater(abs(history[0][2]), 3)
        self.assertGreater(abs(history[0][3]), 2)
        impulse = max(abs(roll) for time, _, roll, _, _ in history if 1.5 <= time <= 2)
        self.assertGreater(impulse, 3)
        print(f"disturbed flight: initial roll {history[0][2]:.3f}°, "
              f"pitch {history[0][3]:.3f}°; post-impulse peak roll {impulse:.3f}°", flush=True)
        self.assert_hover(history, "disturbance recovery")
