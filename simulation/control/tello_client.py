"""Adapt Tello SDK clients to the simulator's local endpoints."""

from contextlib import contextmanager
from functools import wraps
import os
import socket
import sys
from threading import Lock, RLock
from weakref import WeakKeyDictionary


LOOPBACK = "127.0.0.1"
TELLO_HOST = "192.168.10.1"
COMMAND_PORT, STATE_PORT, VIDEO_PORT = 8889, 8890, 11111


def motion_response_timeout(words, speed):
    """Wait for the simulated motion's completion instead of retrying at 7 s."""
    import math

    timeout = 7
    if not words:
        return timeout
    name = words[0]
    if name == "flip":
        return 10
    if name in ("go", "curve", "jump") and words[-1].startswith("m"):
        # An EDU route may wait for a second pad and a final yaw settle.
        return {"go": 40, "curve": 90, "jump": 55}[name]
    try:
        values = list(map(int, words[1:]))
        if len(values) == 1 and name in ("up", "down", "left", "right", "forward", "back"):
            distance, = values
            if 20 <= distance <= 500:
                timeout = max(timeout, distance / speed + 5)
        elif len(values) == 1 and name in ("cw", "ccw") and 1 <= values[0] <= 3600:
            timeout = max(timeout, values[0] / 90 + 5)
        elif (name, len(values)) in (("go", 4), ("curve", 7)):
            *coordinates, route_speed = values
            if not (10 <= route_speed <= 100 and max(map(abs, coordinates)) <= 500):
                return timeout
            if name == "go":
                length = math.hypot(*coordinates) / 100
            else:
                import numpy as np
                from simulation.control.tello_routes import Arc

                length = Arc(np.zeros(3), *(np.asarray(coordinates).reshape(2, 3) / 100)).length
            timeout = max(timeout, 165 * length / route_speed + 7)
    except ValueError:
        pass  # The simulator provides the actual invalid-argument response.
    return math.ceil(timeout)


def route_udp(command_port, on_start):
    """Translate the SDK endpoints while leaving ordinary socket operations native."""
    udp_type = socket.socket
    server = (LOOPBACK, command_port)
    sdk_ports = (COMMAND_PORT, STATE_PORT, VIDEO_PORT)
    peers = WeakKeyDictionary()
    native_bind = udp_type.bind
    native_connect = udp_type.connect
    native_connect_ex = udp_type.connect_ex
    native_sendto = udp_type.sendto
    native_recvfrom = udp_type.recvfrom
    native_recvfrom_into = udp_type.recvfrom_into
    native_getpeername = udp_type.getpeername
    raw_session = False

    def ipv4_udp(sock):
        return sock.family == socket.AF_INET and sock.type == socket.SOCK_DGRAM

    def destination(sock, address):
        nonlocal raw_session
        if ipv4_udp(sock) and address in ((TELLO_HOST, COMMAND_PORT), (LOOPBACK, COMMAND_PORT),
                                           ("localhost", COMMAND_PORT)):
            if on_start is not None:
                raw_session = on_start("raw-sdk") == "raw-sdk"
            return server
        return address

    def bind(udp, address):
        if ipv4_udp(udp) and isinstance(address, tuple) and len(address) == 2:
            host, port = address
            if port in sdk_ports and host in ("", "0.0.0.0", "localhost", LOOPBACK):
                if hasattr(socket, "SO_EXCLUSIVEADDRUSE"):
                    udp.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
                address = (LOOPBACK, port)
        return native_bind(udp, address)

    def connect_udp(udp, address, connect):
        actual = destination(udp, address)
        result = connect(udp, actual)
        if result in (None, 0) and actual != address:
            peers[udp] = address
        elif result in (None, 0):
            peers.pop(udp, None)
        return result

    def sendto(udp, *args):
        if len(args) in (2, 3):
            address = args[-1]
            actual = destination(udp, address)
            if actual != address:
                peers[udp] = address
            return native_sendto(udp, *args[:-1], actual)
        return native_sendto(udp, *args)

    def source(udp, address):
        if not ipv4_udp(udp) or not address or address[0] != LOOPBACK:
            return address
        port = udp.getsockname()[1]
        if address == server:
            if port == STATE_PORT and raw_session:
                return (TELLO_HOST, STATE_PORT)
            return peers.get(udp, address)
        if port == VIDEO_PORT and raw_session:
            return (TELLO_HOST, address[1])
        return address

    def recvfrom(udp, *args):
        data, address = native_recvfrom(udp, *args)
        return data, source(udp, address)

    def recvfrom_into(udp, *args):
        count, address = native_recvfrom_into(udp, *args)
        return count, source(udp, address)

    def getpeername(udp):
        address = native_getpeername(udp)
        return peers.get(udp, address) if address == server else address

    udp_type.bind = bind
    udp_type.connect = lambda udp, address: connect_udp(udp, address, native_connect)
    udp_type.connect_ex = lambda udp, address: connect_udp(udp, address, native_connect_ex)
    udp_type.sendto = sendto
    udp_type.recvfrom = recvfrom
    udp_type.recvfrom_into = recvfrom_into
    udp_type.getpeername = getpeername

    def audit(event, args):
        if event not in ("socket.bind", "socket.connect", "socket.sendto", "socket.sendmsg"):
            return
        sock, address = args
        if (sock.family not in (socket.AF_INET, socket.AF_INET6) or sock.type != socket.SOCK_DGRAM
                or not isinstance(address, tuple) or len(address) < 2):
            return
        host, port = address[:2]
        if host not in (LOOPBACK, "::1") and (port in sdk_ports or host == TELLO_HOST):
            raise PermissionError("Tello SDK UDP traffic must use the Studio loopback simulator.")

    sys.addaudithook(audit)


def route_tello(on_start=None):
    from djitellopy import tello

    Tello = tello.Tello

    initialize = Tello.__init__
    connect = Tello.connect
    end = Tello.end
    command_port = int(os.environ["MANEUVER_TELLO_COMMAND_PORT"])
    Tello.VS_UDP_IP = LOOPBACK
    clients = []
    lifecycle_lock = RLock()

    @wraps(initialize)
    def initialize_loopback(self, host=LOOPBACK, *args, **kwargs):
        if host not in (LOOPBACK, TELLO_HOST):
            raise PermissionError("Tello SDK controllers can only use the Studio loopback simulator.")
        with lifecycle_lock:
            if clients:
                raise tello.TelloException("End the active Tello client before opening another.")
            if on_start is not None:
                on_start("sdk")
            initialize(self, LOOPBACK, *args, **kwargs)
            self.address = (LOOPBACK, command_port)
            clients.append(self)

    Tello.__init__ = initialize_loopback

    @wraps(connect)
    def connect_loopback(self, *args, **kwargs):
        with lifecycle_lock:
            if self not in clients:
                if clients:
                    raise tello.TelloException("End the active Tello client before reconnecting.")
                tello.drones[LOOPBACK] = {"responses": [], "state": {}}
                clients.append(self)
            return connect(self, *args, **kwargs)

    @wraps(end)
    def end_loopback(self):
        with lifecycle_lock:
            if self not in clients:
                return
            try:
                end(self)
            finally:
                self.background_frame_read = None
                self.stream_on = self.is_flying = False
                clients.remove(self)

    Tello.connect = connect_loopback
    Tello.end = end_loopback
    send_with_return = Tello.send_command_with_return
    command_lock = Lock()

    @wraps(send_with_return)
    def send_with_return_serialized(self, *args, **kwargs):
        # DJITelloPy and the SDK use one untagged response queue per drone.
        with command_lock:
            return send_with_return(self, *args, **kwargs)

    Tello.send_command_with_return = send_with_return_serialized
    send_control = Tello.send_control_command

    @wraps(send_control)
    def send_control_bounded(self, command, timeout=None):
        words = command.split()
        effective_timeout = timeout
        if effective_timeout is None:
            effective_timeout = motion_response_timeout(words, getattr(self, "_studio_speed", 60))
        try:
            result = send_control(self, command, timeout=effective_timeout)
        except tello.TelloException as error:
            if words[:1] == ["flip"] and any(reason in str(error) for reason in
                                              ("flip collision", "flip recovery failed")):
                self.is_flying = False
            raise
        if len(words) == 2 and words[0] == "speed":
            self._studio_speed = int(words[1])
        return result

    Tello.send_control_command = send_control_bounded

    def query_barometer(self):
        # DJITelloPy 2.5.0 truncates fractional metres in its direct query.
        return round(self.send_read_command_float("baro?") * 100)

    Tello.query_barometer = query_barometer
    video_port = os.environ["MANEUVER_TELLO_VIDEO_PORT"]

    def video_address(self):
        if not video_port:
            raise RuntimeError("Enable SDK forward video before reading Tello camera frames.")
        return (f"udp://@{LOOPBACK}:{int(video_port)}"
                f"?localaddr={LOOPBACK}&sources={LOOPBACK}&timeout=2500000")

    Tello.get_udp_video_address = video_address

    class LoopbackFrameRead(tello.BackgroundFrameRead):
        def update_frame(self):
            try:
                super().update_frame()
            except (tello.av.error.FFmpegError, tello.TelloException) as error:
                if not self.stopped:
                    Tello.LOGGER.warning("Simulator video receiver stopped: %s", error)
            finally:
                self.container.close()
                self.stopped = True

        def stop(self):
            super().stop()
            # FFmpeg's bounded UDP read wakes even after the sender has stopped.
            self.worker.join(timeout=4)
            if self.worker.is_alive():
                raise tello.TelloException("Simulator video receiver did not release its port.")

    tello.BackgroundFrameRead = LoopbackFrameRead
    return clients


@contextmanager
def sdk_session(on_start):
    route_udp(int(os.environ["MANEUVER_TELLO_COMMAND_PORT"]), on_start)
    clients = route_tello(on_start)
    try:
        yield
    finally:
        for client in tuple(clients):
            try:
                client.end()
            except Exception as error:
                print(f"Tello controller cleanup failed: {error}", file=sys.stderr)
