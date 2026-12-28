r"""Opt-in real-camera flights using the checked-in mission fixtures.

PowerShell, from the repository root:
    $env:MANEUVER_FLIGHT_INTEGRATION = '1'
    .\.venv\Scripts\python.exe -B -m unittest discover -s tests -p test_flight_integration.py -v

Each worker has a fixed physics-step budget and a 180 s wall-clock timeout.
The Task 1.1 event timings allow ±1.0 s of simulation time to accommodate
rendering and vision differences while flagging substantial timing regressions.
The final sample must reach the requested physics horizon within 1 microsecond
to allow for accumulated floating-point rounding.
"""

import json
import os
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest
from xml.etree import ElementTree

import cv2
import numpy as np

from simulation.recordings.flight_log import read_rows, read_session
from main import SCENE, load_scenario


ROOT = Path(__file__).resolve().parents[1]
TIMESTEP = float(ElementTree.parse(SCENE).getroot().find("option").attrib["timestep"])
EVENT_TOLERANCE_S = 1.0
WORKER_TIMEOUT_S = 180


@unittest.skipUnless(
    os.environ.get("MANEUVER_FLIGHT_INTEGRATION") == "1",
    "set MANEUVER_FLIGHT_INTEGRATION=1 to run the real-camera flights",
)
class FlightIntegrationTests(unittest.TestCase):
    def run_flight(self, duration_s, *options):
        cache = ROOT / ".cache"
        self.assertEqual(cache.resolve(), cache, "flight data must stay in the repository")
        cache.mkdir(exist_ok=True)
        directory = self.enterContext(TemporaryDirectory(prefix="flight-integration-", dir=cache))
        scratch = Path(directory)
        recording = scratch / "recording"
        temp = scratch / "tmp"
        temp.mkdir()
        env = dict(
            os.environ,
            MANEUVER_STUDIO_DATA=str(scratch / "data"),
            TEMP=str(temp),
            TMP=str(temp),
            TMPDIR=str(temp),
            PYTHONDONTWRITEBYTECODE="1",
        )
        steps = round(duration_s / TIMESTEP)
        command = [
            sys.executable, "-B", str(ROOT / "studio_worker.py"),
            "--steps", str(steps), "--record", str(recording), *options,
        ]
        with (scratch / "worker.stderr").open("wb") as diagnostics:
            try:
                completed = subprocess.run(
                    command, cwd=ROOT, env=env, stdout=subprocess.DEVNULL,
                    stderr=diagnostics, timeout=WORKER_TIMEOUT_S,
                )
            except subprocess.TimeoutExpired:
                self.fail(f"Worker exceeded {WORKER_TIMEOUT_S} s. {self.worker_diagnostics(scratch)}")
        self.assertEqual(completed.returncode, 0, self.worker_diagnostics(scratch))
        self.assertEqual(read_session(recording)["robot_model_id"], "quadrotor")
        rows = list(read_rows(recording))
        self.assertTrue(rows, "worker recorded no telemetry")
        self.assertEqual(sum(len(row["physics_steps"]) for row in rows), steps)
        self.assertAlmostEqual(rows[-1]["time_s"], duration_s, delta=1e-6)
        return recording, rows

    @staticmethod
    def worker_diagnostics(scratch):
        with (scratch / "worker.stderr").open("rb") as diagnostics:
            diagnostics.seek(max(0, diagnostics.seek(0, os.SEEK_END) - 4096))
            return diagnostics.read().decode(errors="replace")

    def assert_baseline_time(self, label, actual, baseline):
        deviation = actual - baseline
        print(f"{label}: {actual:.3f} s ({deviation:+.3f} s vs baseline)", flush=True)
        self.assertAlmostEqual(actual, baseline, delta=EVENT_TOLERANCE_S, msg=label)

    def test_vision_guided_three_gate_mission(self):
        fixture = ROOT / "projects" / "vision-gates.maneuver.json"
        project = json.loads(fixture.read_text(encoding="utf-8-sig"))
        _, rows = self.run_flight(
            30, "--mission", str((fixture.parent / project["mission"]).resolve()),
            "--robot-model", "quadrotor", "--scenario-json", json.dumps(project["scenario"]),
            "--course-json", json.dumps(project["course"]),
        )
        race = rows[-1]["race"]
        self.assertEqual((race["gates_passed"], race["gate_count"]), (3, 3))
        self.assertEqual(race["collisions"], 0)
        self.assertIsNotNone(race["finish_s"], "course never finished")
        self.assertLessEqual(race["finish_s"], 30)
        self.assert_baseline_time("Gate finish", race["finish_s"], 17.007)

    def test_landing_mission_with_camera_dropout(self):
        scenario_path = ROOT / "scenarios" / "offset-camera-dropout.json"
        outage = load_scenario(scenario_path)["camera_dropout"]
        recording, rows = self.run_flight(
            18, "--mission", str(ROOT / "missions" / "landing.py"),
            "--scenario", str(scenario_path),
        )
        missing = []
        recovered = None
        for row in rows:
            time_s = round(row["time_s"] / TIMESTEP) * TIMESTEP
            available = not outage["start_s"] <= time_s < outage["end_s"]
            self.assertEqual(row["camera_available"], available, f"camera at {time_s:.3f} s")
            if not available:
                missing.append(row)
            elif time_s >= outage["end_s"] and recovered is None:
                recovered = row
        self.assertTrue(missing, "recording has no dropout samples")
        self.assertIsNotNone(recovered, "recording has no recovery sample")
        for row in missing:
            self.assertEqual((row["dx_px"], row["dy_px"]), (None, None))
            self.assertEqual(row["landing_state"], "Holding")
            self.assertEqual(row["landing_attempt"], 1)
            self.assertFalse(self.read_camera(recording, row).any(), "dropout frame was not blank")
        self.assertTrue(self.read_camera(recording, recovered).any(), "recovered frame was blank")
        print(
            f"Camera dropout: {len(missing)} samples, {missing[0]['time_s']:.2f}–"
            f"{missing[-1]['time_s']:.2f} s; recovered at {recovered['time_s']:.2f} s",
            flush=True,
        )

        landed_index = next(
            (index for index, row in enumerate(rows) if row["landing_state"] == "Landed"), None,
        )
        self.assertIsNotNone(landed_index, "flight did not land")
        landed = rows[landed_index:]
        self.assertGreater(landed[0]["time_s"], recovered["time_s"])
        self.assertTrue(all(row["landing_state"] == "Landed" for row in landed))
        self.assertTrue(all(row["landing_attempt"] == 2 for row in landed))
        self.assert_baseline_time("Landing on attempt 2", landed[0]["time_s"], 11.56)

    def read_camera(self, recording, row):
        encoded = np.frombuffer((recording / row["image"]).read_bytes(), dtype=np.uint8)
        frame = cv2.imdecode(encoded, cv2.IMREAD_COLOR)
        self.assertIsNotNone(frame, f"could not decode {row['image']}")
        return frame
