"""Focused fixture, course judging, camera, and recording regressions."""

from contextlib import closing
import json
from pathlib import Path, PureWindowsPath
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

import mujoco
import numpy as np

from simulation.model.course import build_scene, validate_course
from simulation.course_judge import CourseJudge
from simulation.recordings.flight_log import FlightLog, read_rows, read_session, restore_state, save_state
from main import (
    SCENE, Simulation, apply_recorded_steps, load_mission, load_scenario, observe,
    parse_scenario,
)


ROOT = Path(__file__).resolve().parents[1]
PROJECTS = ROOT / "projects"
DROPOUT = ROOT / "scenarios" / "offset-camera-dropout.json"


def read_project(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


class SimulationRegressionTests(unittest.TestCase):
    def simulation(self, **kwargs):
        # The checks use real physics and contacts without opening an OpenGL context.
        with patch("main.mujoco.Renderer", autospec=True):
            sim = Simulation(**kwargs)
        self.addCleanup(sim.close)
        return sim

    def course_simulation(self):
        course = read_project(PROJECTS / "vision-gates.maneuver.json")["course"]
        sim = self.simulation(scene_xml=build_scene(SCENE, course))
        sim.course = CourseJudge(sim, course)
        return sim, course

    def place_drone(self, sim, position):
        sim.data.qpos[:3] = position
        sim.data.time += sim.model.opt.timestep
        mujoco.mj_forward(sim.model, sim.data)
        sim.course.update(sim)

    def test_existing_project_fixtures_supply_valid_simulation_inputs(self):
        paths = sorted(PROJECTS.glob("*.maneuver.json"))
        self.assertTrue(paths)
        for path in paths:
            with self.subTest(project=path.name):
                project = read_project(path)
                from simulation.model.robot_registry import get_robot_model

                model = get_robot_model(project.get("robot_model_id"))
                self.assertIn(project["version"], (1, 9))
                mission_path = path.parent.joinpath(*PureWindowsPath(project["mission"]).parts)
                if project.get("execution", {}).get("mode") == "tello_sdk":
                    model.require(controller="tello_sdk")
                    compile(mission_path.read_bytes(), str(mission_path), "exec")
                else:
                    mission = load_mission(mission_path)
                    self.assertTrue(callable(mission.advance))
                scenario = parse_scenario(json.dumps(project["scenario"]))
                self.assertEqual(scenario, project["scenario"])
                course = validate_course(project.get("course", []))
                if course:
                    mujoco.MjModel.from_xml_string(build_scene(model.scene_path, course,
                                                               world_preset=project.get("world_preset", "hangar")))

    def test_three_gate_crossings_record_order_and_finish_time(self):
        sim, course = self.course_simulation()
        events = []
        for index, gate in enumerate(course, start=1):
            x, y, z = (gate[axis] for axis in "xyz")
            self.place_drone(sim, (x - 0.1, y, z))
            before = sim.data.time
            self.place_drone(sim, (x + 0.1, y, z))
            sample = sim.course.take_sample(sim.data.time)
            self.assertEqual(sample["gates_passed"], index)
            self.assertEqual(sample["collisions"], 0)
            self.assertAlmostEqual(sample["events"][0]["time_s"], (before + sim.data.time) / 2)
            events.extend((event["kind"], event["object"]) for event in sample["events"])
            if index < len(course):
                self.assertIsNone(sample["finish_s"])
        self.assertEqual(events, [("gate", 1), ("gate", 2), ("gate", 3), ("finish", 3)])
        self.assertAlmostEqual(sample["finish_s"], sample["events"][-1]["time_s"])

    def test_continuous_gate_contact_counts_once_until_separation(self):
        sim, _ = self.course_simulation()
        clear = sim.data.qpos[:3].copy()
        upright = sim.data.geom("course_1_side_1").xpos.copy()
        self.place_drone(sim, upright)
        self.place_drone(sim, upright)
        first = sim.course.take_sample(sim.data.time)
        self.assertEqual(first["collisions"], 1)
        self.assertEqual([(e["kind"], e["object"]) for e in first["events"]], [("collision", 1)])
        self.place_drone(sim, clear)
        self.place_drone(sim, upright)
        # A one-tick dropout must not rearm the 50 ms contact debounce.
        brief = sim.course.take_sample(sim.data.time)
        self.assertEqual(brief["collisions"], 1)
        self.assertEqual(brief["events"], [])
        last_contact = sim.data.time
        while sim.data.time - last_contact < .05:
            self.place_drone(sim, clear)
        self.place_drone(sim, upright)
        second = sim.course.take_sample(sim.data.time)
        self.assertEqual(second["collisions"], 2)
        self.assertEqual([(e["kind"], e["object"]) for e in second["events"]], [("collision", 1)])
        self.assertEqual(second["gates_passed"], 0)

    def test_camera_dropout_includes_start_and_excludes_end(self):
        sim = self.simulation()
        sim.scenario = load_scenario(DROPOUT)
        outage = sim.scenario["camera_dropout"]
        dt = sim.model.opt.timestep
        for time_s, available in (
            (outage["start_s"] - dt, True),
            (np.nextafter(outage["start_s"], -np.inf), False),
            (outage["end_s"] - dt, False),
            (np.nextafter(outage["end_s"], -np.inf), True),
        ):
            with self.subTest(time_s=time_s):
                sim.data.time = time_s
                self.assertEqual(sim.camera_available, available)
                if not available:
                    frame, marker = observe(sim)
                    self.assertIsNone(marker)
                    self.assertFalse(frame.any())
        sim.renderer.render.assert_not_called()

    def test_recorded_commands_replay_the_physics_steps(self):
        sim = self.simulation()
        frame = np.zeros((8, 8, 3), dtype=np.uint8)
        dt = sim.model.opt.timestep
        with TemporaryDirectory(prefix="maneuver-regression-") as folder:
            recording = Path(folder) / "flight"
            with closing(FlightLog(recording, sim, SCENE)) as log:
                commands = []
                for index in range(4):
                    wrench = [index + 1.0, 0, 0, 0, 0, 0]
                    sim.data.xfrc_applied[sim.drone_id] = wrench
                    sim.step(commands)
                    self.assertEqual(len(commands), index + 1)
                    self.assertAlmostEqual(commands[-1]["time_s"], index * dt)
                    self.assertEqual(commands[-1]["rotor_ctrl"], sim.data.ctrl.tolist())
                    self.assertEqual(commands[-1]["body_wrench"], wrench)
                log.record(sim, frame, None, commands)

            row, = read_rows(recording)
            self.assertAlmostEqual(row["time_s"], len(commands) * dt)
            self.assertEqual(row["physics_steps"], commands)
            replay = self.simulation(scene=recording / "scene.xml")
            restore_state(replay, read_session(recording)["initial_state"])
            apply_recorded_steps(replay, row)
            np.testing.assert_allclose(save_state(replay), save_state(sim), rtol=0, atol=1e-12)
