"""Run the original test controllers on Windows with managed Python and native HighGUI."""

import argparse
import ctypes
from ctypes import wintypes
import json
import math
import os
from pathlib import Path
from queue import Empty, Queue
import re
import subprocess
import sys
import threading
import time
import xml.etree.ElementTree as ET

import numpy as np

from simulation.control.tello_flight import TelloFlight
from simulation.model.apriltag_attachment import AprilTagAttachment
from simulation.model.course import build_scene, validate_course
from simulation.model.mjcf import load_scene_tree
from simulation.model.robot_registry import get_robot_model
from simulation.control.managed_python import command as managed_command
from simulation.studio_tello import validate_controller
from simulation.tello_sdk import LOOPBACK, STATE_PORT, VIDEO_PORT, TelloSdk, command_socket


ROOT = Path(__file__).resolve().parents[1]
FIXTURES = Path(__file__).resolve().parent / "fixtures/tello_rc"
TAG_CENTER = (1.06, 0.12, 0.215)
TAG_SIZE = 0.16


def scene_for(script):
    scene = get_robot_model("ryze_tello").scene_path
    if script == "red_gate":
        course = validate_course([{
            "kind": "gate", "x": 1.65, "y": 0.18, "z": 0.33, "opening_width_m": 0.8,
            "opening_height_m": 0.48, "frame_color": "#FF0000",
        }])
        return build_scene(scene, course, world_preset="empty")

    tree = load_scene_tree(scene)
    world = tree.find("worldbody")
    x, y, z = TAG_CENTER
    board = ET.SubElement(world, "body", name="tag_stand", pos=f"{x} {y} {z}")
    ET.SubElement(board, "geom", name="tag_stand_foot", type="box", pos="0.05 0 -0.21",
                  size="0.07 0.08 0.005", rgba="0.18 0.20 0.22 1")
    ET.SubElement(board, "geom", name="tag_stand_post", type="box", pos="0.01 0 -0.11",
                  size="0.006 0.012 0.10", rgba="0.18 0.20 0.22 1")

    def box(name, pos, size, material, decoration=False):
        geom = ET.SubElement(board, "geom", type="box", material=material,
                             pos=" ".join(map(str, pos)), size=" ".join(map(str, size)))
        if name is not None:
            geom.set("name", name)
        if decoration:
            geom.set("contype", "0")
            geom.set("conaffinity", "0")

    AprilTagAttachment(42, TAG_SIZE, "top-center").add_geometry(
        box, tree.find("asset"), "target_tag", 0, 0, -0.10
    )
    return ET.tostring(tree, encoding="unicode")


class Probe(TelloSdk):
    def __init__(self, udp, flight):
        super().__init__(udp, flight, djitellopy=True)
        self.commands = []
        self.rc_commands = 0
        self.rc_axes = set()

    def handle(self, payload, peer):
        response = super().handle(payload, peer)
        decoded = payload.decode("ascii").split()
        if decoded:
            command = decoded[0]
            if command == "rc":
                self.rc_commands += 1
                self.rc_axes.update(index for index, value in enumerate(decoded[1:]) if int(value))
            else:
                camera = self.flight.sim.data.cam_xpos[self.flight.sim.forward_camera_id]
                self.commands.append({
                    "command": " ".join(decoded), "sim_s": self.flight.time,
                    "position": self.flight.position.tolist(), "camera": camera.tolist(),
                    "yaw_deg": math.degrees(self.flight.yaw),
                })
        return response


def controller_windows(pid):
    user32 = ctypes.windll.user32
    callback_type = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)
    windows = {}

    @callback_type
    def visit(hwnd, _):
        owner = wintypes.DWORD()
        user32.GetWindowThreadProcessId(hwnd, ctypes.byref(owner))
        if owner.value == pid and user32.IsWindowVisible(hwnd):
            title = ctypes.create_unicode_buffer(256)
            user32.GetWindowTextW(hwnd, title, len(title))
            windows[title.value] = hwnd
        return True

    user32.EnumWindows(visit, 0)
    return windows


def press_q(hwnd):
    user32 = ctypes.windll.user32
    callback_type = ctypes.WINFUNCTYPE(wintypes.BOOL, wintypes.HWND, wintypes.LPARAM)

    @callback_type
    def post(child, _):
        user32.PostMessageW(child, 0x0102, ord("q"), 1)  # WM_CHAR read by HighGUI waitKey
        return True

    post(hwnd, 0)
    user32.EnumChildWindows(hwnd, post, 0)


def verify_bindings(pid):
    listing = subprocess.check_output(["netstat.exe", "-ano", "-p", "UDP"], text=True, timeout=5)
    bindings = [fields[1] for line in listing.splitlines() if (fields := line.split())
                and fields[0] == "UDP" and fields[-1] == str(pid)]
    expected = {f"{LOOPBACK}:{port}" for port in (8889, STATE_PORT, VIDEO_PORT)}
    if not expected.issubset(bindings) or any(not item.startswith(f"{LOOPBACK}:") for item in bindings):
        raise AssertionError(f"Controller sockets were not all bound to loopback: {bindings}")


def run_controller(script, python, log_path, sdk):
    env = os.environ.copy()
    env.pop("PYTHONPATH", None)
    env.pop("MANEUVER_STUDIO_TELLO_PACKAGES", None)
    env.pop("MANEUVER_STUDIO_CONTROLLER_DISPLAY", None)
    env.update(MANEUVER_TELLO_HOST=LOOPBACK, MANEUVER_TELLO_VIDEO_PORT=str(VIDEO_PORT),
               MANEUVER_TELLO_COMMAND_PORT=str(sdk.udp.getsockname()[1]))
    command = managed_command("sdk", FIXTURES / f"{script}.py")
    if Path(command[0]).resolve() != python:
        raise ValueError(f"Use the managed controller interpreter at {command[0]}")
    messages = Queue()
    pid = None
    observed_windows = False
    red_center = None
    latest_error = None
    detected_errors = []
    timeout = time.monotonic() + 55
    with log_path.open("w", encoding="utf-8") as log, subprocess.Popen(
        command, cwd=ROOT, env=env, stdin=subprocess.DEVNULL,
        stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, encoding="utf-8",
    ) as child:
        def collect_lines():
            for line in child.stdout:
                messages.put(line)
            messages.put(None)

        reader = threading.Thread(target=collect_lines, daemon=True)
        reader.start()
        try:
            while time.monotonic() < timeout:
                try:
                    line = messages.get(timeout=0.1)
                except Empty:
                    continue
                if line is None:
                    break
                log.write(line)
                log.flush()
                if line.startswith("Controller PID:"):
                    pid = int(line.split(":")[1])
                if match := re.search(r"Gate: \((\d+), (\d+)\)", line):
                    red_center = tuple(map(int, match.groups()))
                if match := re.search(r"error_x=(-?\d+)  error_y=(-?\d+)", line):
                    latest_error = tuple(map(int, match.groups()))
                    detected_errors.append(latest_error)
                if pid and not observed_windows and (red_center or latest_error):
                    windows = controller_windows(pid)
                    if script == "red_gate" and {"Frame", "Mask"}.issubset(windows):
                        verify_bindings(pid)
                        observed_windows = True
                        press_q(windows["Frame"])
                    elif script == "apriltag" and "frame" in windows:
                        verify_bindings(pid)
                        observed_windows = True
            else:
                raise TimeoutError(f"{script} exceeded its wall-clock deadline. See {log_path}")
            if child.wait(timeout=5) or not observed_windows:
                raise AssertionError(f"{script} failed or did not show its OpenCV windows. See {log_path}")
        finally:
            if child.poll() is None:
                # The venv executable can be a Windows redirector. Reap its controller too.
                subprocess.run(["taskkill.exe", "/PID", str(child.pid), "/T", "/F"],
                               capture_output=True, timeout=5, check=False)
                if child.poll() is None:
                    child.kill()
                child.wait(timeout=5)
            reader.join(3)

    output = log_path.read_text(encoding="utf-8")
    measures = {"script": script, "imshow": observed_windows, "all_sockets_loopback": True}
    if script == "red_gate":
        assert red_center and "Response streamoff: 'ok'" in output, output[-1500:]
        measures.update(gate_px=red_center, frame_center_px=(320, 240), exited_with_q=True)
    else:
        distance = re.search(r"Distance to gate: (\d+\.\d+) cm", output)
        movement = re.search(r"Moving forward: (\d+) cm", output)
        assert distance and movement and "Response land: 'ok'" in output and "Response streamoff: 'ok'" in output
        assert sdk.rc_commands and detected_errors and any(max(map(abs, e)) > 20 for e in detected_errors)
        centred = next(cmd for cmd in sdk.commands if cmd["command"] == "up 30")
        camera_distance = float(np.linalg.norm(np.asarray(centred["camera"]) - TAG_CENTER)) * 100
        measures.update(first_error_px=detected_errors[0], final_error_px=latest_error,
                        pupil_detections=len(detected_errors), rc_datagrams=sdk.rc_commands,
                        nonzero_rc_axes=sorted(sdk.rc_axes), reported_distance_cm=float(distance[1]),
                        ground_truth_distance_cm=camera_distance, commanded_forward_cm=int(movement[1]),
                        landed_sim_s=sdk.flight.time, landed_position_m=sdk.flight.position.tolist())
    return measures


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--controller-python", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--script", choices=("red_gate", "apriltag"), action="append")
    args = parser.parse_args()
    if sys.platform != "win32":
        parser.error("this acceptance harness requires Windows HighGUI")
    validate_controller(True)
    args.output.mkdir(parents=True, exist_ok=True)
    for script in args.script or ("red_gate", "apriltag"):
        stop = threading.Event()
        finished = []
        with command_socket(0, STATE_PORT) as udp, TelloFlight.open(scene_xml=scene_for(script)) as flight:
            sdk = Probe(udp, flight)
            thread = threading.Thread(target=lambda: finished.append(sdk.serve(stop.is_set)), daemon=True)
            thread.start()
            try:
                result = run_controller(script, args.controller_python.resolve(),
                                        args.output / f"{script}.log", sdk)
            finally:
                stop.set()
                thread.join(14)
            if thread.is_alive() or finished != [True] or flight.landing_state != "Landed":
                raise AssertionError("SDK worker failed to shut down with the aircraft landed")
            result["commands"] = sdk.commands
            (args.output / f"{script}.json").write_text(json.dumps(result, indent=2), encoding="utf-8")
            print(json.dumps({key: value for key, value in result.items() if key != "commands"}), flush=True)


if __name__ == "__main__":
    main()
