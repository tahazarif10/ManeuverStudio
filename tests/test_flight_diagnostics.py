"""Offline diagnostics against controlled telemetry and an optional retained flight."""

import json
import os
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest

from flight_diagnostics import diagnose


ROOT = Path(__file__).resolve().parents[1]
LEGACY = os.environ.get("MANEUVER_DIAGNOSTICS_LEGACY_RECORDING")


class FlightDiagnosticsTests(unittest.TestCase):
    def setUp(self):
        self.directory = Path(self.enterContext(TemporaryDirectory(prefix="flight-diagnostics-")))

    def recording(self, rows, session=None):
        (self.directory / "session.json").write_text(json.dumps(session or {}), encoding="utf-8")
        (self.directory / "scene.xml").write_text(
            '<mujoco><option timestep="0.005"/><actuator>'
            + '<motor ctrlrange="0 8"/>' * 4 + '</actuator></mujoco>', encoding="utf-8")
        (self.directory / "telemetry.jsonl").write_text(
            "".join(json.dumps(row) + "\n" for row in rows), encoding="utf-8")
        return diagnose(self.directory)["findings"]

    def test_dropout_invalid_and_stale_samples_have_measured_evidence(self):
        findings = self.recording([
            {"time_s": .04, "camera_available": False, "physics_steps": [
                {"time_s": .03, "sensor_inputs": {"imu": {"valid": True, "time_s": 0, "sample_rate_hz": 100}}},
                {"time_s": .035, "sensor_inputs": {"imu": {"valid": False, "time_s": .035, "sample_rate_hz": 100}}},
            ]},
            {"time_s": .08, "camera_available": True},
        ], {"scenario": {"camera_dropout": {"start_s": .04, "end_s": .07}}})
        rules = {item["rule_id"]: item for item in findings}
        self.assertEqual(rules["sensor.camera.dropout"]["evidence"],
                         {"unavailable_samples": 1, "scheduled_samples": 1})
        self.assertEqual(rules["sensor.camera.dropout"]["severity"], "info")
        self.assertEqual(rules["sensor.sample.stale"]["evidence"]["max_age_s"], .03)
        self.assertEqual(rules["sensor.sample.invalid"]["start_s"], .035)
        self.assertEqual(rules["sensor.samples.coverage"]["evidence"]["unrecorded_sensors"], ["downward_range"])

    def test_native_faults_are_confirmed_only_from_recorded_events(self):
        for kind, details in (("crash", {"exit_code": 2}), ("timeout", {"timeout_s": .3}), ("protocol", {})):
            with self.subTest(kind=kind):
                findings = self.recording([{
                    "time_s": .04, "controller_fault": {"kind": kind, "time_s": .015, "sequence": 3, **details},
                    "physics_steps": [{"time_s": .015, "rotor_ctrl": [0, 0, 0, 0]}],
                }], {"controller": {"kind": "native_sil", "fault_events_version": 1}})
                native, = [item for item in findings if item["rule_id"].startswith("controller.native.")]
                self.assertEqual(native["rule_id"], f"controller.native.{kind}")
                self.assertEqual(native["classification"], "confirmed_fault")
                self.assertEqual((native["start_s"], native["evidence"]), (.015, {"sequence": 3, **details}))

    def test_sustained_saturation_is_a_symptom_and_zero_motor_off_is_excluded(self):
        steps = [{"time_s": i * .005, "rotor_ctrl": [8, 0, 3, 3]} for i in range(101)]
        steps.extend({"time_s": i * .005, "rotor_ctrl": [0, 0, 0, 0]} for i in range(101, 250))
        rules = self.recording([{"time_s": 1.25, "physics_steps": steps}])
        limits = [item for item in rules if item["rule_id"] == "actuator.sustained_saturation"]
        self.assertEqual(len(limits), 2)
        self.assertEqual({item["evidence"]["bound"] for item in limits}, {"upper", "lower"})
        for item in limits:
            self.assertEqual(item["classification"], "observed_symptom")
            self.assertEqual(item["evidence"]["duration_s"], .505)
            self.assertTrue(item["possible_causes"])
        gapped = [item for i, item in enumerate(steps) if i != 50]
        self.assertFalse(any(item["rule_id"] == "actuator.sustained_saturation" for item in
                             self.recording([{"time_s": 1.25, "physics_steps": gapped}])))

    def test_course_events_and_outcome_use_recorded_timestamps(self):
        findings = self.recording([{"time_s": 2.04, "race": {
            "gates_passed": 1, "gate_count": 1, "finish_s": 2.01, "collisions": 1,
            "events": [
                {"kind": "collision", "object": 1, "time_s": 1.75},
                {"kind": "gate", "object": 1, "time_s": 2.01},
                {"kind": "finish", "object": 1, "time_s": 2.01},
            ],
        }}])
        rules = {item["rule_id"]: item for item in findings}
        self.assertEqual(rules["course.physical_collision"]["start_s"], 1.75)
        self.assertEqual(rules["course.gate_crossed"]["evidence"]["course_object"], 1)
        self.assertEqual(rules["course.finished"]["evidence"]["finish_elapsed_s"], 2.01)

    def test_tello_touchdown_ignores_initial_ground_state(self):
        session = {"robot_model_id": "ryze_tello"}
        start = {"time_s": .02, "landing_state": "Landed", "altitude_m": .02}
        takeoff = {"time_s": .5, "landing_state": "Taking off"}
        descent = {"time_s": 6.2, "landing_state": "Descending", "landing_attempt": 1}
        touchdown = {"time_s": 8.4, "landing_state": "Landed", "landing_attempt": 1, "altitude_m": .019}
        initial = self.recording([start], session)
        self.assertFalse(any(item["rule_id"] == "mission.landed" for item in initial))
        incomplete = self.recording([start, takeoff, descent], session)
        self.assertIn("mission.touchdown_unrecorded", {item["rule_id"] for item in incomplete})
        complete = self.recording([start, takeoff, descent, touchdown], session)
        outcome = next(item for item in complete if item["rule_id"] == "mission.landed")
        self.assertEqual((outcome["start_s"], outcome["end_s"]), (8.4, 8.4))
        self.assertEqual(outcome["evidence"]["landing_attempt"], 1)

    def test_cli_is_byte_deterministic_and_keeps_readable_rows_after_corruption(self):
        self.recording([{"time_s": 2, "landing_state": "Landed", "landing_attempt": 2}])
        (self.directory / "session.json").unlink()
        with (self.directory / "telemetry.jsonl").open("a", encoding="utf-8") as telemetry:
            telemetry.write('{"time_s":')
        command = [sys.executable, "-B", str(ROOT / "flight_diagnostics.py"), str(self.directory)]
        output = subprocess.check_output(command, timeout=10)
        self.assertEqual(output, subprocess.check_output(command, timeout=10))
        rules = {item["rule_id"]: item for item in json.loads(output)["findings"]}
        self.assertEqual(rules["mission.landed"]["evidence"]["landing_attempt"], 2)
        self.assertEqual(rules["recording.coverage"]["evidence"]["invalid_rows"], 1)
        self.assertEqual(rules["controller.native.coverage"]["classification"], "insufficient_evidence")
        self.assertFalse(any(item["classification"] == "confirmed_fault" for item in rules.values()))

    def test_recorded_landing_reports_dropout_and_attempt_two(self):
        if LEGACY:
            path = Path(LEGACY) / "telemetry.jsonl"
            rows = [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines()]
            findings = diagnose(LEGACY)["findings"]
        else:
            rows = [{"time_s": 5.16, "camera_available": True, "landing_state": "Descending", "landing_attempt": 1}]
            rows.extend({"time_s": round(5.2 + i * .04, 2), "camera_available": False,
                         "landing_state": "Hovering", "landing_attempt": 1} for i in range(18))
            rows.extend([
                {"time_s": 5.92, "camera_available": True, "landing_state": "Descending", "landing_attempt": 2},
                {"time_s": 6.0, "camera_available": True, "landing_state": "Landed", "landing_attempt": 2},
            ])
            findings = self.recording(rows, {"version": 1, "robot_model_id": "quadrotor"})
        rules = {item["rule_id"]: item for item in findings}
        camera = rules["sensor.camera.dropout"]
        unavailable_times = [row["time_s"] for row in rows if row.get("camera_available") is False]
        self.assertEqual((camera["start_s"], camera["end_s"]), (unavailable_times[0], unavailable_times[-1]))
        self.assertAlmostEqual(camera["start_s"], 5.2)
        self.assertAlmostEqual(camera["end_s"], 5.88)
        self.assertEqual(camera["evidence"]["unavailable_samples"], 18)
        self.assertEqual(rules["mission.landed"]["evidence"]["landing_attempt"], 2)
        self.assertEqual(rules["controller.native.coverage"]["classification"], "insufficient_evidence")
