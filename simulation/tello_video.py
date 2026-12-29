"""Bounded rendering and Annex B H.264 output for the loopback Tello SDK."""

from contextlib import closing
from copy import copy
from fractions import Fraction
from importlib import import_module
import logging
import socket
import threading
import time

import mujoco
import numpy as np
import cv2

from simulation.engine import create_renderer


LOOPBACK = "127.0.0.1"
VIDEO_PORT = 11111
WIDTH = 1280
HEIGHT = 720
FPS = 30
DATAGRAM_BYTES = 1200
CONTROL_TIMEOUT_S = 5.0
RENDER_STATE = mujoco.mjtState.mjSTATE_INTEGRATION
LOG = logging.getLogger(__name__)


class TelloVideo:
    def __init__(self, sim, port):
        self.model = copy(sim.model)
        self.camera_id = sim.forward_camera_id
        self.mirror = getattr(sim, "mirror", None)
        self.shared = None
        if mujoco.mj_name2id(self.model, mujoco.mjtObj.mjOBJ_BODY, "lab_floor") >= 0:
            # Avoid a multisample resolve on each synchronous RGB readback.
            self.model.vis.quality.offsamples = 0
        self.destination = (LOOPBACK, port)
        # Set the offscreen capacity before the physics loop and renderer can run concurrently.
        self.model.vis.global_.offwidth = max(self.model.vis.global_.offwidth, WIDTH)
        self.model.vis.global_.offheight = max(self.model.vis.global_.offheight, HEIGHT)
        self.snapshot_size = mujoco.mj_stateSize(self.model, RENDER_STATE)
        self.condition = threading.Condition()
        self.stopping = threading.Event()
        self.ready = threading.Event()
        self.thread = None
        self.snapshot = None
        self.next_frame = 0.0
        self.transition_deadline = 0.0
        self.size = (WIDTH, HEIGHT)
        self.fps = FPS
        self.bitrate = 0

    def configure(self, name, value):
        if name == "downvision":
            return {"0": "ok", "1": "error downward SDK camera unavailable"}.get(
                value, "error invalid camera direction")
        if self.running:
            return "error stop video before changing encoder settings"
        if name == "setresolution" and value in ("low", "high"):
            self.size = (854, 480) if value == "low" else (WIDTH, HEIGHT)
        elif name == "setfps" and value in ("low", "middle", "high"):
            self.fps = {"low": 5, "middle": 15, "high": FPS}[value]
        elif name == "setbitrate" and value in "0 1 2 3 4 5".split():
            self.bitrate = int(value) * 1_000_000
        else:
            return "error invalid video argument"
        return "ok"

    @property
    def running(self):
        return self.thread is not None and self.thread.is_alive()

    def request(self, command):
        if command == "streamoff":
            if not self.running:
                return "ok"
            self.stop()
        elif self.running:
            if self.stopping.is_set():
                return "error video stopping"
            if self.ready.is_set():
                return "ok"
        else:
            self.stopping.clear()
            self.ready.clear()
            self.next_frame = 0.0
            self.thread = threading.Thread(target=self.run, name="tello-video", daemon=True)
            self.thread.start()
        self.transition_deadline = time.monotonic() + CONTROL_TIMEOUT_S
        return None

    def poll(self, command):
        if not self.running:
            return "ok" if command == "streamoff" else "error video unavailable"
        if command == "streamon" and self.ready.is_set():
            return "ok"
        if time.monotonic() >= self.transition_deadline:
            self.stop()
            return "error video timeout"
        return None

    def offer_rgb(self, session, rgb):
        with self.condition:
            if session is self.thread and self.ready.is_set() and not self.stopping.is_set():
                self.snapshot = rgb
                self.condition.notify()

    def capture(self, data):
        if self.shared is not None:
            self.shared.capture(data)
            return
        if not self.ready.is_set() or self.stopping.is_set() or data.time < self.next_frame:
            return
        if not self.next_frame or data.time - self.next_frame > 1 / self.fps:
            self.next_frame = data.time
        self.next_frame += 1 / self.fps
        snapshot = np.empty(self.snapshot_size, dtype=np.float64)
        mujoco.mj_getState(self.model, data, snapshot, RENDER_STATE)
        with self.condition:
            # At most one unprocessed snapshot. Prefer current imagery under load.
            if not self.stopping.is_set() and self.ready.is_set():
                self.snapshot = snapshot
                self.condition.notify()

    def stop(self):
        with self.condition:
            self.stopping.set()
            self.snapshot = None
            self.condition.notify()

    def close(self):
        self.stop()
        if self.thread is not None:
            self.thread.join(CONTROL_TIMEOUT_S)
            if self.thread.is_alive():
                raise RuntimeError("Tello video worker did not stop")

    def run(self):
        try:
            av = import_module("av")
            codec = av.CodecContext.create("libx264", "w")
            codec.width, codec.height = self.size
            codec.pix_fmt = "yuv420p"
            codec.time_base = Fraction(1, self.fps)
            codec.framerate = Fraction(self.fps)
            codec.thread_count = 2
            codec.gop_size = max(1, self.fps // 2)
            codec.max_b_frames = 0
            codec.options = {
                "preset": "ultrafast", "tune": "zerolatency", "crf": "23",
                "x264-params": "annexb=1:repeat-headers=1:scenecut=0",
            }
            if self.bitrate:
                codec.bit_rate = self.bitrate
                options = codec.options
                options.pop("crf")
                codec.options = options
            codec.open()
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as udp:
                udp.bind((LOOPBACK, 0))
                udp.setblocking(False)
                if self.shared is not None:
                    self.ready.set()
                    self.encode_frames(av, codec, None, None, udp)
                    return
                data = mujoco.MjData(self.model)
                with closing(create_renderer(self.model, width=WIDTH, height=HEIGHT)) as renderer:
                    self.ready.set()
                    self.encode_frames(av, codec, data, renderer, udp)
        except Exception as error:
            LOG.error("Tello video failed: %s", error)
        finally:
            self.ready.clear()
            self.stop()

    def encode_frames(self, av, codec, data, renderer, udp):
        index = 0
        next_encode = time.monotonic()
        period = 1 / self.fps
        while True:
            with self.condition:
                self.condition.wait_for(lambda: self.snapshot is not None or self.stopping.is_set())
                # Throttle the sender by the wall clock. The shared renderer
                # can deliver a burst after simulation previews catch up.
                delay = max(0.0, next_encode - time.monotonic())
                if self.condition.wait_for(self.stopping.is_set, timeout=delay):
                    return
                snapshot, self.snapshot = self.snapshot, None
                now = time.monotonic()
                # Preserve the cadence through ordinary render/encoder jitter.
                # Reset only after falling a full frame behind the clock.
                next_encode = (now if now - next_encode > period else next_encode) + period
            if renderer is None:
                rgb = snapshot
            else:
                mujoco.mj_setState(self.model, data, snapshot, RENDER_STATE)
                mujoco.mj_forward(self.model, data)
                renderer.update_scene(data, camera=self.camera_id)
                if self.mirror:
                    from simulation.mirror import render_rgb
                    rgb = render_rgb(renderer, self.mirror, self.model, self.camera_id)
                else:
                    rgb = renderer.render()
            if (rgb.shape[1], rgb.shape[0]) != self.size:
                rgb = cv2.resize(rgb, self.size, interpolation=cv2.INTER_AREA)
            # Each exposure owns its RGB array. PyAV retains that buffer through encoding.
            frame = av.VideoFrame.from_numpy_buffer(rgb, format="rgb24")
            frame.pts = index
            index += 1
            for packet in codec.encode(frame):
                self.send_packet(udp, packet)

    def send_packet(self, udp, packet):
        packet = memoryview(packet)
        for offset in range(0, len(packet), DATAGRAM_BYTES):
            if self.stopping.is_set():
                break
            try:
                udp.sendto(packet[offset:offset + DATAGRAM_BYTES], self.destination)
            except (BlockingIOError, ConnectionResetError, ConnectionRefusedError):
                # A receiver may not be listening yet. The next IDR repeats SPS/PPS.
                break
