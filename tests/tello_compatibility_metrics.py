"""Count distinct decoded frames after startup buffering and after restart."""

import time

from djitellopy import Tello

from tello_compatibility_api import frame_at


def decoded_rate(reader, shape):
    frame_at(reader, shape)
    start = time.monotonic()
    elapsed = 0.
    count = polls = 0
    while elapsed < 7:
        frame = reader.frame
        if frame is not None and frame.shape == shape and elapsed >= 2:
            count += 1
        if elapsed >= 2:
            polls += 1
        time.sleep(.006)
        elapsed = time.monotonic() - start
    return count / (elapsed - 2), polls / (elapsed - 2)


drone = Tello(retry_count=1)
try:
    drone.connect()
    drone.turn_motor_on()
    time.sleep(.5)
    assert drone.get_height() < 5
    drone.turn_motor_off()
    drone.takeoff()
    for resolution, fps, shape, expected in (
        (Tello.RESOLUTION_720P, Tello.FPS_30, (720, 1280, 3), 30),
        (Tello.RESOLUTION_480P, Tello.FPS_15, (480, 854, 3), 15),
    ):
        drone.set_video_resolution(resolution)
        drone.set_video_fps(fps)
        drone.streamon()
        reader = drone.get_frame_read(with_queue=True, max_queue_len=8)
        rate, polls = decoded_rate(reader, shape)
        print(f"METRIC SDK {shape[1]}x{shape[0]} distinct decoded {rate:.2f} FPS, consumer polls {polls:.2f} Hz", flush=True)
        assert 0 < rate <= expected * 1.10, (expected, rate)
        if rate < expected * .90:
            print(f"LIMIT decoded rate fell below the {expected} FPS target", flush=True)
        drone.streamoff()
        assert not reader.worker.is_alive()
    drone.land()
finally:
    drone.end()
