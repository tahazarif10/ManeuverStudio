"""Exercise the actual rendered stream and opt-in stock-client integration."""

import json
from pathlib import Path
from queue import Empty, Queue
import socket
import statistics
import subprocess
import sys
from tempfile import TemporaryFile
import threading
import time
import unittest
from unittest.mock import patch
import xml.etree.ElementTree as ET

from simulation.control.tello_flight import TelloFlight
from simulation.model.apriltag_attachment import AprilTagAttachment
from simulation.model.mjcf import load_scene_tree
from simulation.model.robot_registry import get_robot_model
from simulation.studio_tello import validate_controller
from simulation.tello_sdk import LOOPBACK, VIDEO_PORT, TelloSdk, command_socket
from tests.tello_test_runtime import managed_client
from tests.test_tello_sdk import local_client


def marker_scene(tag_size=0.30):
    scene = load_scene_tree(get_robot_model("ryze_tello").scene_path)
    for marker_id, y in ((42, 0), (7, 3)):
        board = ET.SubElement(scene.find("worldbody"), "body", name=f"tag_{marker_id}",
                              mocap="true", pos=f"1.6 {y} 0")

        def box(name, pos, size, material, decoration=False):
            geom = ET.SubElement(board, "geom", type="box", material=material, contype="0", conaffinity="0",
                                 pos=" ".join(map(str, pos)), size=" ".join(map(str, size)))
            if name is not None:
                geom.set("name", name)

        AprilTagAttachment(marker_id, tag_size, "top-center").add_geometry(
            box, scene.find("asset"), f"printed_{marker_id}", 0, 0, 0.12
        )
    return ET.tostring(scene, encoding="unicode")


class MarkerProbe(TelloSdk):
    def __init__(self, udp, flight):
        super().__init__(udp, flight, djitellopy=True)
        self.cues = Queue()
        self.shown_at = {}
        self.markers = {marker: flight.sim.model.body(f"tag_{marker}").mocapid.item() for marker in (7, 42)}

    def step(self):
        try:
            index, visible = self.cues.get_nowait()
        except Empty:
            pass
        else:
            self.shown_at[index] = time.perf_counter_ns()
            for marker, mocap in self.markers.items():
                self.flight.sim.data.mocap_pos[mocap, 1] = 0 if marker == visible else 3
        super().step()


class TelloVideoTests(unittest.TestCase):
    def test_video_unavailable_keeps_sdk_running(self):
        with patch("simulation.tello_video.import_module", side_effect=ModuleNotFoundError("av")):
            with self.assertLogs("simulation.tello_video", level="ERROR"):
                with local_client() as client, command_socket(0, 8890) as udp, TelloFlight.open() as flight:
                    sdk = TelloSdk(udp, flight)
                    stop = threading.Event()
                    thread = threading.Thread(target=lambda: sdk.serve(stop.is_set), daemon=True)
                    thread.start()
                    try:
                        for request, reply in [
                            (b"command", b"ok"), (b"streamon", b"error video unavailable"),
                            (b"battery?", b"100"), (b"streamoff", b"ok"),
                        ]:
                            client.sendto(request, udp.getsockname())
                            self.assertEqual(client.recv(128), reply)
                    finally:
                        stop.set()
                        thread.join(6)
                    self.assertFalse(thread.is_alive())
                    self.assertFalse(sdk.video.running)

    def test_active_stream_closes_on_worker_shutdown(self):
        validate_controller(True, check_listener_ports=False)
        with local_client() as video, local_client() as client, local_client() as states:
            with command_socket(0, states.getsockname()[1]) as udp, TelloFlight.open() as flight:
                sdk = TelloSdk(udp, flight, states.getsockname()[1], video_port=video.getsockname()[1])
                stop = threading.Event()
                result = []
                thread = threading.Thread(target=lambda: result.append(sdk.serve(stop.is_set)), daemon=True)
                thread.start()
                try:
                    for command in (b"command", b"streamon"):
                        client.settimeout(6)
                        client.sendto(command, udp.getsockname())
                        self.assertEqual(client.recv(128), b"ok")
                    packet, source = video.recvfrom(2048)
                    self.assertEqual(source[0], LOOPBACK)
                    self.assertTrue(packet.startswith(b"\x00\x00\x00\x01"))
                    self.assertLessEqual(len(packet), 1200)
                finally:
                    stop.set()
                    thread.join(7)
                self.assertEqual(result, [True])
                self.assertFalse(sdk.video.running)
                # Datagrams queued before shutdown may still be read. They must stop arriving.
                video.setblocking(False)
                deadline = time.monotonic() + 1
                while time.monotonic() < deadline:
                    try:
                        video.recv(2048)
                    except BlockingIOError:
                        break
                else:
                    self.fail("Video did not stop")
                video.settimeout(0.25)
                with self.assertRaises(socket.timeout):
                    video.recv(2048)

    def test_stock_decoder_restarts_and_detects_rendered_tags(self):
        validate_controller(True, check_listener_ports=False)
        client_script = Path(__file__).with_name("tello_djitellopy_video_client.py")
        with command_socket(0, 8890) as udp, TelloFlight.open(scene_xml=marker_scene()) as flight:
            sdk = MarkerProbe(udp, flight)
            stop = threading.Event()
            completion = []
            worker = threading.Thread(target=lambda: completion.append(sdk.serve(stop.is_set)), daemon=True)
            worker.start()
            try:
                profiles, detected, result = self.run_client(client_script, udp.getsockname()[1], sdk)
            finally:
                stop.set()
                worker.join(7)
            self.assertEqual(completion, [True])
            self.assertFalse(sdk.video.running)

        self.assertEqual(result["tags"], [7, 42, 7, 42, 7, 42, 7])
        self.assertGreater(result["fps"], 12)
        self.assertLess(result["fps"], 36)
        latency = [(detected[i] - sdk.shown_at[i]) / 1e6 for i in sorted(detected)]
        self.assertEqual(len(latency), 7)
        self.assertTrue(all(0 <= ms < 1500 for ms in latency))
        for mode in ("baseline", "stream"):
            start_wall, start_sim, start_cpu = profiles[f"{mode}_start"]
            end_wall, end_sim, end_cpu = profiles[f"{mode}_end"]
            elapsed = end_wall - start_wall
            ratio = (end_sim - start_sim) / elapsed
            print(f"\n{mode}: {ratio:.3f}x real time, {100 * (end_cpu - start_cpu) / elapsed:.1f}% of one CPU core",
                  flush=True)
            self.assertGreater(ratio, 0.85)
        print(f"\nVideo: {result['fps']:.2f} FPS, first frames "
              f"{[round(t, 3) for t in result['first_frame_s']]} s, "
              f"scene change latency median {statistics.median(latency):.1f} ms, "
              f"range {min(latency):.1f}–{max(latency):.1f} ms, "
              f"tag shifted {result['tag_shift_px']} px at {result['hover_cm']} cm hover", flush=True)

    def run_client(self, script, command_port, sdk):
        messages = Queue()
        profiles = {}
        detected = {}
        result = None
        child_pid = None
        with TemporaryFile(mode="w+t", encoding="utf-8") as stderr:
            with subprocess.Popen(
                managed_client(script, command_port, VIDEO_PORT),
                text=True, stdout=subprocess.PIPE, stderr=stderr,
            ) as child:
                def read_messages():
                    assert child.stdout is not None
                    for line in child.stdout:
                        messages.put(line)
                    messages.put(None)

                reader = threading.Thread(target=read_messages, daemon=True)
                reader.start()
                try:
                    deadline = time.monotonic() + 50
                    while (line := messages.get(timeout=max(0.0, deadline - time.monotonic()))) is not None:
                        message = json.loads(line)
                        if "pid" in message:
                            child_pid = message["pid"]
                        elif "profile" in message:
                            profiles[message["profile"]] = (
                                time.perf_counter(), sdk.flight.time, time.process_time(),
                            )
                            if sys.platform == "win32" and message["profile"] == "stream_start":
                                sockets = subprocess.check_output(["netstat", "-ano", "-p", "UDP"], text=True)
                                bindings = [row.split()[1] for row in sockets.splitlines()
                                            if row.split() and row.split()[-1] == str(child_pid)
                                            and row.split()[0] == "UDP"]
                                self.assertIn(f"{LOOPBACK}:{VIDEO_PORT}", bindings)
                                self.assertTrue(all(binding.startswith(f"{LOOPBACK}:") for binding in bindings))
                        elif "cue" in message:
                            sdk.cues.put((message["cue"], message["expected"]))
                        elif "detected" in message:
                            detected[message["detected"]] = message["ns"]
                        else:
                            result = message["result"]
                    child.wait(timeout=3)
                finally:
                    if child.poll() is None:
                        child.kill()
                        child.wait(timeout=5)
                    reader.join(timeout=3)
                stderr.seek(0)
                self.assertEqual(child.returncode, 0, stderr.read())
                self.assertIsNotNone(result)
                return profiles, detected, result
