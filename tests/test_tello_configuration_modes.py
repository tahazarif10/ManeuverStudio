"""Tello mode isolation and portable flight provenance."""

from contextlib import closing
from dataclasses import replace
from pathlib import Path
import tempfile
import unittest

import numpy as np

from simulation.engine import Simulation
from simulation.model.component_mounting import ComponentConfiguration
from simulation.model.component_preview import tello_component_preview
from simulation.model.course import build_scene
from simulation.model.robot_registry import get_robot_model
from simulation.recordings.flight_log import FlightLog, read_session, simulated_mass_properties
from tests.test_tello_mounting import TELLO


def experiment():
    return {"module_id": "pololu-3415", "position_m": [.04, 0, .012],
            "orientation_wxyz": [1, 0, 0, 0]}


def configuration(**changes):
    return ComponentConfiguration.from_data({
        "schema_version": 1, "robot_id": TELLO, "installations": [], **changes
    })


class TelloConfigurationModeTests(unittest.TestCase):
    def test_realistic_default_and_no_experiment_in_realistic(self):
        default = configuration()
        self.assertEqual(default.mode, "realistic")
        self.assertEqual(default.to_data()["mode"], "realistic")
        with self.assertRaisesRegex(ValueError, "require Creative"):
            configuration(experimental_attachments=[experiment()])
        with self.assertRaisesRegex(ValueError, "mode must be"):
            configuration(mode="invented")

    def test_creative_keeps_catalog_constraints_and_enforces_physics_and_occupancy(self):
        kwargs = dict(robot_model_id=TELLO, preview_only=True, render=False)
        official = {"slot_id": "propeller-fl", "component_id": "ryze-tello-3044p-propellers"}
        for mode in ("realistic", "creative"):
            with self.subTest(mode=mode), self.assertRaisesRegex(ValueError, "mounting transform is unknown"):
                Simulation(component_configuration=configuration(mode=mode, installations=[official]), **kwargs)
        for override in ({"module_id": "generic-box"}, {"orientation_wxyz": [0, 0, 0, 0]},
                         {"sensor_id": "invalid.id"}, {"sample_rate_hz": 10}, {"sample_rate_hz": True},
                         {"mass_kg": 0.001}, {"position_m": [0, 0, float("nan")]}):
            with self.subTest(override=override), self.assertRaises(ValueError):
                configuration(mode="creative", experimental_attachments=[{**experiment(), **override}])
        with self.assertRaisesRegex(ValueError, "already occupied"):
            configuration(mode="creative", experimental_attachments=[experiment(), experiment()])
        with self.assertRaisesRegex(ValueError, "unsupported fields"):
            configuration(mode="creative", experimental_attachments=[{"slot_id": "payload-123", "name": "Box"}])

    def test_creative_mounts_are_labeled_separately_and_stock_is_isolated(self):
        robot = get_robot_model(TELLO)
        xml = build_scene(robot.scene_path, [], editable=True, world_preset="empty")
        creative = configuration(mode="creative", experimental_attachments=[experiment()])
        base = dict(robot_model_id=TELLO, preview_only=True, render=False, scene_xml=xml)
        with closing(Simulation(**base, component_configuration=configuration())) as stock, closing(
            Simulation(**base, component_configuration=creative)
        ) as altered:
            self.assertAlmostEqual(stock.robot_properties["total_mass_kg"], .08)
            self.assertAlmostEqual(altered.robot_properties["total_mass_kg"], .0805)
            self.assertFalse(np.array_equal(stock.model.body("tello").ipos, altered.model.body("tello").ipos))
            self.assertFalse(np.array_equal(stock.model.body("tello").inertia, altered.model.body("tello").inertia))
            stock_catalog = tello_component_preview(stock, xml, configuration())
            creative_catalog = tello_component_preview(altered, xml, creative)
            self.assertEqual(stock_catalog["catalog"], creative_catalog["catalog"])
            self.assertIn("pololu-3415", creative_catalog["anchors"])
            self.assertNotIn("pololu-3415", stock_catalog["anchors"])
            self.assertEqual(creative.reset_to_stock(), configuration(mode="creative"))
            with closing(Simulation(**base, component_configuration=creative.reset_to_stock())) as reset:
                self.assertEqual(simulated_mass_properties(reset), simulated_mass_properties(stock))
        with self.assertRaisesRegex(ValueError, "require Creative"):
            Simulation(**base, component_configuration=replace(creative, mode="realistic"))

    def test_independent_configuration_and_recording_persistence(self):
        robot = get_robot_model(TELLO)
        with tempfile.TemporaryDirectory() as work:
            folder = Path(work)
            data = (configuration(), configuration(mode="creative", experimental_attachments=[experiment()]))
            for expected, mass in zip(data, (.08, .0805)):
                source = folder / f"{expected.mode}.tello.json"
                expected.save(source)
                loaded = ComponentConfiguration.load(source)
                self.assertEqual(loaded, expected)
                with closing(Simulation(robot_model_id=TELLO, preview_only=True, render=False,
                                        component_configuration=loaded)) as sim:
                    recording = folder / f"{expected.mode}-flight"
                    with closing(FlightLog(recording, sim, robot.scene_path)):
                        pass
                self.assertEqual(read_session(recording)["component_configuration"], expected.to_data())
                with closing(Simulation(recording / "scene.xml", robot_model_id=TELLO, preview_only=True,
                                        render=False)) as replay:
                    self.assertAlmostEqual(replay.robot_properties["total_mass_kg"], mass)
            self.assertEqual(ComponentConfiguration.load(folder / "realistic.tello.json"), configuration())
