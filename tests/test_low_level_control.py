"""Exercise real MuJoCo ranges and direct rotor forces."""

from contextlib import closing
from dataclasses import fields
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

import mujoco
import numpy as np

from simulation.model.course import build_scene
from simulation.model.mjcf import load_scene_tree
from simulation.control.flight_control import RotorControlInput
from simulation.recordings.flight_log import FlightLog, read_rows, read_session, restore_state, save_state
from main import SCENE, Simulation, apply_recorded_steps


class Controller:
    def __init__(self, *commands):
        self.commands = iter(commands)
        self.inputs = []

    def rotor_commands(self, inputs):
        self.inputs.append(inputs)
        command = next(self.commands)
        if isinstance(command, Exception):
            raise command
        return command

    def advance(self, *_):
        raise AssertionError("legacy controller was invoked")

    def guide(self, *_):
        raise AssertionError("legacy guidance was invoked")


class LowLevelControlTests(unittest.TestCase):
    def simulation(self, **options):
        with patch("main.mujoco.Renderer", autospec=True):
            sim = Simulation(**options)
        self.addCleanup(sim.close)
        return sim

    def position(self, sim, *, tilt=0):
        sim.data.qpos[:3] = [-3, -2, 2]
        sim.data.qpos[3:7] = [
            np.cos(np.deg2rad(tilt) / 2), np.sin(np.deg2rad(tilt) / 2), 0, 0,
        ]
        mujoco.mj_forward(sim.model, sim.data)

    def test_downward_ray_measures_floor_obstacle_and_tilted_distance(self):
        obstacle = {"kind": "obstacle", "x": -3, "y": -2, "z": 0.25}
        for course, tilt, expected in (([], 0, 2), ([obstacle], 0, 1.5), ([], 30, 2 / np.cos(np.pi / 6))):
            with self.subTest(course=course, tilt=tilt):
                sim = self.simulation(scene_xml=build_scene(SCENE, course), downward_range=True)
                self.position(sim, tilt=tilt)
                sim.advance_physics(None)
                sample = sim.range_sample
                self.assertTrue(sample.valid)
                self.assertAlmostEqual(sample.distance_m, expected)
                self.assertEqual((sample.time_s, sample.sensor_id, sample.schema_version),
                                 (0, "quadrotor.range.downward", 1))
                self.assertEqual(sample.sample_rate_hz, 200)

    def test_upward_facing_ray_reports_missing_return(self):
        sim = self.simulation(downward_range=True)
        self.position(sim, tilt=180)
        sim.advance_physics(None)
        self.assertFalse(sim.range_sample.valid)
        self.assertIsNone(sim.range_sample.distance_m)

    def test_invalid_commands_and_exceptions_zero_all_rotors_then_recover(self):
        good = [1, 2, 3, 4]
        bad = ([1, 2, 3], [1, -0.1, 3, 4], [1, 2, 3, 8.01], [1, 2, float("nan"), 4],
               [1, 2, float("inf"), 4], [1, 2, "3", 4], [True, 2, 3, 4], RuntimeError("test fault"))
        controller = Controller(*(item for fault in bad for item in (good, fault)), good)
        sim = self.simulation(mission=controller, low_level_control=True)
        commands = []
        for _ in range(2 * len(bad) + 1):
            sim.step(commands)
        self.assertEqual([row["rotor_ctrl"] for row in commands],
                         [item for _ in bad for item in (good, [0] * 4)] + [good])
        self.assertIsNone(sim.guide(None))
        self.assertIsNone(sim.flight_control)

    def test_uses_compiled_limits_and_binding_order(self):
        tree = load_scene_tree(SCENE)
        motors = tree.find("actuator")
        motors[0].set("ctrlrange", "0 3")
        motors[:] = reversed(list(motors))
        controller = Controller((3, 4, 5, 6), (3.1, 4, 5, 6))
        sim = self.simulation(mission=controller, low_level_control=True,
                              scene_xml=ET.tostring(tree, encoding="unicode"))
        commands = []
        sim.step(commands)
        sim.step(commands)
        self.assertEqual([row["rotor_ctrl"] for row in commands], [[6, 5, 4, 3], [0] * 4])

    def test_direct_thrust_changes_motion_and_uses_synchronized_sensor_input(self):
        powered = Controller(*([4] * 4 for _ in range(20)))
        thrust = self.simulation(mission=powered, low_level_control=True, downward_range=True, imu_rate_hz=100)
        coast = self.simulation(mission=object(), low_level_control=True)
        for sim in (thrust, coast):
            self.position(sim)
            for _ in range(20):
                sim.step()
        self.assertGreater(thrust.data.qvel[2], 0)
        self.assertLess(coast.data.qvel[2], 0)
        np.testing.assert_array_equal(thrust.data.actuator_force, [4] * 4)
        self.assertEqual({field.name for field in fields(RotorControlInput)},
                         {"time_s", "schema_version", "imu", "downward_range"})
        for tick, inputs in enumerate(powered.inputs):
            self.assertAlmostEqual(inputs.time_s, tick * .005)
            self.assertEqual(inputs.downward_range.time_s, inputs.time_s)
            self.assertAlmostEqual(inputs.imu.time_s, (tick // 2) * .01)
        self.assertAlmostEqual(powered.inputs[0].downward_range.distance_m, 2)

    def test_recorded_direct_rotor_commands_replay_without_controller(self):
        sim = self.simulation(mission=Controller([4] * 4), low_level_control=True, downward_range=True)
        self.position(sim)
        with TemporaryDirectory(prefix="low-level-recording-") as directory:
            recording = Path(directory) / "flight"
            with closing(FlightLog(recording, sim, SCENE)) as log:
                commands = []
                sim.step(commands)
                log.record(sim, np.zeros((2, 2, 3), dtype=np.uint8), None, commands)
            replay = self.simulation(scene=recording / "scene.xml")
            restore_state(replay, read_session(recording)["initial_state"])
            row, = read_rows(recording)
            apply_recorded_steps(replay, row)
            np.testing.assert_allclose(save_state(replay), save_state(sim), rtol=0, atol=1e-12)
