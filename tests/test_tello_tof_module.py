"""Functional ToF module geometry, sampling, transport and recording."""

from contextlib import closing
from dataclasses import asdict
import json
import math
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

from simulation.engine import Simulation
from simulation.model.course import build_scene
from simulation.model.robot_registry import get_robot_model
from simulation.model.tello_tof_module import DIMENSIONS_M, SITE_NAME
from simulation.recordings.flight_log import FlightLog, read_rows
from simulation.simulator_api import discover_sensors, read_module_tof, read_sensor
from tests.test_tello_configuration_modes import TELLO, configuration, experiment


class ToFModuleTests(unittest.TestCase):
    def simulation(self, orientation, near_face=None, *, extra_mounts=()):
        robot = get_robot_model(TELLO)
        tree = ET.fromstring(build_scene(robot.scene_path, [], editable=True, world_preset="empty"))
        if near_face is not None:
            ET.SubElement(tree.find("worldbody"), "geom", name="range_test_target",
                          type="box", size=".01 .2 .2", pos=f"{near_face + .01} 0 .6")
        mount = {**experiment(), "orientation_wxyz": orientation}
        config = configuration(mode="creative", experimental_attachments=[mount, *extra_mounts])
        sim = Simulation(scene_xml=ET.tostring(tree, encoding="unicode"), robot_model_id=TELLO,
                         component_configuration=config, preview_only=True, render=False)
        self.addCleanup(sim.close)
        sim.data.qpos[2] = .6
        return sim

    def test_mounted_mass_and_target_distance_respect_pose(self):
        s = math.sqrt(.5)
        forward = self.simulation([s, 0, s, 0], near_face=1.5)
        forward.advance_physics([])
        sample = forward.module_readings["pololu-3415"]
        self.assertTrue(sample.valid)
        self.assertAlmostEqual(sample.distance_m, 1.459, places=3)
        self.assertAlmostEqual(forward.robot_properties["total_mass_kg"], .0805)
        geom = forward.model.geom("component_pololu-3415")
        self.assertEqual(tuple(2 * geom.size), DIMENSIONS_M)
        self.assertEqual(int(geom.contype[0]), 1)
        self.assertEqual(int(geom.conaffinity[0]), 1)
        self.assertAlmostEqual(forward.model.site(SITE_NAME).pos[0], .04 + DIMENSIONS_M[2] / 2)
        downward = self.simulation([0, 1, 0, 0], near_face=1.5)
        downward.advance_physics([])
        self.assertTrue(downward.module_readings["pololu-3415"].valid)
        self.assertAlmostEqual(downward.module_readings["pololu-3415"].distance_m, .611, places=3)
        for target in (.06, 4.5, None):
            invalid = self.simulation([s, 0, s, 0], near_face=target)
            invalid.advance_physics([])
            reading = invalid.module_readings["pololu-3415"]
            self.assertFalse(reading.valid)
            self.assertIsNone(reading.distance_m)
            self.assertEqual(reading.status, "no_return" if target is None else "out_of_range")

    def test_independent_schedules_recording_and_public_read_api(self):
        s = math.sqrt(.5)
        down = {**experiment(), "sensor_id": "down", "sample_rate_hz": 2,
                "position_m": [0, .028, 0], "orientation_wxyz": [0, 1, 0, 0]}
        sim = self.simulation([s, 0, s, 0], near_face=1.5, extra_mounts=[down])
        steps = []
        for _ in range(round(1.01 / sim.model.opt.timestep)):
            sim.advance_physics(steps)
        readings = [sample for step in steps for sample in step.get("sensor_inputs", {}).get("module_sensors", [])]
        self.assertAlmostEqual(sim.robot_properties["total_mass_kg"], .081)
        for sensor_id, times in (("pololu-3415", [0, .2, .4, .6, .8, 1]), ("down", [0, .5, 1])):
            trace = [sample for sample in readings if sample["sensor_id"] == sensor_id]
            self.assertEqual([round(x["time_s"], 6) for x in trace], times)
            self.assertEqual(trace[0]["unit"], "m")
            self.assertEqual(trace[0]["status"], "valid")
        self.assertGreater(readings[0]["value"], readings[1]["value"])
        with tempfile.TemporaryDirectory() as work:
            source = get_robot_model(TELLO).scene_path
            path = Path(work)
            recording = path / "flight"
            with closing(FlightLog(recording, sim, source)) as log:
                log.record(sim, None, None, steps)
            self.assertEqual(next(read_rows(recording))["physics_steps"], steps)
            restored = Simulation(recording / "scene.xml", robot_model_id=TELLO, preview_only=True, render=False)
            with closing(restored):
                self.assertEqual(restored.module_sensors, sim.module_sensors)
            sample_path = path / "snapshot.json"
            with patch.dict(os.environ, {"MANEUVER_MODULE_SENSOR_SNAPSHOT": str(sample_path)}):
                self.assertEqual(discover_sensors(), ())
                self.assertIsNone(read_module_tof())
                catalog = {info.sensor_id: asdict(info) for info in sim.module_sensors}
                sample_path.write_text(json.dumps({"sensors": catalog, "readings": {}}), encoding="utf-8")
                self.assertIsNone(read_sensor("down"))
                with self.assertRaises(KeyError):
                    read_sensor("unknown")
                sample_path.write_text(json.dumps({"sensors": catalog,
                    "readings": {sensor_id: asdict(reading) for sensor_id, reading in sim.module_readings.items()}}),
                    encoding="utf-8")
                self.assertEqual([(info.sensor_id, info.sample_rate_hz) for info in discover_sensors()],
                                 [("pololu-3415", 5), ("down", 2)])
                self.assertEqual(read_sensor("down"), sim.module_readings["down"])
                self.assertEqual(read_sensor("pololu-3415"), sim.module_readings["pololu-3415"])
                with self.assertRaisesRegex(ValueError, "Multiple distance modules"):
                    read_module_tof()
