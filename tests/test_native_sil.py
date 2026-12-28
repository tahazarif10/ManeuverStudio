"""SIL protocol validation, subprocess failures, and cleanup."""

import subprocess
import sys
import time
import unittest
from unittest.mock import patch

from simulation.control.flight_control import RotorControlInput
from simulation.control.native_sil import NativeController, decode_response, encode_request
from simulation.control.virtual_sensors import ImuSample, RangeSample


INPUT = RotorControlInput(0.02, ImuSample(0.01, 100, True, (0, 0, 9.81), (1, 2, 3)),
                          RangeSample(0.02, 200, True, 1.5))


class NativeSilTests(unittest.TestCase):
    def controller(self, program, timeout_s=1):
        launch = subprocess.Popen

        def launch_helper(_command, **options):
            return launch([sys.executable, "-B", "-u", "-c", program], **options)

        with patch("simulation.control.native_sil.subprocess.Popen", side_effect=launch_helper):
            controller = NativeController(sys.executable, timeout_s)
        self.addCleanup(controller.close)
        return controller

    def test_request_carries_only_timestamped_sensor_measurements(self):
        fields = encode_request(3, INPUT).split()
        self.assertEqual(fields[:5], [b"SIL1", b"3", b"0.02", b"2", b"0.01"])
        self.assertEqual([float(value) for value in fields[5:11]], [0, 0, 9.81, 1, 2, 3])
        self.assertEqual(fields[11:], [b"2", b"0.02", b"1.5"])
        missing = RotorControlInput(0, None, RangeSample(0, 200, False, None))
        self.assertEqual(encode_request(0, missing).split(), b"SIL1 0 0 0 - - - - - - - 1 0 -".split())
        with self.assertRaisesRegex(ValueError, "sensor time"):
            encode_request(0, RotorControlInput(0, INPUT.imu, None))

    def test_rejects_malformed_nonfinite_oversized_or_unmatched_outputs(self):
        for line in (
            b"SIL2 0 1 2 3 4\n", b"SIL1 1 1 2 3 4\n", b"SIL1 0 1 2 3\n",
            b"SIL1 0 1 2 nan 4\n", b"SIL1 0 1 2 1e999 4\n", b"SIL1 0 1 2 3 4",
            b"SIL1 0 1_0 2 3 4\n", b"SIL1 0 " + b"1" * 256 + b" 2 3 4\n",
        ):
            with self.subTest(line=line), self.assertRaises(ValueError):
                decode_response(line, 0)
        self.assertEqual(decode_response(b"SIL1 0 1 2e0 3.0 4\r\n", 0), (1, 2, 3, 4))

    def test_process_round_trip_and_normal_cleanup(self):
        native = self.controller(
            "import sys\n"
            "for line in sys.stdin:\n"
            "    parts = line.split()\n"
            "    assert parts[0] == 'SIL1' and float(parts[-1]) == 1.5\n"
            "    print('SIL1', parts[1], '1 2 3 4', flush=True)\n"
        )
        with native:
            self.assertEqual(native.rotor_commands(INPUT), (1, 2, 3, 4))
            self.assertEqual(native.rotor_commands(INPUT), (1, 2, 3, 4))
        self.assertIsNotNone(native._process.poll())

    def test_crash_timeout_and_protocol_error_latch_zero_and_reap_child(self):
        for program in (
            "import os,sys; sys.stdin.readline(); os._exit(3)",
            "import sys,time; sys.stdin.readline(); time.sleep(30)",
            "import sys,time; sys.stdin.readline(); print('SIL1 99 1 1 1 1',flush=True); time.sleep(30)",
        ):
            with self.subTest(program=program):
                native = self.controller(program, timeout_s=0.3)
                started = time.monotonic()
                self.assertEqual(native.rotor_commands(INPUT), (0, 0, 0, 0))
                self.assertLess(time.monotonic() - started, 3)
                self.assertIsNotNone(native.failure)
                self.assertIsNotNone(native._process.poll())
                self.assertEqual(native.rotor_commands(INPUT), (0, 0, 0, 0))
