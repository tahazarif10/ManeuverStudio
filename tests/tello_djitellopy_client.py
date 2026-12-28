"""Run the unmodified DJITelloPy 2.5.0 client in a loopback-only QA process."""

from importlib.metadata import version
import json
import math
import socket
import sys
import time


LOOPBACK = "127.0.0.1"


def restrict_network():
    # Upstream binds both listeners to wildcard. Narrow the OS endpoint before bind,
    # then deny any non-loopback socket destination in this standalone test process.
    original_bind = socket.socket.bind

    def local_bind(udp, address):
        host, port = address
        original_bind(udp, (host or LOOPBACK, port))

    socket.socket.bind = local_bind

    def audit(event, args):
        if event == "socket.__new__" and (args[1], args[2]) != (socket.AF_INET, socket.SOCK_DGRAM):
            raise PermissionError("QA client may use only IPv4 UDP sockets")
        if event in ("socket.bind", "socket.connect", "socket.sendto") and args[1][0] != LOOPBACK:
            raise PermissionError("QA client is restricted to IPv4 loopback")

    sys.addaudithook(audit)


def main(port):
    restrict_network()
    from djitellopy import Tello, TelloException

    assert version("djitellopy") == "2.5.0"
    tello = Tello(host=LOOPBACK)
    tello.address = (LOOPBACK, port)
    try:
        tello.connect()
        assert tello.get_battery() == 100
        assert tello.get_distance_tof() == -1
        tello.set_speed(60)
        assert tello.query_speed() == 60
        start = time.monotonic()
        tello.takeoff()
        takeoff_s = time.monotonic() - start
        height = tello.query_height()
        tof = tello.query_distance_tof()
        assert 58 <= height <= 62, height
        assert 58 <= tof <= 63, tof
        assert 58 <= tello.get_barometer() <= 62
        barometer_cm = 100 * tello.send_read_command_float("baro?")
        assert 58 <= barometer_cm <= 62, barometer_cm
        # Stock DJITelloPy parses this reply as an integer. The production
        # managed-client adapter covers query_barometer() in the API suite.
        try:
            tello.query_barometer()
        except ValueError:
            pass
        else:
            raise AssertionError("Stock barometer parser accepted a fractional reply")
        try:
            tello.flip_forward()
        except TelloException as exc:
            assert "insufficient flip clearance" in str(exc)
        else:
            raise AssertionError("Flip was accepted at takeoff altitude")

        tello.move_forward(50)
        tello.rotate_clockwise(90)
        yaw = tello.query_attitude()["yaw"]
        assert -91 <= yaw <= -89, yaw
        tello.move_forward(50)
        tello.rotate_counter_clockwise(90)
        assert abs(tello.query_attitude()["yaw"]) <= 1
        tello.move_back(20)
        tello.move_left(20)
        tello.move_right(20)
        tello.move_up(20)
        tello.move_down(20)
        tello.go_xyz_speed(-30, 20, 20, 40)
        tello.curve_xyz_speed(37, 15, 0, 60, 40, 0, 35)
        assert 78 <= tello.query_height() <= 82

        for _ in range(12):
            tello.send_rc_control(0, 20, 0, 0)
            time.sleep(.06)
        assert tello.get_speed_x() >= 5
        tello.send_rc_control(0, 0, 0, 0)
        acceleration = tuple(map(float, tello.send_read_command("acceleration?").split()))
        assert len(acceleration) == 3 and all(map(math.isfinite, acceleration))
        seconds = tello.query_flight_time()
        assert seconds > 5
        assert 90 <= tello.query_battery() <= 100
        for request, error in (
            (tello.query_temperature, "temperature unavailable"),
            (tello.query_wifi_signal_noise_ratio, "wifi snr unavailable"),
        ):
            try:
                request()
            except TelloException as exc:
                assert error in str(exc)
            else:
                raise AssertionError(f"{request.__name__} was accepted")

        tello.land()
        assert tello.query_height() == 0
        tello.takeoff()
        tello.send_rc_control(0, 10, 0, 0)
        tello.emergency()
        deadline = time.monotonic() + 4
        while tello.query_height() > 1:
            if time.monotonic() >= deadline:
                raise AssertionError("Emergency cutoff did not result in a fall")
            time.sleep(.05)
        print(json.dumps({"takeoff_s": round(takeoff_s, 3), "height_cm": height,
                          "tof_cm": tof, "clockwise_yaw_deg": yaw, "flight_s": seconds,
                          "emergency_disarmed": not tello.is_flying}))
    finally:
        tello.end()


if __name__ == "__main__":
    main(int(sys.argv[1]))
