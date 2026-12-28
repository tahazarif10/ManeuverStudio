"""One timestamped Tello exposure for the SDK, Studio display and flight log."""

from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack
import mmap
import struct

import cv2
import mujoco
import numpy as np

from simulation.engine import create_renderer
from simulation.tello_video import FPS, HEIGHT, WIDTH, RENDER_STATE


class StudioForward:
    # Single writer, single reader. Control words: published slot, held slot.
    # Per slot: int32 sequence, float64 simulation seconds, int32 count,
    # up to 28 detected IDs, then BGRA pixels. See MainWindow.ForwardFeed.cs.
    HEADER = 128
    SLOT = HEADER + WIDTH * HEIGHT * 4

    def __init__(self, video, name, detector):
        self.video = video
        self.detector = detector
        self.sequence = 0
        self.last = None
        self.last_time = -1
        # Align every third exposure with the four-step telemetry boundary.
        self.deadline = 4 * video.model.opt.timestep
        with ExitStack() as stack:
            self.mapping = stack.enter_context(mmap.mmap(-1, 8 + 3*self.SLOT, tagname=name))
            self.pool = stack.enter_context(ThreadPoolExecutor(1, thread_name_prefix="Forward"))
            self.data = mujoco.MjData(video.model)
            self.renderer = self.pool.submit(create_renderer, video.model, width=WIDTH, height=HEIGHT).result()
            stack.callback(lambda: self.pool.submit(self.renderer.close).result())
            self.resources = stack.pop_all()
        video.shared = self

    def close(self):
        self.video.shared = None
        self.resources.close()

    def capture(self, data, final=False):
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
        self.last = self.pool.submit(self._render, state, now, self.video.thread if not final else None)
        return self.last

    def _render(self, state, timestamp, session):
        mujoco.mj_setState(self.video.model, self.data, state, RENDER_STATE)
        mujoco.mj_forward(self.video.model, self.data)
        self.renderer.update_scene(self.data, camera=self.video.camera_id)
        rgb = self.renderer.render()
        if session is not None:
            self.video.offer_rgb(session, rgb)
        # Never pass the shared sensor array to annotation code for writing.
        current, held = struct.unpack_from("<ii", self.mapping)
        slot = next(i for i in (1, 2, 3) if i not in (current, held))
        offset = 8 + (slot - 1)*self.SLOT
        pixels = np.ndarray((HEIGHT, WIDTH, 4), np.uint8, buffer=self.mapping, offset=offset+self.HEADER)
        cv2.cvtColor(rgb, cv2.COLOR_RGB2BGRA, dst=pixels)
        ids = ()
        if self.detector is not None:
            corners, detected, _ = self.detector.detectMarkers(cv2.cvtColor(rgb, cv2.COLOR_RGB2GRAY))
            if detected is not None:
                ids = detected.ravel()[:28]
                for quad in corners:
                    cv2.polylines(pixels, [np.rint(quad).astype(np.int32)], True, (190, 245, 70, 255), 2)
        self.sequence += 1
        struct.pack_into("<idi", self.mapping, offset, self.sequence, timestamp, len(ids))
        for index, value in enumerate(ids):
            struct.pack_into("<i", self.mapping, offset+16+index*4, int(value))
        struct.pack_into("<i", self.mapping, 0, slot)
        return rgb
