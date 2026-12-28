"""Run a headless, IPv4 loopback-only SDK 1.3 endpoint for the simulated Ryze Tello."""

import argparse
from contextlib import closing, contextmanager
import math
import re
import signal
import socket
import time

from simulation.control.tello_flight import DIRECTIONS, ROUTES, TURN_SIGN, TelloFlight
from simulation.control.tello_flip import AXES as FLIP_DIRECTIONS
from simulation.tello_video import LOOPBACK, VIDEO_PORT, TelloVideo


COMMAND_PORT = 8889
STATE_PORT = 8890
WATCHDOG_S = 15.0
RC_WATCHDOG_S = 0.35
STATE_INTERVAL_S = 0.10
SHUTDOWN_S = 8.0
MAX_DATAGRAM = 128
MOTION_COMMANDS = {"takeoff", "land", *DIRECTIONS, *TURN_SIGN}
INTEGER_COMMANDS = {"speed": (10, 100), **dict.fromkeys(DIRECTIONS, (20, 500)),
                    **dict.fromkeys(TURN_SIGN, (1, 3600))}
VIDEO_COMMANDS = {"streamon", "streamoff"}
VIDEO_SETTINGS = {"downvision", "setresolution", "setfps", "setbitrate"}
READ_COMMANDS = {"speed?", "battery?", "time?", "height?", "attitude?", "baro?", "tof?",
                 "acceleration?", "temp?", "wifi?"}


def state_values(flight, *, baro_in_cm):
    rotation = flight.rotation
    position = flight.position
    data = flight.sim.data
    pitch = math.asin(max(-1.0, min(1.0, -rotation[2, 0])))
    roll = math.atan2(rotation[2, 1], rotation[2, 2])
    vg = rotation.T @ data.qvel[:3] * 100
    ag = rotation.T @ data.qacc[:3] * (1000 / 9.80665)
    height = max(0.0, position[2] - flight.origin_z)
    sample = flight.sim.range_sample
    tof = (round(sample.distance_m * 100) if sample is not None and sample.valid
           and 0.30 <= sample.distance_m <= 10.0 else -1)
    return {
        "pitch": round(math.degrees(pitch)),
        "roll": round(math.degrees(roll)),
        "yaw": (round(math.degrees(flight.yaw)) + 180) % 360 - 180,
        "vgx": round(vg[0]), "vgy": round(vg[1]), "vgz": round(vg[2]),
        "tof": tof,
        "h": round(height * 100),
        "bat": battery_percent(flight),
        "baro": f"{height * (100 if baro_in_cm else 1):.3f}",
        "time": int(flight.flight_time_s),
        "agx": f"{ag[0]:.2f}", "agy": f"{ag[1]:.2f}", "agz": f"{ag[2]:.2f}",
    }


def battery_percent(flight):
    return max(0, round(100 * (1 - flight.flight_time_s / (13 * 60))))


@contextmanager
def command_socket(port, state_port):
    if not 0 <= port <= 65535 or not 1 <= state_port <= 65535:
        raise ValueError("UDP port out of range")
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp:
        if hasattr(socket, "SO_EXCLUSIVEADDRUSE"):
            udp.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
        try:
            udp.bind((LOOPBACK, port))
        except OSError as exc:
            raise OSError(f"Cannot bind Tello SDK to {LOOPBACK}:{port}: {exc}") from exc
        if udp.getsockname()[1] == state_port:
            raise ValueError("Tello SDK command and state ports must differ")
        udp.setblocking(False)
        yield udp


class TelloSdk:
    def __init__(self, udp, flight, state_port=STATE_PORT, *, video_port=VIDEO_PORT,
                 djitellopy=False, clock=time.monotonic, video_enabled=True, pads=None, raw_udp=False):
        if udp.getsockname()[0] != LOOPBACK:
            raise ValueError("Tello SDK requires a socket bound to IPv4 loopback")
        self.udp = udp
        self.flight = flight
        self.state_port = state_port
        if not 1 <= video_port <= 65535 or video_port in (state_port, udp.getsockname()[1]):
            raise ValueError("Tello SDK video port must be valid and distinct from command and state ports")
        self.video = TelloVideo(flight.sim, video_port)
        self.video_enabled = video_enabled
        self.pads = pads
        self.djitellopy = djitellopy
        self.clock = clock
        self.owner = None
        self.raw_peers = set() if raw_udp else None
        self.last_command = 0.0
        self.next_state = 0.0
        self.pending = None
        self.rc_deadline = None
        self.stopping = False

    def send(self, message, peer):
        if peer[0] != LOOPBACK:
            return
        try:
            self.udp.sendto(message.encode("ascii"), peer)
        except (BlockingIOError, ConnectionResetError, ConnectionRefusedError):
            # UDP state can have no listener, and replies are best-effort.
            pass

    def receive(self, *, emergency_only=False):
        for _ in range(16):
            try:
                payload, peer = self.udp.recvfrom(MAX_DATAGRAM + 1)
            except BlockingIOError:
                break
            except (ConnectionResetError, ConnectionRefusedError):
                continue
            except OSError as exc:
                if getattr(exc, "winerror", None) == 10040:  # oversized UDP datagram
                    continue
                raise
            if peer[0] != LOOPBACK or len(payload) > MAX_DATAGRAM:
                continue
            if emergency_only and payload.split() != [b"emergency"]:
                continue
            reply = self.handle(payload, peer)
            if reply is not None:
                self.send(reply, peer)

    def handle(self, payload, peer):
        try:
            request = tuple(payload.decode("ascii").split())
        except UnicodeDecodeError:
            return "error invalid command"
        if not request:
            return "error invalid command"
        if self.raw_peers is not None:
            if self.pending is not None and peer != self.owner:
                return "error busy"
            if request == ("command",):
                self.raw_peers.add(peer)
            elif peer not in self.raw_peers:
                return "error sdk mode required"
            if self.owner is not None:
                self.owner = peer
        if request[0] == "rc":
            reply = self.handle_rc(request[1:], peer)
            # DJITelloPy sends RC without waiting and queues every received reply.
            return None if self.djitellopy else reply
        if self.owner is not None and self.owner != peer:
            return "error session in use"
        if request[0] == "emergency":
            return self.handle_emergency(request, peer)
        if self.pending is not None:
            # A retransmission must not start a second maneuver or produce a second reply.
            if request == self.pending:
                return None
            if request == ("stop",) and self.pending[0] not in VIDEO_COMMANDS:
                reply = self.flight.stop_motion()
                if reply is not None:
                    return reply
                if self.pads is not None:
                    self.pads.jump = None
                self.send("error interrupted by stop", peer)
                return self.track_reply(request, None)
            return "error busy"
        if request == ("command",):
            if self.owner is None:
                self.next_state = self.flight.time
            self.owner = peer
            self.last_command = self.clock()
            return "ok"
        if self.owner is None:
            return "error sdk mode required"

        name, *args = request
        if name in ("motoron", "motoroff"):
            if args:
                return "error unexpected argument"
            return self.track_reply(request, self.flight.idle_motors(name == "motoron"))
        if name == "flip":
            if len(args) != 1 or args[0] not in FLIP_DIRECTIONS:
                return "error invalid flip direction"
            return self.track_reply(request, self.flight.begin_flip(args[0], battery_percent(self.flight)))
        if name == "stop" and not args:
            return self.track_reply(request, self.flight.stop_motion())
        if self.pads is not None and (name in {"mon", "moff", "mdirection", "jump"}
                                      or (name in ROUTES and args and args[-1].startswith("m"))):
            return self.track_reply(request, self.pads.handle(name, args))
        if name in VIDEO_SETTINGS:
            if not self.video_enabled:
                return "error SDK video disabled for this run"
            if len(args) != 1:
                return "error invalid video argument"
            return self.track_reply(request, self.video.configure(name, args[0]))
        if name in ROUTES:
            return self.handle_route(request)
        arg = 0
        if name in INTEGER_COMMANDS:
            if len(args) != 1 or re.fullmatch(r"[0-9]{1,4}", args[0]) is None:
                return "error invalid argument"
            arg = int(args[0])
            low, high = INTEGER_COMMANDS[name]
            if self.pads is not None and name in TURN_SIGN:
                high = 360
            if not low <= arg <= high:
                return "error argument out of range"
        elif name not in MOTION_COMMANDS | READ_COMMANDS | VIDEO_COMMANDS | {"keepalive"}:
            return "error unsupported command"
        elif args:
            return "error unexpected argument"

        if name == "streamon" and not self.video_enabled:
            return "error SDK video disabled for this run"
        if name in MOTION_COMMANDS or name in VIDEO_COMMANDS:
            reply = self.video.request(name) if name in VIDEO_COMMANDS else self.flight.begin(name, arg)
            return self.track_reply(request, reply)
        if name == "speed":
            self.flight.travel_speed = arg / 100
            reply = "ok"
        elif name == "keepalive":
            reply = "ok"
        else:
            reply = self.query(name)
        return self.track_reply(request, reply)

    def track_reply(self, request, reply):
        if reply is None:
            self.pending = request
        if reply is None or not reply.startswith("error"):
            self.last_command = self.clock()
        return reply

    def handle_emergency(self, request, peer):
        if self.owner is None:
            return None if self.djitellopy else "error sdk mode required"
        if len(request) != 1:
            return None if self.djitellopy else "error unexpected argument"
        self.flight.emergency_stop()
        if self.pads is not None:
            self.pads.jump = None
        self.rc_deadline = None
        self.last_command = self.clock()
        if self.pending is not None and self.pending[0] not in VIDEO_COMMANDS:
            self.send("error interrupted by emergency", peer)
            self.pending = None
        # The stock emergency() uses the same no-response path as send_rc_control().
        return None if self.djitellopy else "ok"

    def handle_route(self, request):
        name, *args = request
        count, max_speed = (4, 100) if name == "go" else (7, 60)
        if len(args) != count or any(re.fullmatch(r"[+-]?[0-9]{1,3}", text) is None for text in args):
            return "error invalid route arguments"
        *coordinates, speed = map(int, args)
        if not 10 <= speed <= max_speed:
            return "error argument out of range"
        points = [coordinates[index:index + 3] for index in range(0, len(coordinates), 3)]
        if self.djitellopy or self.raw_peers is not None:
            valid = all(abs(value) <= 500 for value in coordinates) and all(
                max(map(abs, point)) >= 20 for point in points
            )
        else:
            valid = all(20 <= value <= 500 for value in coordinates)
        if not valid:
            return "error route coordinates out of range"
        return self.track_reply(request, self.flight.begin_route(points, speed))

    def handle_rc(self, values, peer):
        if self.owner is None:
            return "error sdk mode required"
        if self.owner != peer:
            return "error session in use"
        if self.pending is not None:
            return "error busy"
        if len(values) != 4 or any(re.fullmatch(r"[+-]?[0-9]{1,3}", value) is None for value in values):
            return "error invalid rc channels"
        channels = tuple(map(int, values))
        if any(abs(value) > 100 for value in channels):
            return "error argument out of range"
        reply = self.flight.set_rc(channels)
        if reply == "ok":
            self.last_command = self.clock()
            self.rc_deadline = self.last_command + RC_WATCHDOG_S if any(channels) else None
        return reply

    def query(self, name):
        if name == "temp?":
            return "error temperature unavailable"
        if name == "wifi?":
            return "error wifi snr unavailable"
        state = state_values(self.flight, baro_in_cm=False)
        if name == "speed?":
            return str(round(self.flight.travel_speed * 100))
        if name == "attitude?":
            return ";".join(f"{key}:{state[key]}" for key in ("pitch", "roll", "yaw"))
        if name == "acceleration?":
            return " ".join(str(state[key]) for key in ("agx", "agy", "agz"))
        key = {"battery?": "bat", "time?": "time", "height?": "h", "baro?": "baro", "tof?": "tof"}[name]
        if key == "tof":
            if state[key] == -1:
                return "error tof unavailable"
            if self.djitellopy:
                return f"{round(self.flight.sim.range_sample.distance_m * 1000)}mm"
        return str(state[key])

    def step(self, commands=None):
        if self.rc_deadline is not None and self.clock() >= self.rc_deadline:
            self.flight.stop_rc()
            self.rc_deadline = None
        reply = self.flight.step(commands)
        now = self.flight.time
        if self.pads is not None:
            self.pads.visible()
        if self.pending is not None:
            if self.pending[0] in VIDEO_COMMANDS:
                reply = self.video.poll(self.pending[0])
            elif reply is not None and self.pending[0] == "jump" and self.pads is not None:
                reply = self.pads.complete(reply)
            if reply is not None:
                self.send(reply, self.owner)
                self.pending = None
                self.last_command = self.clock()
        if self.owner is None or self.stopping:
            return
        if self.pending is None and self.clock() - self.last_command >= WATCHDOG_S:
            self.video.stop()
            if self.flight.landing_state == "Hovering":
                self.flight.land()
            elif not self.flight.airborne:
                self.flight.motors_idling = False
                self.owner = None
                if self.raw_peers is not None:
                    self.raw_peers.clear()
                return
        self.video.capture(self.flight.sim.data)
        if now + 1e-9 >= self.next_state:
            fields = state_values(self.flight, baro_in_cm=not self.djitellopy)
            if self.pads is not None:
                fields.update(self.pads.fields())
            payload = "".join(f"{key}:{value};" for key, value in fields.items()) + "\r\n"
            self.send(payload, (LOOPBACK, self.state_port))
            self.next_state += STATE_INTERVAL_S

    def cancel(self):
        self.stopping = True
        self.flight.motors_idling = False
        if self.pads is not None:
            self.pads.jump = None
        self.video.stop()
        if self.pending is not None:
            self.send("error cancelled", self.owner)
            self.pending = None
        self.flight.land()

    def serve(self, stop_requested, on_batch=None, *, batch_factory=list):
        with closing(self.video):
            return self.run(stop_requested, on_batch, batch_factory)

    def run(self, stop_requested, on_batch, batch_factory=list):
        clock = time.monotonic
        batch_s = self.flight.sim.model.opt.timestep * 4
        next_batch = clock()
        stop_deadline = None
        while True:
            if stop_deadline is None and stop_requested():
                # A fire-and-forget emergency may be queued when the client exits.
                self.receive(emergency_only=True)
                self.cancel()
                stop_deadline = clock() + SHUTDOWN_S
            if stop_deadline is not None:
                if not self.flight.airborne:
                    return self.flight.landing_state == "Landed" or self.flight.emergency_latched
                if clock() >= stop_deadline:
                    self.flight.disarm()
                    return False
            else:
                self.receive()
            commands = batch_factory() if on_batch is not None else None
            for _ in range(4):
                if commands is None:
                    self.step()
                else:
                    self.step(commands)
            if on_batch is not None:
                on_batch(commands)
            next_batch = max(next_batch + batch_s, clock() - batch_s)
            time.sleep(max(0.0, next_batch - clock()))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--command-port", type=int, default=COMMAND_PORT, help="Local UDP port (0 selects a free port)")
    parser.add_argument("--state-port", type=int, default=STATE_PORT, help="Destination UDP port on loopback")
    parser.add_argument("--video-port", type=int, default=VIDEO_PORT, help="Video destination UDP port on loopback")
    parser.add_argument("--djitellopy", action="store_true", help="Use DJITelloPy 2.5.0 telemetry formatting")
    args = parser.parse_args()
    stopping = False

    def request_shutdown(_signum, _frame):
        nonlocal stopping
        stopping = True

    for name in ("SIGINT", "SIGTERM", "SIGBREAK"):
        if hasattr(signal, name):
            signal.signal(getattr(signal, name), request_shutdown)

    try:
        with command_socket(args.command_port, args.state_port) as udp, TelloFlight.open() as flight:
            worker = TelloSdk(udp, flight, args.state_port, video_port=args.video_port, djitellopy=args.djitellopy)
            print(f"Tello SDK ready on {LOOPBACK}:{udp.getsockname()[1]}", flush=True)
            if not worker.serve(lambda: stopping):
                parser.exit(1, "Tello SDK stopped with rotors disarmed before touchdown\n")
    except (OSError, RuntimeError, ValueError) as exc:
        parser.exit(2, f"Tello SDK: {exc}\n")


if __name__ == "__main__":
    main()
