"""Windows managed controller cleanup on exit and callback failure."""

import ctypes
from ctypes import wintypes
from pathlib import Path
import sys
from tempfile import TemporaryDirectory
import unittest

from simulation.control.python_mission import managed_mission
from simulation.studio_tello import controller_process
from simulation.tello_sdk import STATE_PORT, command_socket


START_CHILD = """
import os
from pathlib import Path
import subprocess
import sys
import time

def start_child():
    child = subprocess.Popen(
        [sys.executable, "-I", "-B", "-c", "import time; time.sleep(45)"],
        stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
    )
    Path(__file__).with_suffix(".pid").write_text(str(child.pid), encoding="ascii")
"""

MISSION = """
class Mission:
    horizontal_velocity_target = [0, 0]
    height_target = 0
    landing_state = "Landed"

    def advance(self, _):
"""


@unittest.skipUnless(sys.platform == "win32", "managed process-tree cleanup uses Windows jobs")
class ControllerLifecycleTests(unittest.TestCase):
    def fixture(self, code):
        folder = Path(self.enterContext(TemporaryDirectory(prefix="controller-lifecycle-")))
        source = folder / "controller.py"
        source.write_text(START_CHILD + code, encoding="utf-8")
        self.addCleanup(self.assert_child_exited, source.with_suffix(".pid"))
        return source

    def assert_child_exited(self, path):
        pid = int(path.read_text(encoding="ascii"))
        kernel = ctypes.WinDLL("kernel32", use_last_error=True)
        kernel.OpenProcess.argtypes = (wintypes.DWORD, wintypes.BOOL, wintypes.DWORD)
        kernel.OpenProcess.restype = wintypes.HANDLE
        kernel.WaitForSingleObject.argtypes = (wintypes.HANDLE, wintypes.DWORD)
        kernel.WaitForSingleObject.restype = wintypes.DWORD
        kernel.TerminateProcess.argtypes = (wintypes.HANDLE, wintypes.UINT)
        kernel.CloseHandle.argtypes = (wintypes.HANDLE,)
        handle = kernel.OpenProcess(0x00100001, False, pid)  # SYNCHRONIZE | PROCESS_TERMINATE
        if not handle:
            self.assertEqual(ctypes.get_last_error(), 87)  # No process with this PID.
            return
        try:
            result = kernel.WaitForSingleObject(handle, 2000)
            if result == 258:  # WAIT_TIMEOUT
                kernel.TerminateProcess(handle, 1)
                kernel.WaitForSingleObject(handle, 5000)
            self.assertEqual(result, 0, f"Controller descendant {pid} survived")
        finally:
            kernel.CloseHandle(handle)

    def test_mission_crash_reaps_descendants(self):
        source = self.fixture(MISSION + "        start_child()\n        os._exit(23)\n")
        with self.assertRaisesRegex(RuntimeError, "Mission exited"), managed_mission(source) as mission:
            mission.advance(.005)
        self.assert_mission_restarts(source.parent)

    def test_mission_timeout_reaps_descendants(self):
        source = self.fixture(MISSION + "        start_child()\n        time.sleep(40)\n")
        with self.assertRaisesRegex(RuntimeError, "callback timed out"), managed_mission(source) as mission:
            mission.advance(.005)
        self.assert_mission_restarts(source.parent)

    def assert_mission_restarts(self, folder):
        source = folder / "restart.py"
        source.write_text(MISSION + "        return 42\n", encoding="utf-8")
        with managed_mission(source) as mission:
            self.assertEqual(mission.advance(.005), 42)

    def test_clean_sdk_exit_reaps_descendants(self):
        source = self.fixture("start_child()\n")
        with command_socket(0, STATE_PORT) as udp, controller_process(source, udp, False) as child:
            self.assertEqual(child.wait(timeout=10), 0)

    def test_forced_worker_exit_reaps_only_its_session(self):
        import subprocess
        import time

        root = Path(__file__).resolve().parents[1]
        with TemporaryDirectory(prefix="worker-ownership-") as directory:
            source = Path(directory) / "controller.py"
            source.write_text(START_CHILD + """
start_child()
ready = Path(__file__).with_suffix(".ready")
ready.write_text(str(os.getpid()), encoding="ascii")
ready.rename(ready.with_suffix(".owner"))
time.sleep(45)
""", encoding="utf-8")
            # Same interpreter as the worker, deliberately outside its job.
            unrelated = subprocess.Popen([sys.executable, "-B", "-c", "import time; time.sleep(45)"])
            try:
                with subprocess.Popen([sys.executable, "-B", str(root / "studio_worker.py"),
                                       "--mission", str(source), "--steps", "8"],
                                      stdout=subprocess.DEVNULL, stderr=subprocess.PIPE) as worker:
                    try:
                        deadline = time.monotonic() + 12
                        while not source.with_suffix(".owner").exists():
                            if worker.poll() is not None:
                                self.fail(worker.stderr.read().decode(errors="replace"))
                            self.assertLess(time.monotonic(), deadline, "Controller did not start")
                            time.sleep(.02)
                        self.assertIsNone(worker.poll())
                        worker.kill()  # Only the worker handle, no tree traversal.
                        worker.wait(timeout=5)
                        self.assert_child_exited(source.with_suffix(".owner"))
                        self.assert_child_exited(source.with_suffix(".pid"))
                        self.assertIsNone(unrelated.poll())
                    finally:
                        if worker.poll() is None:
                            worker.kill()
                            worker.wait(timeout=5)
            finally:
                unrelated.kill()
                unrelated.wait(timeout=5)
