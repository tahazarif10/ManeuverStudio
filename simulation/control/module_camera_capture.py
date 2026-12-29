"""A bounded offscreen camera worker, independent from the observer renderer."""

import base64
from contextlib import nullcontext
from copy import copy
import json
from queue import Empty, Full, Queue
import sys
from threading import Event, Thread
import time

import cv2
import mujoco
import numpy as np

from simulation.model.tello_camera_module import HEIGHT, WIDTH, sensor_scene_options


class ModuleCameraCapture:
    def __init__(self, sim, camera, info, folder, recording):
        # Rendering and forward kinematics own a private model and data.
        self._model = copy(sim.model)
        self._camera = camera
        self._mirror = getattr(sim, "mirror", None)
        self._info = info
        self._packet = folder / f"camera-{info.sensor_id}.json"
        self._recording = recording
        self._state_type = mujoco.mjtState.mjSTATE_INTEGRATION
        self._state_size = mujoco.mj_stateSize(sim.model, self._state_type)
        self._jobs = Queue(maxsize=1)
        self._stop = Event()
        self._failed = Event()
        self._next_sample = 0.0
        self._next_wall = 0.0
        self._thread = Thread(target=self._run, name="experimental-camera", daemon=True)
        self._thread.start()

    def submit(self, sim):
        now = float(sim.data.time)
        if self._failed.is_set() or now + 1e-9 < self._next_sample:
            return
        period = 1 / self._info.sample_rate_hz
        self._next_sample = (int((now + 1e-9) / period) + 1) * period
        wall = time.monotonic()
        if wall < self._next_wall or self._jobs.full():
            return
        self._next_wall = wall + period * .90
        state = np.empty(self._state_size, dtype=np.float64)
        mujoco.mj_getState(sim.model, sim.data, state, self._state_type)
        try:
            self._jobs.put_nowait((now, state))
        except Full:
            pass

    def close(self):
        self._stop.set()
        self._thread.join(timeout=3)
        if self._thread.is_alive():
            print("Experimental camera renderer did not stop within three seconds.", file=sys.stderr)

    def _write(self, trace, stamp, status, png=None):
        sample = {"sensor_id": self._info.sensor_id, "time_s": stamp, "status": status, "image": None}
        packet = dict(sample)
        if png is not None:
            image = f"frames/module-{self._info.sensor_id}-{round(stamp * 1_000_000)}.png"
            if trace is not None:
                (self._recording / image).write_bytes(png)
                sample["image"] = image
            packet["png"] = base64.b64encode(png).decode("ascii")
        if trace is not None:
            trace.write(json.dumps(sample) + "\n")
            trace.flush()
        pending = self._packet.with_suffix(".tmp")
        pending.write_text(json.dumps(packet), encoding="utf-8")
        try:
            pending.replace(self._packet)
        except PermissionError:
            # The controller can briefly hold the prior packet open on Windows.
            pass

    def _run(self):
        stamp = 0.0
        try:
            with ((self._recording / "module_camera.jsonl").open("x", encoding="utf-8")
                  if self._recording else nullcontext()) as trace:
                try:
                    data = mujoco.MjData(self._model)
                    scene_option = sensor_scene_options()
                    with mujoco.Renderer(self._model, width=WIDTH, height=HEIGHT) as renderer:
                        while not self._stop.is_set() or not self._jobs.empty():
                            try:
                                stamp, state = self._jobs.get(timeout=.1)
                            except Empty:
                                continue
                            mujoco.mj_setState(self._model, data, state, self._state_type)
                            mujoco.mj_forward(self._model, data)
                            renderer.update_scene(data, camera=self._camera, scene_option=scene_option)
                            if self._mirror:
                                from simulation.mirror import render_rgb
                                rgb = render_rgb(renderer, self._mirror, self._model, self._camera)
                            else:
                                rgb = renderer.render()
                            bgr = cv2.cvtColor(rgb, cv2.COLOR_RGB2BGR)
                            ok, png = cv2.imencode(".png", bgr, [cv2.IMWRITE_PNG_COMPRESSION, 1])
                            if not ok:
                                raise OSError("Experimental camera PNG encoding failed")
                            self._write(trace, stamp, "valid", png.tobytes())
                except (OSError, RuntimeError, mujoco.FatalError, cv2.error) as error:
                    self._failed.set()
                    print(f"Experimental camera unavailable: {error}", file=sys.stderr, flush=True)
                    self._write(trace, stamp, "render_error")
        except OSError as error:
            self._failed.set()
            print(f"Experimental camera recording unavailable: {error}", file=sys.stderr, flush=True)
