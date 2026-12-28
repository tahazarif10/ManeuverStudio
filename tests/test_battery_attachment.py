"""Physical battery payload and self-contained recording regressions."""

from contextlib import closing
from pathlib import Path
import hashlib
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

import numpy as np

from simulation.model.component_definition import ComponentDefinition
from simulation.recordings.flight_log import FlightLog, read_rows, read_session, restore_state, save_state
from main import SCENE, Simulation, apply_recorded_steps


ROOT = SCENE.parent
REFERENCE_BATTERY = ROOT / "components" / "batteries" / "tattu-taa23003s75x6.json"
MOUNT_M = (0.04, 0.02, 0.12)


def parallel_axis(mass, displacement):
    return mass * (np.dot(displacement, displacement) * np.eye(3) - np.outer(displacement, displacement))


class BatteryAttachmentTests(unittest.TestCase):
    def setUp(self):
        self.battery = ComponentDefinition.load(REFERENCE_BATTERY)

    def simulation(self, **kwargs):
        with patch("main.mujoco.Renderer", autospec=True):
            sim = Simulation(**kwargs)
        self.addCleanup(sim.close)
        return sim

    def test_default_and_attached_robot_mass_center_of_mass_and_inertia(self):
        default = self.simulation()
        attached = self.simulation(battery=self.battery, battery_position_m=MOUNT_M)
        self.assertAlmostEqual(default.robot_properties["total_mass_kg"], 1.050)
        self.assertAlmostEqual(attached.robot_properties["total_mass_kg"], 1.213)
        default_mass = default.flight_control.mass
        base_center = default.model.body_ipos[default.drone_id]
        battery_spec = self.battery.specification
        mass = battery_spec.approximate_mass_kg
        position = np.array(MOUNT_M)
        dimensions = np.array(battery_spec.approximate_dimensions_lwh_m)
        center = (default_mass * base_center + mass * position) / (default_mass + mass)
        np.testing.assert_allclose(attached.model.body_ipos[attached.drone_id], center, atol=1e-12)
        np.testing.assert_allclose(attached.model.geom("battery_payload").size, dimensions / 2)

        squared = dimensions ** 2
        box_inertia = np.diag((mass / 12) * (sum(squared) - squared))
        expected = (
            default.flight_control.inertia + parallel_axis(default_mass, base_center - center)
            + box_inertia + parallel_axis(mass, position - center)
        )
        np.testing.assert_allclose(attached.flight_control.inertia, expected, atol=1e-12)

    def test_custom_variant_changes_compiled_mass_and_box_dimensions(self):
        with TemporaryDirectory(prefix="custom-battery-") as folder:
            path = ComponentDefinition.create_battery_variant(
                folder, REFERENCE_BATTERY.parent,
                base_id=self.battery.component_id,
                base_sha256=hashlib.sha256(REFERENCE_BATTERY.read_bytes()).hexdigest(),
                display_name="Test payload",
                specification={"approximate_mass_kg": 0.2, "approximate_dimensions_lwh_m": [0.11, 0.036, 0.024]},
            )
            battery = ComponentDefinition.load(path, manufacturer_directory=REFERENCE_BATTERY.parent)
            attached = self.simulation(battery=battery, battery_position_m=MOUNT_M)
            self.assertAlmostEqual(attached.flight_control.mass, 1.25)
            np.testing.assert_allclose(attached.model.geom("battery_payload").size, [0.055, 0.018, 0.012])

    def test_snapshot_replays_with_one_battery_without_attachment_arguments(self):
        sim = self.simulation(battery=self.battery, battery_position_m=MOUNT_M)
        with TemporaryDirectory(prefix="battery-recording-") as folder:
            recording = Path(folder) / "flight"
            with closing(FlightLog(recording, sim, SCENE)) as log:
                commands = []
                sim.step(commands)
                log.record(sim, np.zeros((8, 8, 3), dtype=np.uint8), None, commands)
            snapshot = recording / "scene.xml"
            replay = self.simulation(scene=snapshot)
            self.assertAlmostEqual(replay.flight_control.mass, 1.213)
            self.assertEqual(replay.model.ngeom, sim.model.ngeom)
            restore_state(replay, read_session(recording)["initial_state"])
            row, = read_rows(recording)
            apply_recorded_steps(replay, row)
            np.testing.assert_allclose(save_state(replay), save_state(sim), atol=1e-12, rtol=0)
            with self.assertRaisesRegex(ValueError, "already contains"):
                self.simulation(scene=snapshot, battery=self.battery, battery_position_m=MOUNT_M)
            with self.assertRaisesRegex(ValueError, "cannot be combined"):
                self.simulation(scene=snapshot, total_mass_kg=1.25)

    def test_invalid_attachment_is_rejected(self):
        for options, diagnostic in (
            ({"battery": self.battery}, "supplied together"),
            ({"battery_position_m": MOUNT_M}, "supplied together"),
            ({"battery": "battery.json", "battery_position_m": MOUNT_M}, "validated battery"),
            ({"battery": self.battery, "battery_position_m": (0, 0)}, "three finite"),
            ({"battery": self.battery, "battery_position_m": (0, 0, float("nan"))}, "three finite"),
            ({"battery": self.battery, "battery_position_m": MOUNT_M, "total_mass_kg": 1.25},
             "cannot be combined"),
        ):
            with self.subTest(options=options):
                with self.assertRaisesRegex(ValueError, diagnostic):
                    self.simulation(**options)

    def test_worker_rejects_unpaired_and_conflicting_flags(self):
        for options, diagnostic in (
            (["--battery", str(REFERENCE_BATTERY)], "must be supplied together"),
            (["--battery-position-m", "0", "0", "0.12"], "must be supplied together"),
            (["--battery", str(REFERENCE_BATTERY), "--battery-position-m", "0", "0", "0.12",
              "--total-mass-kg", "1.25"], "not allowed"),
        ):
            with self.subTest(options=options):
                result = subprocess.run(
                    [sys.executable, "-B", str(ROOT / "studio_worker.py"), *options],
                    cwd=ROOT, capture_output=True, text=True, timeout=10,
                )
                self.assertEqual(result.returncode, 2, result.stderr)
                self.assertIn(diagnostic, result.stderr)
