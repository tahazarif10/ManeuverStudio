from contextlib import contextmanager
import json
import math
from pathlib import Path
import select
import socket
import subprocess
import threading
import unittest

import numpy as np

from simulation.tello_sdk import COMMAND_PORT, LOOPBACK, STATE_PORT, TelloFlight, TelloSdk, command_socket
from tests.tello_test_runtime import managed_client


@contextmanager
def local_client(port=0):
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp:
        udp.bind((LOOPBACK, port))
        udp.settimeout(1.0)
        yield udp


def receive(udp):
    return udp.recv(512).decode("ascii")


class TelloSdkTests(unittest.TestCase):
    def test_flip_contact_after_clearance_cuts_motors(self):
        from simulation.model.course import build_scene
        from simulation.model.robot_registry import get_robot_model

        scene = build_scene(get_robot_model("ryze_tello").scene_path, [])
        obstacle = ('<body mocap="true" pos="3 0 2"><geom type="box" size=".04 .04 .04"/>'
                    '</body>')
        with TelloFlight.open(scene_xml=scene.replace("</worldbody>", obstacle + "</worldbody>")) as flight:
            for command, distance in (("takeoff", 0), ("up", 63)):
                self.assertIsNone(flight.begin(command, distance))
                for _ in range(1600):
                    reply = flight.step()
                    if reply:
                        break
                self.assertEqual(reply, "ok")
            self.assertIsNone(flight.begin_flip("f", 100))
            flight.sim.data.mocap_pos[0] = flight.position + [0, 0, .16]
            for _ in range(400):
                reply = flight.step()
                if reply:
                    break
            self.assertEqual(reply, "error flip collision")
            self.assertTrue(flight.emergency_latched)
            self.assertFalse(flight.sim.data.ctrl.any())

    def test_horizontal_move_braking_and_completion(self):
        for speed, cm, direction in ((50, 50, "forward"), (80, 100, "forward"),
                                     (90, 100, "forward"), (100, 100, "forward"),
                                     (100, 100, "back"), (100, 100, "left"), (100, 100, "right")):
            with self.subTest(speed=speed, direction=direction), self.endpoint() as (worker, client, _):
                self.immediate(worker, client, "command", "ok")
                self.complete_motion(worker, client, "takeoff")
                self.immediate(worker, client, f"speed {speed}", "ok")
                flight = worker.flight
                start = flight.position.copy()
                self.request(worker, client, f"{direction} {cm}")
                goal = flight.goal.copy()
                axis = (goal - start) / (cm / 100)
                end = flight.time + 8
                while worker.pending and flight.time < end:
                    worker.step()
                    self.assertLessEqual((flight.position - goal) @ axis, .025)
                self.assertIsNone(worker.pending)
                self.assertEqual(receive(client), "ok")
                self.assertEqual(flight.landing_state, "Hovering")
                self.assertLessEqual(np.linalg.norm(flight.position - goal), .012)

    @contextmanager
    def endpoint(self, *, command_port=0, state_port=0, djitellopy=False):
        with local_client(state_port) as states, local_client() as client:
            state_port = states.getsockname()[1]
            with command_socket(command_port, state_port) as udp, TelloFlight.open() as flight:
                worker = TelloSdk(udp, flight, state_port, clock=lambda: flight.time, djitellopy=djitellopy)
                yield worker, client, states

    def request(self, worker, client, message):
        client.sendto(message.encode("ascii"), worker.udp.getsockname())
        self.assertTrue(select.select([worker.udp], [], [], 1.0)[0])
        worker.receive()

    def immediate(self, worker, client, message, response):
        self.request(worker, client, message)
        self.assertEqual(receive(client), response)

    def complete_motion(self, worker, client, message, timeout_s=50):
        self.request(worker, client, message)
        self.assertIsNotNone(worker.pending)
        self.assertFalse(select.select([client], [], [], 0)[0])
        start = worker.flight.time
        while worker.pending is not None and worker.flight.time - start < timeout_s:
            worker.step()
        self.assertIsNone(worker.pending)
        self.assertEqual(receive(client), "ok")

    def test_rc_body_axes_zero_packet_and_discrete_transitions(self):
        with self.endpoint() as (worker, client, _):
            self.immediate(worker, client, "command", "ok")
            self.complete_motion(worker, client, "takeoff")
            self.complete_motion(worker, client, "down 45")
            self.complete_motion(worker, client, "cw 90")
            flight = worker.flight
            self.immediate(worker, client, "rc 0 0 0", "error invalid rc channels")
            self.immediate(worker, client, "rc 0 0 0 -101", "error argument out of range")
            start = flight.position.copy()
            for _ in range(16):
                self.immediate(worker, client, "rc 25 25 50 -30", "ok")
                for _ in range(20):
                    worker.step()
            self.assertLess(flight.position[0], start[0] - 0.1)
            self.assertLess(flight.position[1], start[1] - 0.1)
            self.assertGreater(flight.position[2], start[2] + 0.1)
            self.assertGreater(math.degrees(flight.yaw), -80)
            self.immediate(worker, client, "rc 0 0 0 0", "ok")
            self.assertIsNone(flight.rc_velocity)
            self.immediate(worker, client, "rc 0 20 0 0", "ok")
            self.complete_motion(worker, client, "up 30")
            self.assertIsNone(flight.rc_velocity)
            self.immediate(worker, client, "rc 0 20 0 0", "ok")
            self.complete_motion(worker, client, "land")
            self.assertFalse(np.any(flight.sim.data.ctrl))

    def test_rc_stock_client_silence_hold_and_idle_landing(self):
        with self.endpoint(djitellopy=True) as (worker, client, _):
            self.immediate(worker, client, "command", "ok")
            self.request(worker, client, "takeoff")
            self.request(worker, client, "rc 0 100 0 0")
            self.assertFalse(select.select([client], [], [], 0)[0])
            for _ in range(1300):
                if worker.pending is None:
                    break
                worker.step()
            self.assertIsNone(worker.pending)
            self.assertEqual(receive(client), "ok")
            self.request(worker, client, "rc 101 0 0 0")
            self.assertIsNone(worker.rc_deadline)
            initial_height = worker.flight.position[2]
            for _ in range(8):
                self.request(worker, client, "rc -30 20 -20 25")
                for _ in range(20):
                    worker.step()
            self.assertFalse(select.select([client], [], [], 0)[0])
            for _ in range(700):
                worker.step()
            self.assertIsNone(worker.flight.rc_velocity)
            self.assertEqual(worker.flight.landing_state, "Hovering")
            self.assertLess(np.linalg.norm(worker.flight.sim.data.qvel[:3]), .05)
            self.assertLess(math.degrees(worker.flight.yaw), -10)
            self.assertGreater(worker.flight.position[0], .06)
            self.assertGreater(worker.flight.position[1], .09)
            self.assertLess(worker.flight.position[2], initial_height - .03)
            self.immediate(worker, client, "speed?", "60")
            for _ in range(4000):
                worker.step()
            self.assertEqual(worker.flight.landing_state, "Landed")
            self.assertFalse(np.any(worker.flight.sim.data.ctrl))

    def test_routes_validate_and_track_actual_position(self):
        with self.endpoint() as (worker, client, _):
            self.immediate(worker, client, "command", "ok")
            for command, error in (
                ("go 500 20 20 100", "error invalid flight state"),
                ("go 20 20 20 10", "error invalid flight state"),
                ("go 501 20 20 40", "error route coordinates out of range"),
                ("go 20 0 20 40", "error route coordinates out of range"),
                ("go 20 20 20 101", "error argument out of range"),
                ("go 20 20 20 9", "error argument out of range"),
                ("go 20.5 20 20 40", "error invalid route arguments"),
                ("curve 20 20 20 40 40 40 61", "error argument out of range"),
                ("curve 20 20 20 40 40 40 60", "error invalid flight state"),
                ("curve 20 20 20 40 40 40 10", "error invalid flight state"),
                ("curve 20 20 20 40 40 40 9", "error argument out of range"),
                ("curve 20 20 20 40 40 40 40 m1", "error invalid route arguments"),
            ):
                self.immediate(worker, client, command, error)

            self.complete_motion(worker, client, "takeoff")
            self.complete_motion(worker, client, "cw 90")
            flight = worker.flight
            start = flight.position.copy()
            self.immediate(worker, client, "rc 0 20 0 0", "ok")
            self.complete_motion(worker, client, "go 40 20 20 40")
            np.testing.assert_allclose(flight.position - start, [.20, -.40, .20], atol=.02)
            self.assertIsNone(flight.rc_velocity)
            self.immediate(worker, client, "curve 20 20 20 40 40 40 30",
                           "error curve points must define a circle")
            self.immediate(worker, client, "curve 20 20 20 20 40 20 30",
                           "error curve radius outside 0.5-10 m")
            self.immediate(worker, client, "curve 100 100 100 201 200 200 30",
                           "error curve radius outside 0.5-10 m")

            start = flight.position.copy()
            self.request(worker, client, "curve 40 25 20 75 70 30 30")
            route = flight.route
            self.assertIsNotNone(route)
            via = start + [.25, -.40, .20]
            nearest = math.inf
            max_time = flight.time + 15
            while worker.pending is not None and flight.time < max_time:
                worker.step()
                nearest = min(nearest, np.linalg.norm(flight.position - via))
            self.assertEqual(receive(client), "ok")
            self.assertLess(nearest, .10)
            np.testing.assert_allclose(flight.position - start, [.70, -.75, .30], atol=.02)
            self.complete_motion(worker, client, "land")

    def test_route_timeout_lands_without_claiming_completion(self):
        with self.endpoint(djitellopy=True) as (worker, client, _):
            self.immediate(worker, client, "command", "ok")
            self.complete_motion(worker, client, "takeoff")
            self.immediate(worker, client, "go 19 0 0 40", "error route coordinates out of range")
            self.immediate(worker, client, "go 20 0 -500 40", "error height limit")
            # These waypoints clear the floor, but the swept circle dips under it.
            self.immediate(worker, client, "curve 60 0 -34 -60 0 -34 40", "error height limit")
            flight = worker.flight
            self.request(worker, client, "go 500 0 0 100")
            flight.sim.model.actuator_gainprm[:, 0] = 0
            timeout = flight.deadline
            for _ in range(3300):
                worker.step()
            self.assertGreater(flight.time, timeout)
            self.assertEqual(receive(client), "error timeout")
            self.assertIsNone(flight.route)
            self.assertEqual(flight.landing_state, "Landed")
            self.assertFalse(np.any(flight.sim.data.ctrl))

    def test_emergency_cuts_thrust_and_interrupts_pending_motion(self):
        with self.endpoint() as (worker, client, _), local_client() as other:
            self.immediate(worker, client, "emergency", "error sdk mode required")
            self.immediate(worker, client, "command", "ok")
            self.complete_motion(worker, client, "takeoff")
            self.immediate(worker, other, "emergency", "error session in use")
            flight = worker.flight
            self.request(worker, client, "go 40 20 20 40")
            for _ in range(50):
                worker.step()
            altitude = flight.position[2]
            motor_time = flight.flight_time_s
            self.assertTrue(np.all(flight.sim.data.ctrl > 0))
            self.request(worker, client, "emergency")
            self.assertEqual(receive(client), "error interrupted by emergency")
            self.assertEqual(receive(client), "ok")
            self.assertFalse(np.any(flight.sim.data.ctrl))
            self.assertEqual(flight.position[2], altitude)
            self.assertEqual(flight.landing_state, "Emergency")
            self.assertIsNone(flight.route)
            for _ in range(24):
                worker.step()
            self.assertLess(flight.position[2], altitude - .04)
            self.request(worker, client, "acceleration?")
            acceleration = [float(value) for value in receive(client).split()]
            self.assertEqual(len(acceleration), 3)
            self.assertLess(acceleration[2], -900)
            for _ in range(400):
                worker.step()
            self.assertEqual(flight.landing_state, "Stopped")
            self.assertLess(flight.position[2], .035)
            self.assertFalse(np.any(flight.sim.data.ctrl))
            self.assertEqual(flight.flight_time_s, motor_time)
            self.immediate(worker, client, "land", "error invalid flight state")
            self.immediate(worker, client, "takeoff", "error invalid flight state")
            self.immediate(worker, client, "rc 0 30 0 0", "error invalid flight state")

    def test_queued_emergency_wins_when_the_controller_exits(self):
        with self.endpoint(djitellopy=True) as (worker, client, _):
            self.immediate(worker, client, "command", "ok")
            self.complete_motion(worker, client, "takeoff")
            client.sendto(b"forward 50", worker.udp.getsockname())
            client.sendto(b"emergency", worker.udp.getsockname())
            self.assertTrue(select.select([worker.udp], [], [], 1.0)[0])
            self.assertTrue(worker.serve(lambda: True))
            flight = worker.flight
            self.assertTrue(flight.emergency_latched)
            self.assertEqual(flight.landing_state, "Stopped")
            self.assertLess(abs(flight.position[0]), .02)
            self.assertFalse(np.any(flight.sim.data.ctrl))
            self.assertFalse(select.select([client], [], [], 0)[0])

    def test_long_move_survives_client_deadline_and_coalesces_pending_retry(self):
        with self.endpoint() as (worker, client, _):
            self.immediate(worker, client, "command", "ok")
            self.complete_motion(worker, client, "takeoff")
            self.immediate(worker, client, "speed 10", "ok")
            flight = worker.flight
            start = flight.time
            x = flight.position[0]
            self.request(worker, client, "forward 100")
            while flight.time - start < 7:
                worker.step()
            self.assertFalse(select.select([client], [], [], 0)[0])
            self.request(worker, client, "forward 100")
            while worker.pending is not None and flight.time - start < 15:
                worker.step()
            self.assertEqual(receive(client), "ok")
            self.assertIsNone(worker.pending)
            self.assertAlmostEqual(flight.position[0] - x, 1, delta=0.02)
            self.assertFalse(select.select([client], [], [], 0)[0])

    def test_protocol_session_state_and_exclusive_bind(self):
        with (
            self.endpoint(command_port=COMMAND_PORT, state_port=STATE_PORT) as (worker, client, states),
            local_client() as other,
        ):
            address = worker.udp.getsockname()
            self.assertEqual(address, (LOOPBACK, 8889))
            self.assertEqual(states.getsockname(), (LOOPBACK, 8890))
            with self.assertRaisesRegex(OSError, "Cannot bind Tello SDK"):
                with command_socket(address[1], worker.state_port):
                    self.fail("duplicate command socket bound")
            self.immediate(worker, client, "takeoff", "error sdk mode required")
            self.assertFalse(select.select([states], [], [], 0)[0])
            self.immediate(worker, client, "command", "ok")
            self.immediate(worker, other, "command", "error session in use")
            for command, response in [
                ("takeoff now", "error unexpected argument"),
                ("land", "error invalid flight state"),
                ("up 19", "error argument out of range"),
                ("up 500", "error invalid flight state"),
                ("up 501", "error argument out of range"),
                ("down 501", "error argument out of range"),
                ("cw 1", "error invalid flight state"),
                ("cw 3600", "error invalid flight state"),
                ("cw 3601", "error argument out of range"),
                ("ccw 0", "error argument out of range"),
                ("speed 1e2", "error invalid argument"),
                ("speed 9", "error argument out of range"),
                ("speed 10", "ok"), ("speed?", "10"),
                ("speed 100", "ok"), ("speed?", "100"),
                ("speed 101", "error argument out of range"),
                ("speed 80", "ok"), ("speed?", "80"),
                ("battery?", "100"), ("time?", "0"), ("height?", "0"),
                ("tof?", "error tof unavailable"),
                ("rc 0 0 0 0", "error invalid flight state"),
                ("streamon extra", "error unexpected argument"),
                ("streamoff", "ok"),
                ("wifi name password", "error unsupported command"),
                ("temp?", "error temperature unavailable"),
                ("wifi?", "error wifi snr unavailable"),
                ("wifi test password", "error unsupported command"),
                ("flip f", "error flip requires stable hover"),
                ("flip x", "error invalid flip direction"),
                ("emergency extra", "error unexpected argument"),
            ]:
                with self.subTest(command=command):
                    self.immediate(worker, client, command, response)
            worker.step()
            packet, source = states.recvfrom(1024)
            self.assertEqual(source, address)
            fields = dict(pair.split(":") for pair in packet.decode("ascii").strip().strip(";").split(";"))
            self.assertEqual(fields["bat"], "100")
            self.assertEqual(fields["tof"], "-1")
            self.assertNotIn("templ", fields)
            self.assertNotIn("mid", fields)
            for _ in range(3100):
                worker.step()
            self.immediate(worker, other, "command", "ok")

    def test_measured_flight_and_documented_telemetry(self):
        with self.endpoint() as (worker, client, _):
            flight = worker.flight
            self.immediate(worker, client, "command", "ok")
            self.complete_motion(worker, client, "takeoff")
            self.assertAlmostEqual(flight.position[2] - flight.origin_z, 0.60, delta=0.012)
            self.assertTrue(np.all(flight.sim.data.ctrl > 0))
            height = round((flight.position[2] - flight.origin_z) * 100)
            self.immediate(worker, client, "height?", str(height))
            tof = round(flight.sim.range_sample.distance_m * 100)
            self.immediate(worker, client, "tof?", str(tof))
            self.immediate(worker, client, "attitude?", "pitch:0;roll:0;yaw:0")

            self.complete_motion(worker, client, "cw 90")
            self.assertAlmostEqual(math.degrees(flight.yaw), -90.0, delta=0.5)
            for move, delta in [
                ("forward", (0, -0.5, 0)), ("back", (0, 0.5, 0)),
                ("left", (0.5, 0, 0)), ("right", (-0.5, 0, 0)),
                ("up", (0, 0, 0.5)), ("down", (0, 0, -0.5)),
            ]:
                with self.subTest(move=move):
                    start = flight.position.copy()
                    self.complete_motion(worker, client, f"{move} 50")
                    np.testing.assert_allclose(flight.position - start, delta, atol=0.02)
            self.immediate(worker, client, "down 60", "error height limit")
            start = flight.yaw
            self.complete_motion(worker, client, "ccw 450")
            self.assertAlmostEqual(math.degrees(flight.yaw - start), 450.0, delta=0.5)
            self.complete_motion(worker, client, "land")
            self.assertEqual(flight.landing_state, "Landed")
            self.assertLess(flight.position[2], 0.025)
            self.assertFalse(np.any(flight.sim.data.ctrl))

    def test_duplicate_and_motion_timeout_return_single_error(self):
        with self.endpoint() as (worker, client, _):
            self.immediate(worker, client, "command", "ok")
            flight = worker.flight
            flight.sim.model.actuator_gainprm[:, 0] = 0  # Failed rotors, with integration still running.
            self.request(worker, client, "takeoff")
            self.request(worker, client, "takeoff")
            self.assertFalse(select.select([client], [], [], 0)[0])
            for _ in range(1700):
                worker.step()
            self.assertEqual(receive(client), "error timeout")
            self.assertFalse(select.select([client], [], [], 0)[0])
            self.assertIsNone(worker.pending)
            self.assertEqual(flight.landing_state, "Landed")

    def test_idle_watchdog_lands_and_releases_session(self):
        with self.endpoint() as (worker, client, _), local_client() as other:
            self.immediate(worker, client, "command", "ok")
            self.complete_motion(worker, client, "takeoff")
            idle_since = worker.last_command
            while worker.flight.time - idle_since < 14.95:
                worker.step()
            self.assertEqual(worker.flight.landing_state, "Hovering")
            for _ in range(700):
                worker.step()
            self.assertEqual(worker.flight.landing_state, "Landed")
            self.assertFalse(np.any(worker.flight.sim.data.ctrl))
            self.assertFalse(select.select([client], [], [], 0)[0])
            self.immediate(worker, other, "command", "ok")

    def test_active_worker_cancellation_and_port_release(self):
        with self.endpoint() as (worker, client, states):
            stop = threading.Event()
            completion = []
            thread = threading.Thread(target=lambda: completion.append(worker.serve(stop.is_set)), daemon=True)
            address = worker.udp.getsockname()
            thread.start()
            try:
                client.sendto(b"command", address)
                self.assertEqual(receive(client), "ok")
                client.sendto(b"takeoff", address)
                for _ in range(30):
                    packet = receive(states)
                    if int(packet.split(";h:")[1].split(";")[0]) >= 10:
                        break
                else:
                    self.fail("worker never began takeoff")
                stop.set()
                self.assertEqual(receive(client), "error cancelled")
            finally:
                stop.set()
                thread.join(9)
            self.assertEqual(completion, [True])
            self.assertEqual(worker.flight.landing_state, "Landed")
            self.assertFalse(np.any(worker.flight.sim.data.ctrl))
        with command_socket(address[1], 8890) as rebound:
            self.assertEqual(rebound.getsockname(), address)

    def test_unmodified_djitellopy_client(self):
        stop = threading.Event()
        client_path = Path(__file__).with_name("tello_djitellopy_client.py")
        with command_socket(0, 8890) as udp, TelloFlight.open() as flight:
            worker = TelloSdk(udp, flight, djitellopy=True)
            result = []
            thread = threading.Thread(target=lambda: result.append(worker.serve(stop.is_set)), daemon=True)
            thread.start()
            try:
                client = subprocess.run(managed_client(client_path, udp.getsockname()[1]),
                                        text=True, capture_output=True, timeout=75)
                self.assertEqual(client.returncode, 0, client.stderr)
                metrics = json.loads(client.stdout)
                self.assertTrue(metrics["emergency_disarmed"])
                self.assertFalse(np.any(flight.sim.data.ctrl))
            finally:
                stop.set()
                thread.join(9)
            self.assertEqual(result, [True])
            self.assertEqual(flight.landing_state, "Stopped")
            np.testing.assert_allclose(flight.position[:2], [0.66, 0.10], atol=0.08)
            print(f"\nDJITelloPy 2.5.0: {metrics}, rested at {flight.position.round(4).tolist()} m", flush=True)
