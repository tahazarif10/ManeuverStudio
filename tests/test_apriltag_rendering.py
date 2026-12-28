"""Detect real tag36h11 boards in rendered onboard frames."""

from contextlib import closing
import math
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest

import cv2
import mujoco
import numpy as np

from simulation.model.course import build_scene, validate_course, yaw_quaternion
from simulation.recordings.flight_log import FlightLog, read_session, restore_state
from main import SCENE, Simulation


class AprilTagRenderingTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.detector = cv2.aruco.ArucoDetector(
            cv2.aruco.getPredefinedDictionary(cv2.aruco.DICT_APRILTAG_36h11)
        )

    def gate(self, marker_id=42, *, mount="top-center"):
        gate = {"kind": "gate", "x": 2.2, "y": 0.0, "z": 1.65}
        if marker_id is not None:
            gate["april_tag"] = {"marker_id": marker_id, "size_m": 0.32, "mount": mount}
        return gate

    def simulation(self, gate):
        sim = Simulation(scene_xml=build_scene(SCENE, validate_course([gate])))
        return sim

    def read_ids(self, sim):
        _, ids, _ = self.detector.detectMarkers(sim.frame(sim.forward_camera_id))
        return [] if ids is None else ids.flatten().tolist()

    def position_camera(self, sim, *, x=0, yaw=0):
        sim.data.qpos[:3] = [x, 0, 1.65]
        sim.data.qpos[3:7] = yaw_quaternion(yaw)
        mujoco.mj_forward(sim.model, sim.data)

    def test_rendered_forward_camera_detects_standard_ids_and_changed_id(self):
        for marker_id, mount, yaw in ((42, "top-center", 0), (586, "top-right", 30)):
            with self.subTest(marker_id=marker_id, mount=mount, yaw=yaw):
                gate = self.gate(marker_id, mount=mount)
                gate["yaw_deg"] = yaw
                with closing(self.simulation(gate)) as sim:
                    self.position_camera(sim)
                    self.assertEqual(self.read_ids(sim), [marker_id])
                    plate = sim.model.geom("course_1_apriltag")
                    self.assertAlmostEqual(plate.pos[2] - plate.size[2], gate["z"] + 0.58)
                    self.assertAlmostEqual(2 * plate.size[1], 0.40)

    def test_rendered_camera_has_no_detection_with_disabled_or_back_facing_tag(self):
        for marker_id, x, yaw in ((None, 0, 0), (42, 4.4, 180)):
            with self.subTest(marker_id=marker_id, yaw=yaw):
                with closing(self.simulation(self.gate(marker_id))) as sim:
                    self.position_camera(sim, x=x, yaw=yaw)
                    self.assertEqual(self.read_ids(sim), [])

    def test_recorded_scene_embeds_the_printed_marker(self):
        sim = self.simulation(self.gate(7, mount="top-left"))
        self.addCleanup(sim.close)
        self.position_camera(sim)
        with TemporaryDirectory(prefix="apriltag-recording-") as folder:
            recording = Path(folder) / "flight"
            with closing(FlightLog(recording, sim, SCENE)):
                pass
            snapshot = recording / "scene.xml"
            self.assertNotIn("<include", snapshot.read_text(encoding="utf-8"))
            with closing(Simulation(snapshot)) as replay:
                restore_state(replay, read_session(recording)["initial_state"])
                self.assertEqual(self.read_ids(replay), [7])

    def test_invalid_attachment_configurations_are_rejected(self):
        for change in (
            {"marker_id": -1}, {"marker_id": 587}, {"marker_id": True},
            {"size_m": 0}, {"size_m": math.inf}, {"mount": "center"},
        ):
            with self.subTest(change=change), self.assertRaises(ValueError):
                gate = self.gate()
                gate["april_tag"].update(change)
                validate_course([gate])
        with self.assertRaisesRegex(ValueError, "supported on gates"):
            validate_course([{**self.gate(), "kind": "obstacle"}])
