"""One timestamped Tello exposure for the SDK, Studio display and flight log."""

from concurrent.futures import ThreadPoolExecutor
import mmap
import struct
from threading import Lock

import cv2
import mujoco
import numpy as np

from simulation.engine import create_renderer
from simulation.frame_transport import writable_slot
from simulation.model.tello_camera_module import sensor_scene_options
from simulation.tello_video import FPS, HEIGHT, WIDTH, RENDER_STATE


class StudioForward:
    # Single writer, single reader. Control words: published slot, held slot.
    # Per slot: int32 sequence, float64 simulation seconds, reserved header bytes,
    # then raw BGRA pixels. See MainWindow.ForwardFeed.cs.
    HEADER = 128
    SLOT = HEADER + WIDTH * HEIGHT * 4

    def __init__(self, video, name, *, recording=False):
        self.video = video
        self.recording = recording
        self.sequence = 0
        self.last = None
        self.last_time = -1
        # Align every third exposure with the four-step telemetry boundary.
        self.deadline = 4 * video.model.opt.timestep
        self.lock = Lock()
        self.pool = self.data = self.renderer = None
        self.mapping = mmap.mmap(-1, 8 + 3*self.SLOT, tagname=name)
        struct.pack_into("<i", self.mapping, 0, 0)
        video.shared = self

    def close(self):
        with self.lock:
            if self.mapping.closed:
                return
            try:
                if self.pool is not None:
                    try:
                        self.pool.submit(self._release_renderer).result()
                    finally:
                        self.pool.shutdown()
            finally:
                if self.video.shared is self:
                    self.video.shared = None
                self.last = self.pool = None
                struct.pack_into("<i", self.mapping, 0, 0)
                self.mapping.close()

    def _release_renderer(self):
        if self.renderer is not None:
            self.renderer.close()
        self.renderer = self.data = None

    def capture(self, data, final=False):
        with self.lock:
            if self.mapping.closed:
                return None
            return self._capture(data, final)

    def _capture(self, data, final):
        if self.mapping[24] and not self.video.running and not self.recording:
            return None
        now = data.time
        if now == self.last_time:
            return self.last
        if not final and now + 1e-9 < self.deadline:
            return None
        if self.last is not None:
            if self.last.done():
                self.last.result()  # propagate render failures to the flight worker
            elif not final and not self.last.running():
                # Already one waiting behind the current exposure. Retry with
                # newer physics state next tick, never enqueue a backlog.
                return None
        state = np.empty(self.video.snapshot_size, dtype=np.float64)
        mujoco.mj_getState(self.video.model, data, state, RENDER_STATE)
        if not self.deadline or now - self.deadline >= 1 / FPS:
            self.deadline = now
        self.deadline += 1 / FPS
        self.last_time = now
        if self.pool is None:
            self.pool = ThreadPoolExecutor(1, thread_name_prefix="Forward")
        self.last = self.pool.submit(self._render, state, now, self.video.thread if not final else None)
        return self.last

    def _render(self, state, timestamp, session):
        if self.renderer is None:
            self.data = mujoco.MjData(self.video.model)
            self.scene_option = sensor_scene_options()
            self.renderer = create_renderer(self.video.model, width=WIDTH, height=HEIGHT)
        mujoco.mj_setState(self.video.model, self.data, state, RENDER_STATE)
        mujoco.mj_forward(self.video.model, self.data)
        self.renderer.update_scene(self.data, camera=self.video.camera_id, scene_option=self.scene_option)
        if getattr(self.video, "mirror", None):
            from simulation.mirror import render_rgb
            rgb = render_rgb(self.renderer, self.video.mirror, self.video.model, self.video.camera_id)
        else:
            rgb = self.renderer.render()
        if session is not None:
            self.video.offer_rgb(session, rgb)
        # The encoder and recorder consume this same exposure even if WPF is hidden.
        if not self.mapping[24]:
            self._publish(rgb, timestamp)
        return rgb

    def _publish(self, rgb, timestamp):
        slot = writable_slot(self.mapping)
        offset = 8 + (slot - 1)*self.SLOT
        pixels = np.ndarray((HEIGHT, WIDTH, 4), np.uint8, buffer=self.mapping, offset=offset+self.HEADER)
        try:
            cv2.cvtColor(rgb, cv2.COLOR_RGB2BGRA, dst=pixels)
        finally:
            del pixels  # Do not retain a mapped view in a failed render future.
        self.sequence += 1
        struct.pack_into("<id", self.mapping, offset, self.sequence, timestamp)
        struct.pack_into("<i", self.mapping, 0, slot)
