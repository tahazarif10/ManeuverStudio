"""Tello configuration validation, runtime assembly and recording provenance."""

from contextlib import closing, redirect_stderr
from dataclasses import replace
import io
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import numpy as np

from simulation.control.tello_flight import TelloFlight
from simulation.engine import Simulation
from simulation.model.component_mounting import MountingSlot
from simulation.model.component_preview import tello_component_preview
from simulation.model.course import build_scene
from simulation.model.robot_definition import RobotDefinition
from simulation.model.robot_registry import get_robot_model
from simulation.recordings.flight_log import FlightLog, read_session, simulated_mass_properties
from simulation.studio_worker import main
from tests.test_tello_mounting import TELLO, component, config


class TelloComponentRecordingTests(unittest.TestCase):
    def test_synthetic_preview_runtime_and_reopened_recording_match(self):
        real = get_robot_model(TELLO)
        fixture = component("fixture-pack", "battery", "replacement", .030, [.002, 0, 0],
                            [1.5e-6, 2e-6, 2.5e-6], "fixture-interface")
        definition = RobotDefinition.load(real.manifest_path)
        slot = MountingSlot("battery-bay", "battery", "fixture-interface",
                            (-.01, .003, .004), (0., 0., 0., 1.), "stock_battery")
        slots = tuple(slot if other.slot_id == slot.slot_id else other for other in definition.mounting_slots)
        definition = replace(definition, mounting_slots=slots)
        robot = replace(real, accessory_components=(fixture, *real.accessory_components))
        xml = build_scene(real.scene_path, [], editable=True, world_preset="empty")
        runtime_xml = build_scene(real.scene_path, [], world_preset="empty")
        selected = config(("battery-bay", fixture.component_id))
        with tempfile.TemporaryDirectory() as work, patch("simulation.engine.get_robot_model", return_value=robot), patch(
            "simulation.engine.RobotDefinition.load", return_value=definition
        ):
            work = Path(work)
            source = work / "configured.tello.json"
            selected.save(source)
            loaded = type(selected).load(source)
            with closing(Simulation(robot_model_id=TELLO, preview_only=True, render=False, scene_xml=xml,
                                    component_configuration=loaded)) as preview, TelloFlight.open(
                scene_xml=runtime_xml, component_configuration=loaded
            ) as flight:
                packet = tello_component_preview(preview, xml, loaded)
                actual = simulated_mass_properties(flight.sim)
                self.assertAlmostEqual(actual["total_mass_kg"], .085)
                self.assertEqual(packet["mass_kg"], actual["total_mass_kg"])
                self.assertEqual(packet["center_m"], actual["center_of_mass_body_m"])
                self.assertEqual(packet["inertia"], actual["principal_inertia_kg_m2"])
                self.assertEqual(simulated_mass_properties(preview), actual)
                np.testing.assert_allclose(flight.sim.model.geom("component_battery-bay").pos, [-.012, .003, .004])
                path = work / "recording"
                with closing(FlightLog(path, flight.sim, real.scene_path)):
                    self.assertIsNone(flight.begin("takeoff"))
                    self.complete_motion(flight)
                    self.assertAlmostEqual(flight.position[2] - flight.origin_z, 0.60, delta=0.012)
                    self.assertGreater(float(flight.sim.data.ctrl.sum()), 0.08 * 9.81)
                    self.assertIsNone(flight.begin("land"))
                    self.complete_motion(flight)
                    self.assertEqual(flight.landing_state, "Landed")
            source.unlink()
            saved = read_session(path)
            self.assertEqual(saved["component_configuration"], selected.to_data())
            self.assertEqual(saved["robot_mass_properties"], actual)
            with closing(Simulation(path / "scene.xml", robot_model_id=TELLO, preview_only=True, render=False)) as reopened:
                self.assertEqual(simulated_mass_properties(reopened), actual)
                self.assertEqual(reopened.model.body("tello").mass.item(), actual["total_mass_kg"])

    def complete_motion(self, flight):
        for _ in range(round(10 / flight.sim.model.opt.timestep)):
            result = flight.step()
            if result is not None:
                self.assertEqual(result, "ok")
                return
        self.fail("Synthetic Tello motion did not settle")

    def test_invalid_configuration_prevents_both_controller_paths(self):
        for args in (["--mission", "never-load.py"], ["--tello-sdk", "never-spawn.py"]):
            with self.subTest(controller=args[0]), tempfile.TemporaryDirectory() as work:
                source = Path(work) / "invalid.tello.json"
                record = Path(work) / "recording"
                config(("propeller-fl", "ryze-tello-3044p-propellers")).save(source)
                output = io.StringIO()
                with patch("sys.argv", ["studio_worker.py", "--robot-model", TELLO, "--record", str(record),
                                       "--component-configuration", str(source), *args]), redirect_stderr(output), patch(
                    "simulation.control.python_mission.managed_mission"
                ) as load, patch("simulation.studio_tello.validate_controller"), patch(
                    "simulation.studio_tello.controller_process"
                ) as spawn, patch("simulation.tello_sdk.command_socket") as bind:
                    with self.assertRaises(SystemExit) as failure:
                        main()
                self.assertEqual(failure.exception.code, 2)
                self.assertIn("mounting transform is unknown", output.getvalue())
                load.assert_not_called()
                spawn.assert_not_called()
                bind.assert_not_called()
                self.assertFalse(record.exists())
