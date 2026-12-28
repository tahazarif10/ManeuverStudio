"""SIL2 header, bounded binary writes, and real native camera acceptance."""

from contextlib import closing
from io import BytesIO
import os
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
from threading import Thread
import time
import unittest
from unittest.mock import patch

import cv2
import mujoco
import numpy as np

from simulation.model.course import build_scene
from simulation.control.flight_control import RotorControlInput
from main import SCENE, Simulation
from simulation.control.native_sil import CameraSample, ForwardCameraStream, NativeController, encode_camera_request
from tests.native_test_compiler import find_gxx


GXX = find_gxx("MANEUVER_NATIVE_CAMERA_GXX")
SOURCE = SCENE.parent / "examples" / "native_sil_camera.cpp"
INPUT = RotorControlInput(0.0, None, None)


class NativeCameraProtocolTests(unittest.TestCase):
    def test_metadata_distinguishes_new_missing_and_unscheduled_frames(self):
        pixels = np.arange(30, dtype=np.uint8).reshape(2, 5, 3)[:, ::2, :]
        header, payload = encode_camera_request(0, INPUT, CameraSample(0, pixels))
        self.assertEqual(header.split()[-7:], b"2 0 3 2 9 BGR8 18".split())
        self.assertEqual(bytes(payload), pixels.tobytes())
        for sample, suffix in ((None, b"0 - 0 0 0 - 0"), (CameraSample(0, None), b"1 0 0 0 0 - 0")):
            with self.subTest(sample=sample):
                header, payload = encode_camera_request(0, INPUT, sample)
                self.assertTrue(header.startswith(b"SIL2 0 "))
                self.assertEqual(header.split()[-7:], suffix.split())
                self.assertIsNone(payload)

    def test_frame_validation_rejects_wrong_type_size_and_timestamp(self):
        for pixels in (np.zeros((0, 5, 3), np.uint8), np.zeros((1, 1921, 3), np.uint8),
                       np.zeros((1, 1, 4), np.uint8), np.zeros((1, 1, 3), np.float32)):
            with self.subTest(shape=pixels.shape, dtype=pixels.dtype):
                with self.assertRaisesRegex(ValueError, "bounded BGR8"):
                    encode_camera_request(0, INPUT, CameraSample(0, pixels))
        with self.assertRaisesRegex(ValueError, "match the control tick"):
            encode_camera_request(0, INPUT, CameraSample(0.04, None))

    def test_blocked_binary_write_times_out_and_latches_zero(self):
        launch = subprocess.Popen

        def launch_sleeper(_command, **options):
            return launch([sys.executable, "-B", "-c", "import time; time.sleep(30)"], **options)

        with patch("simulation.control.native_sil.subprocess.Popen", side_effect=launch_sleeper):
            native = NativeController(sys.executable, timeout_s=0.2)
        with native:
            native.camera_source = lambda t: CameraSample(t, np.zeros((480, 640, 3), np.uint8))
            started = time.monotonic()
            self.assertEqual(native.rotor_commands(INPUT), (0, 0, 0, 0))
            self.assertLess(time.monotonic() - started, 3)
            self.assertIn("timed out", native.failure)
            self.assertIsNotNone(native._process.poll())
            self.assertEqual(native.rotor_commands(INPUT), (0, 0, 0, 0))


@unittest.skipUnless(GXX, "set MANEUVER_NATIVE_CAMERA_GXX to test the compiled C++ receiver")
class NativeCameraRenderingTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        scratch = Path(cls.enterClassContext(TemporaryDirectory(prefix="native-camera-")))
        cls.executable = scratch / ("camera.exe" if os.name == "nt" else "camera")
        result = subprocess.run(
            [GXX, "-std=c++17", "-O2", "-Wall", "-Wextra", "-Wpedantic", "-static",
             str(SOURCE), "-o", str(cls.executable)], cwd=scratch,
            capture_output=True, text=True, timeout=45,
        )
        if result.returncode:
            raise RuntimeError(result.stderr)

    def test_cpp_receiver_rejects_invalid_stride_and_truncated_payload(self):
        pixels = np.zeros((5, 8, 3), np.uint8)
        header, payload = encode_camera_request(0, INPUT, CameraSample(0, pixels))
        for data in (header.replace(b"8 5 24 BGR8", b"8 5 23 BGR8") + bytes(payload),
                     header + bytes(payload)[:-1]):
            with self.subTest(data_length=len(data)):
                result = subprocess.run([str(self.executable)], input=data, capture_output=True, timeout=5)
                self.assertEqual(result.returncode, 2)
                self.assertEqual(result.stdout, b"")

    def test_compiled_receiver_obtains_exact_rendered_pixels_and_apriltag(self):
        launch = subprocess.Popen
        audit = []

        def launch_audited(command, **options):
            options["stderr"] = subprocess.PIPE
            return launch(command, env=dict(os.environ, MANEUVER_SIL_CAMERA_AUDIT="1"), **options)

        with patch("simulation.control.native_sil.subprocess.Popen", side_effect=launch_audited):
            native = NativeController(self.executable, timeout_s=2)

        def read_audit(pipe):
            with pipe:
                audit.append(pipe.read())

        reader = Thread(target=read_audit, args=(native._process.stderr,), daemon=True)
        reader.start()
        gate = {"kind": "gate", "x": 2.2, "y": 0, "z": 1.65,
                "april_tag": {"marker_id": 42, "size_m": 0.32, "mount": "top-center"}}
        with native, closing(Simulation(
                scene_xml=build_scene(SCENE, [gate]), mission=native, low_level_control=True)) as sim:
            sim.data.qpos[2] = 1.65
            sim.scenario = {"camera_dropout": {"start_s": 0.04, "end_s": 0.08}}
            mujoco.mj_forward(sim.model, sim.data)
            rendered = sim.frame(sim.forward_camera_id)
            stream = ForwardCameraStream(sim, 25)
            native.camera_source = stream
            for _ in range(17):
                sim.step()
            self.assertIsNone(native.failure)
            last_rendered = stream.rendered
        reader.join(timeout=3)
        self.assertFalse(reader.is_alive())

        packets = BytesIO(audit[0])
        actual = []
        for tick in range(17):
            fields = packets.readline().split()
            self.assertEqual(fields[:2], [b"SIL2", str(tick).encode("ascii")])
            status, timestamp, width, height, stride, pixel_format, size = fields[-7:]
            if tick in (0, 16):
                self.assertEqual(status, b"2")
                self.assertAlmostEqual(float(timestamp), tick * 0.005)
                self.assertEqual((int(width), int(height), int(stride), pixel_format),
                                 (640, 480, 1920, b"BGR8"))
                self.assertEqual(int(size), 921600)
                actual.append(packets.read(int(size)))
            elif tick == 8:
                self.assertEqual(status, b"1")
                self.assertAlmostEqual(float(timestamp), 0.04)
                self.assertEqual(int(size), 0)
            else:
                self.assertEqual((status, timestamp, int(size)), (b"0", b"-", 0))
        self.assertEqual(packets.read(), b"")
        self.assertEqual(actual, [rendered.tobytes(), last_rendered.tobytes()])
        received = np.frombuffer(actual[0], dtype=np.uint8).reshape(rendered.shape)
        detector = cv2.aruco.ArucoDetector(
            cv2.aruco.getPredefinedDictionary(cv2.aruco.DICT_APRILTAG_36h11))
        _, ids, _ = detector.detectMarkers(received)
        self.assertIsNotNone(ids)
        self.assertEqual(ids.flatten().tolist(), [42])
        print("SIL2 at 25 Hz: 2 × 921600 bytes identical, one unavailable sample, 14 unscheduled ticks; "
              "OpenCV detected tag36h11 ID 42 from received pixels.", flush=True)
