"""Stream live simulation frames and telemetry to the desktop application."""

import argparse
import base64
from collections import deque
from contextlib import ExitStack, closing, nullcontext, redirect_stdout
from copy import copy
from dataclasses import asdict
import hashlib
import json
import math
import mmap
import os
from pathlib import Path
import sys
import struct
from threading import Event, Thread
from types import SimpleNamespace
import time
from tempfile import TemporaryDirectory

import cv2
import numpy as np

from simulation.observer_lab import Laboratory
from simulation.observer_gpu import GpuTransportError, SharedSurfaces
from simulation.model.component_definition import ComponentDefinition
from simulation.model.component_mounting import ComponentConfiguration
from simulation.model.component_preview import tello_component_preview
from simulation.recordings.flight_log import FlightLog
from simulation.course_judge import CourseJudge
from simulation.model.course import build_scene, course_minimum_height, gate_opening_half_size, validate_course, yaw_quaternion
from simulation.scene_composition import compose_scene
from simulation.model.robot_definition import positive_mass_kg
from simulation.model.robot_registry import LEGACY_MODEL_ID, get_robot_model
from simulation.control.native_sil import ForwardCameraStream, NativeController
from simulation.engine import (
    SCENE, STEPS_PER_FRAME, RotorSamples, GraphicsInitializationError, Simulation, create_renderer,
    load_scenario, marker_offset, observe, parse_scenario,
)
import mujoco


def encode_preview(frame, quality=85):
    if frame is None:
        return None
    ok, encoded = cv2.imencode(".jpg", frame, [cv2.IMWRITE_JPEG_QUALITY, quality])
    if not ok:
        raise RuntimeError("Could not encode the preview")
    return base64.b64encode(encoded).decode("ascii")


def encode_overview(frame, *, live=False):
    if live:
        # Keep full chroma resolution so cyan edges and thin floor markings survive video transport.
        options = [cv2.IMWRITE_JPEG_QUALITY, 98,
                   cv2.IMWRITE_JPEG_SAMPLING_FACTOR, cv2.IMWRITE_JPEG_SAMPLING_FACTOR_444]
        ok, encoded = cv2.imencode(".jpg", frame, options)
    else:
        ok, encoded = cv2.imencode(".png", frame, [cv2.IMWRITE_PNG_COMPRESSION, 1])
    if not ok:
        raise RuntimeError("Could not encode the overview frame")
    return base64.b64encode(encoded).decode("ascii")


MAX_VIEWPORT_DIMENSION = 8192
MAX_VIEWPORT_PIXELS = 16_777_216


def preview_size(values):
    if (isinstance(values, (list, tuple)) and len(values) == 2
            and all(type(value) is int and 64 <= value <= MAX_VIEWPORT_DIMENSION for value in values)
            and values[0] * values[1] <= MAX_VIEWPORT_PIXELS):
        return tuple(values)
    return None


def read_view_commands(fd, pending, stop=None):
    # Read the pipe without holding a buffered stdin lock when the worker exits.
    remainder = b""
    while True:
        try:
            block = os.read(fd, 4096)
        except OSError:
            block = b""
        if not block:
            if stop is not None:
                stop.set()
            return
        *lines, remainder = (remainder + block).split(b"\n")
        for line in lines:
            try:
                view = json.loads(line)
                if stop is not None and isinstance(view, dict) and view.get("stop") is True:
                    stop.set()
                    return
                angles = (view["azimuth"], view["elevation"], view["zoom"])
                follow = view["follow"]
                if type(follow) is bool and all(type(value) in (int, float) and math.isfinite(value) for value in angles):
                    pending.append(((*angles, follow, *view_pan(view)), preview_size(view.get("size")), observer_options(view)))
            except (TypeError, KeyError, ValueError, OverflowError):
                continue


def observer_options(message):
    mode = message.get("framing")
    revision = message.get("framingRevision")
    cursor = tuple(float(np.clip(value, -1, 1)) if type(value) in (int, float) and math.isfinite(value) else 0
                   for value in (message.get("cursorX"), message.get("cursorY")))
    return (mode if mode in ("home", "robot", "world") else "home",
            revision if type(revision) is int else 0, message.get("animate", True) is True, *cursor,
            message.get("grid", True) is True, message.get("labels", True) is True)


def view_pan(message):
    values = (message.get("panX", 0), message.get("panY", 0), message.get("panZ", 0))
    limit = 100 if message.get("observer") is True else 12
    return tuple(max(-limit, min(limit, value)) if type(value) in (int, float)
                 and math.isfinite(value) else 0 for value in values)


def overview_renderer_for(model, size, *, samples=None):
    width, height = size
    visual = model.vis
    previous = visual.global_.offwidth, visual.global_.offheight, visual.quality.offsamples
    try:
        visual.global_.offwidth, visual.global_.offheight = width, height
        visual.quality.offsamples = samples or (8 if width * height <= 640 * 480 else 4)
        return create_renderer(model, width=width, height=height)
    finally:
        visual.global_.offwidth, visual.global_.offheight, visual.quality.offsamples = previous


class OverviewFinish:
    """Decorate only the transient display scene, after mjv_updateScene."""

    def __init__(self, model, robot_model_id):
        obj = mujoco.mjtObj
        self.material = {name: mujoco.mj_name2id(model, obj.mjOBJ_MATERIAL, name) for name in
                         ("propeller", "gate_frame", "impact_panel", "fairing", "panel", "steel", "floor")}
        self.ground = mujoco.mj_name2id(model, obj.mjOBJ_GEOM, "ground")
        self.editor_room = mujoco.mj_name2id(model, obj.mjOBJ_BODY, "lab_floor") >= 0
        self.tello_view = robot_model_id == "ryze_tello"
        self.rotors = {}
        propeller = self.material["propeller"]
        if robot_model_id == LEGACY_MODEL_ID and propeller >= 0:
            self.rotors = {gid: index for index, gid in enumerate(np.flatnonzero(model.geom_matid == propeller))}
        # Each visual propeller follows its actuator's site, even when MuJoCo
        # recenters the mesh around its own principal axes.
        self.tello_rotors = {}
        for actuator, (site, _) in enumerate(model.actuator_trnid):
            if model.actuator_trntype[actuator] != mujoco.mjtTrn.mjTRN_SITE:
                continue
            site_name = mujoco.mj_id2name(model, obj.mjOBJ_SITE, site)
            if site_name and site_name.startswith("rotor_"):
                gid = mujoco.mj_name2id(model, obj.mjOBJ_GEOM, "visual_prop_" + site_name[6:])
                if gid >= 0:
                    self.tello_rotors[gid] = (actuator, site)
        self.identity = np.eye(3)
        self.floor_details = []
        for x in (() if self.tello_view else range(-1, 8)):
            # Flush lane joints and inset guidance marks outside the racing line.
            self.floor_details.append(((x, 0, .005), (.005, 1.36, .0005), (.31, .35, .39, 1)))
            for side in (-1, 1):
                self.floor_details.append(((x, side * 1.64, .001), (.22, .023, .001), (.77, .70, .51, 1)))
                self.floor_details.append(((x, side * 2.45, .001), (.006, .80, .001), (.35, .38, .41, 1)))

    def detail(self, scene, pos, size, rgba, matrix=None, *, geom_type=mujoco.mjtGeom.mjGEOM_BOX):
        if scene.ngeom >= scene.maxgeom:
            return
        geom = scene.geoms[scene.ngeom]
        mujoco.mjv_initGeom(geom, geom_type, np.asarray(size), np.asarray(pos),
                            (self.identity if matrix is None else matrix).ravel(), np.asarray(rgba, dtype=np.float32))
        geom.category = mujoco.mjtCatBit.mjCAT_DECOR
        geom.objid = -1
        geom.objtype = mujoco.mjtObj.mjOBJ_UNKNOWN
        geom.castshadow = False
        scene.ngeom += 1

    def apply(self, scene, sim, *, observer=False):
        key_assigned = False
        for light in scene.lights[:scene.nlight]:
            if self.editor_room:
                break
            if observer:
                if light.headlight:
                    light.ambient[:] = (.235, .25, .26)
                    light.diffuse[:] = (.11, .12, .13)
                    light.specular[:] = (.04, .04, .04)
                elif not key_assigned:
                    key_assigned = light.castshadow = True
                    light.dir[:] = (.40, .49, -.7745)
                    light.ambient[:] = (.08, .078, .07)
                    light.diffuse[:] = (.56, .54, .51)
                    light.specular[:] = (.20, .20, .18)
                    light.softness = .6
                else:
                    light.castshadow = False
                    light.ambient[:] = (.07, .08, .09)
                    light.diffuse[:] = (.24, .26, .29)
                    light.specular[:] = (.07, .09, .11)
                continue
            if light.headlight:
                light.ambient[:] = (.24, .24, .25)
                light.diffuse[:] = (.22, .24, .27)
            elif light.castshadow:
                light.diffuse[:] = (.78, .73, .64)
                light.specular[:] = (.22, .20, .17)
                light.softness = .6
            else:
                light.diffuse[:] = (.24, .29, .36)
        for geom in scene.geoms[:scene.ngeom]:
            if geom.objtype != mujoco.mjtObj.mjOBJ_GEOM or geom.objid < 0:
                continue
            gid = geom.objid
            mat = geom.matid
            matrix = geom.mat.reshape(3, 3)
            if self.editor_room and gid not in self.tello_rotors:
                continue
            if gid == self.ground:
                geom.texid = -1
                if observer:
                    geom.matid = -1
                    geom.castshadow = False
                    geom.rgba[:] = (.553, .591, .61, 1)
                    geom.specular, geom.shininess, geom.reflectance = .26, .26, 0
                else:
                    geom.rgba[:] = (.30, .32, .34, 1)
                    geom.specular, geom.shininess = .22, .15
            elif mat < 0:
                continue
            elif observer and mat == self.material["gate_frame"]:
                geom.emission = .09
                geom.specular, geom.shininess = .22, .36
            elif not observer and mat == self.material["panel"]:
                geom.rgba[:] = (.27, .31, .35, 1)
                geom.specular = .16
                # Segmented inner cladding follows each visible wall.
                axis = int(geom.size[0] < geom.size[1])
                normal = 1 - axis
                for index in range(-4, 5):
                    offset = np.zeros(3)
                    offset[axis] = index * geom.size[axis] / 5
                    offset[normal] = -geom.size[normal] - .009
                    half = np.array((.012, .012, 1.17))
                    half[axis] = geom.size[axis] / 11
                    self.detail(scene, geom.pos + matrix @ offset, half, (.33, .38, .43, 1), matrix)
            elif not observer and mat == self.material["gate_frame"]:
                geom.specular, geom.shininess = .34, .42
                axis = int(np.argmax(geom.size))
                for face in (-1, 1):
                    offset = np.zeros(3)
                    offset[0] = face * (geom.size[0] + .003)
                    half = np.full(3, .008)
                    half[0] = .003
                    half[axis] = geom.size[axis] * .94
                    self.detail(scene, geom.pos + matrix @ offset, half, (.34, .80, .84, 1), matrix)
            elif not observer and mat == self.material["impact_panel"]:
                geom.specular = .12
                for z in (-.17, .17):
                    self.detail(scene, geom.pos + matrix @ (0, 0, z), (.253, .253, .011),
                                (.16, .18, .19, 1), matrix)
            elif mat == self.material["fairing"]:
                geom.specular, geom.shininess = .58, .63
                for y in (-.028, 0, .028):
                    self.detail(scene, geom.pos + matrix @ (-.035, y, .051), (.054, .007, .004),
                                (.12, .17, .20, 1), matrix)
            elif gid in self.tello_rotors:
                angles = getattr(sim, "propeller_angles", None)
                if angles is not None:
                    actuator, site = self.tello_rotors[gid]
                    basis = sim.data.site_xmat[site].reshape(3, 3)
                    thrust = getattr(sim, "propeller_thrust", sim.data.ctrl)
                    if thrust[actuator] >= 0.01 * sim.model.actuator_ctrlrange[actuator, 1]:
                        # Estimated 1,200 RPM: thin swept disc avoids blade aliasing.
                        mujoco.mjv_initGeom(geom, mujoco.mjtGeom.mjGEOM_CYLINDER,
                                            np.array((.0381, .0005, 0)),
                                            sim.data.site_xpos[site], basis.ravel(),
                                            np.array((.23, .26, .30, .40), dtype=np.float32))
                        geom.castshadow = False
                        continue
                    angle = angles[actuator]
                    c, sn = math.cos(angle), math.sin(angle)
                    rotation = basis @ ((c, -sn, 0), (sn, c, 0), (0, 0, 1)) @ basis.T
                    pivot = sim.data.site_xpos[site]
                    geom.pos[:] = pivot + rotation @ (geom.pos - pivot)
                    geom.mat[:] = rotation @ matrix
            elif gid in self.rotors and sim.data.time > 0:
                index = self.rotors[gid]
                angle = sim.data.time * (29 if index in (0, 3) else -29)
                c, sn = math.cos(angle), math.sin(angle)
                geom.mat[:] = matrix @ ((c, -sn, 0), (sn, c, 0), (0, 0, 1))
                geom.castshadow = False
                self.detail(scene, geom.pos, (.087, .087, .002), (.52, .57, .62, .18), matrix,
                            geom_type=mujoco.mjtGeom.mjGEOM_ELLIPSOID)
        if observer or self.editor_room:
            return
        if self.tello_view:
            # World-aligned 10 cm grid with a major line every 50 cm.
            x, y = (round(float(v) * 2) / 2 for v in sim.data.xpos[sim.drone_id, :2])
            for tick in range(-10, 11):
                offset = tick * .1
                major = tick % 5 == 0
                half_width = .0016 if major else .0011
                color = (.44, .47, .49, 1) if major else (.36, .39, .41, 1)
                self.detail(scene, (x + offset, y, .002), (half_width, 1, .0003), color)
                self.detail(scene, (x, y + offset, .002), (1, half_width, .0003), color)
        for pos, size, color in self.floor_details:
            self.detail(scene, pos, size, color)


class OverviewCamera:
    def __init__(self, sim, *, listen=False, renderer=None, direct_rgb=False, frame_live_robot=False,
                 render_model=None):
        self.render_model = sim.model if render_model is None else render_model
        fixed = self.render_model.camera("overview")
        origin = sim.data.cam_xpos[fixed.id]
        direction = -sim.data.cam_xmat[fixed.id].reshape(3, 3)[:, 2]
        self.distance = (origin[2] - 1.1) / -direction[2] if direction[2] < -0.07 else 7
        self.distance = max(1.0, self.distance)
        self.target = origin + self.distance * direction
        self.azimuth = math.degrees(math.atan2(direction[1], direction[0]))
        self.elevation = math.degrees(math.asin(direction[2]))
        self.camera = mujoco.MjvCamera()
        self.renderer = renderer or (sim.renderer if render_model is None else None)
        self.owns_renderer = renderer is not None
        self.direct_rgb = direct_rgb
        self.finish = OverviewFinish(sim.model, sim.robot_model_id)
        self.follow_distance = 2.8
        self.minimum_distance = 0.75
        self.live_robot_radius = None
        if frame_live_robot and sim.robot_model_id != LEGACY_MODEL_ID:
            model = sim.model
            roots = model.body_rootid
            visible = (roots[model.geom_bodyid] == roots[sim.drone_id]) & (model.geom_rgba[:, 3] > 0)
            offsets = sim.data.geom_xpos[visible] - sim.data.xpos[sim.drone_id]
            radii = np.linalg.norm(offsets, axis=1) + model.geom_rbound[visible]
            self.live_robot_radius = float(np.max(radii, initial=0.01))
            self.minimum_distance = self.live_robot_radius * 1.15
        self.tello_framing = frame_live_robot and self.finish.tello_view
        if self.tello_framing:
            self.target = sim.data.xpos[sim.drone_id].copy() + (0, 0, .24)
            self.distance = self.live_robot_radius * 11
            self.azimuth, self.elevation = 135, -24
        self.live_pixel_limit = 960 if self.tello_framing and direct_rgb else None
        self.preview_vertices = None
        self.editor_studio = False
        self.floor_lift = 0.
        self.preview_center = np.zeros(3)
        self.follow_target = self.target.copy()
        self.follow_weight = 0.0
        self.last_frame = time.monotonic()
        self.scene_option = mujoco.MjvOption()
        self.walls = []
        for name, axis in (("hangar_side", 1), ("hangar_end", 0)):
            wall = mujoco.mj_name2id(sim.model, mujoco.mjtObj.mjOBJ_GEOM, name)
            if wall >= 0:
                group = sim.model.geom_group[wall]
                inner_face = sim.model.geom_pos[wall, axis] - sim.model.geom_size[wall, axis]
                self.walls.append((group, axis, inner_face))
        self.render_model.vis.global_.fovy = float(fixed.fovy[0])
        self.pending = deque(maxlen=1)
        self.view = (0, 0, 0, False, 0, 0, 0)
        if listen:
            Thread(target=read_view_commands, args=(sys.stdin.fileno(), self.pending), daemon=True).start()

    def resize(self, sim, size, *, samples=None):
        if not size or (self.renderer is not None and size == (self.renderer.width, self.renderer.height)):
            return
        if self.live_pixel_limit is not None:
            # Cap live observer work independently of the onboard renderer.
            scale = min(1, self.live_pixel_limit / max(size))
            size = tuple(max(64, round(v * scale)) for v in size)
            if self.renderer is not None and size == (self.renderer.width, self.renderer.height):
                return
        replacement = overview_renderer_for(self.render_model, size, samples=samples or (2 if self.live_pixel_limit else None))
        if self.owns_renderer:
            self.renderer.close()
        self.renderer = replacement
        self.owns_renderer = True

    def close(self):
        if self.owns_renderer:
            self.renderer.close()

    def fit_preview(self, yaw, elevation, fovy):
        pitch = math.radians(elevation)
        forward = np.array((math.cos(yaw) * math.cos(pitch),
                            math.sin(yaw) * math.cos(pitch), math.sin(pitch)))
        right = np.array((math.sin(yaw), -math.cos(yaw), 0))
        up = np.cross(right, forward)
        vertical = math.tan(math.radians(fovy) / 2)
        horizontal = vertical * self.renderer.width / self.renderer.height
        # Fit the projected silhouette inside 76% of each viewport dimension.
        points = self.preview_vertices
        radius = np.maximum(np.abs(points @ right) / horizontal, np.abs(points @ up) / vertical)
        return float(np.max(radius / 0.76 - points @ forward))

    def frame(self, sim):
        if self.pending:
            self.view, size, _ = self.pending.pop()
            self.resize(sim, size)
        azimuth, elevation, zoom, follow, pan_x, pan_y, pan_z = self.view
        now = time.monotonic()
        dt = min(now - self.last_frame, .15)
        self.last_frame = now
        blend = -math.expm1(-dt / .22)
        self.follow_weight += (float(follow) - self.follow_weight) * blend
        desired = sim.data.xpos[sim.drone_id] + self.preview_center if follow else self.target
        self.follow_target += (desired - self.follow_target) * blend
        if not follow and self.follow_weight < .005:
            self.follow_weight = 0
            self.follow_target[:] = self.target
        if not self.tello_framing and self.view == (0, 0, 0, False, 0, 0, 0) and self.follow_weight == 0:
            self.floor_lift = 0.
            for group, _, _ in self.walls:
                self.scene_option.geomgroup[group] = 1
            return self.render(sim, "overview")
        camera = self.camera
        camera.lookat[:] = self.follow_target
        camera.azimuth = (self.azimuth + azimuth) % 360
        yaw = math.radians(camera.azimuth)
        camera.lookat[:] += (pan_x, pan_y, pan_z)
        camera.elevation = max(-85, min(85, self.elevation + elevation))
        if self.editor_studio:
            self.scene_option.geomgroup[5] = camera.elevation <= 0
        follow_distance = self.follow_distance
        if follow and self.preview_vertices is not None:
            follow_distance = self.fit_preview(yaw, camera.elevation, sim.model.vis.global_.fovy)
        elif follow and self.live_robot_radius is not None:
            half_fov = math.tan(math.radians(sim.model.vis.global_.fovy) / 2)
            aspect = self.renderer.width / self.renderer.height
            follow_distance = self.live_robot_radius / math.sin(math.atan(0.76 * half_fov * min(1, aspect)))
        distance = self.distance
        if self.tello_framing:
            distance *= max(1, self.renderer.height / self.renderer.width)
        distance += (follow_distance - distance) * self.follow_weight
        camera.distance = min(28, max(self.minimum_distance, distance * 0.88 ** min(16, max(-12, zoom))))
        if not self.editor_studio:
            # The World editor's ground is at Z = 0. Discard downward overshoot.
            camera.lookat[2] += self.floor_lift
            minimum_z = camera.distance * math.sin(math.radians(camera.elevation))
            if camera.lookat[2] < minimum_z:
                self.floor_lift += minimum_z - camera.lookat[2]
                camera.lookat[2] = minimum_z
        horizontal_distance = camera.distance * math.cos(math.radians(camera.elevation))
        eye = (camera.lookat[0] - horizontal_distance * math.cos(yaw),
               camera.lookat[1] - horizontal_distance * math.sin(yaw))
        # Cut away the wall nearest the eye in the overview only.
        for group, axis, inner_face in self.walls:
            visible = self.scene_option.geomgroup[group]
            self.scene_option.geomgroup[group] = eye[axis] < inner_face + (.10 if visible else -.10)
        return self.render(sim, camera)

    def render(self, sim, camera):
        self.renderer.update_scene(sim.data, camera=camera, scene_option=self.scene_option)
        if not self.editor_studio:
            self.finish.apply(self.renderer.scene, sim)
        rgb = self.renderer.render()
        return rgb if self.direct_rgb else cv2.cvtColor(rgb, cv2.COLOR_RGB2BGR)


class ObserverCamera(OverviewCamera):
    """External observer state. The target pose is independent of the displayed pose."""

    def __init__(self, sim, *, direct_rgb=False, course=(), isolated_model=False):
        # The shared-memory worker owns a private model already. Other entry
        # points need a copy so observer-only camera and fog settings cannot
        # affect the simulation's renderer or its compiled scene.
        model = sim.model if isolated_model else copy(sim.model)
        super().__init__(sim, direct_rgb=direct_rgb, frame_live_robot=True, render_model=model)
        self.live_pixel_limit = None
        model, data = sim.model, sim.data
        visible = (model.body_rootid[model.geom_bodyid] == sim.drone_id) & (model.geom_rgba[:, 3] > 0)
        origin = data.xpos[sim.drone_id]
        radii = np.linalg.norm(data.geom_xpos[visible] - origin, axis=1) + model.geom_rbound[visible]
        self.radius = float(np.max(radii, initial=.04))
        model = self.render_model
        model.vis.rgba.fog[:] = (.145, .158, .175, 1)
        self.filtered_shadows = sim.robot_model_id == "ryze_tello"
        model.vis.quality.shadowsize = 4096 if self.filtered_shadows else 2048
        model.vis.map.shadowclip = (12.5 if self.filtered_shadows else 8.5) / model.stat.extent
        self.floor_half = np.where(model.geom_size[self.finish.ground, :2] > 0,
                                   model.geom_size[self.finish.ground, :2], 8.)
        if self.finish.editor_room:
            # Observer owns a private model. Cut away only the shell between
            # the eye and the interior, just as LaboratoryView does.
            self.shell = [(np.flatnonzero(model.geom_bodyid == model.body("lab_" + name).id), axis, sign, limit)
                          for name, axis, sign, limit in (("north", 1, 1, 8), ("south", 1, -1, 8),
                                                         ("east", 0, 1, 8), ("west", 0, -1, 8),
                                                         ("roof", 2, 1, 5.4))]
            self.scene_option.geomgroup[5] = 0
        else:
            self.lab = Laboratory(model, self.scene_option, self.finish.ground)
        self.rgb_buffer = None
        self.resolution = LiveResolution() if direct_rgb and isolated_model else None
        self.gpu_enabled = False
        self.tello_live = self.resolution is not None and self.filtered_shadows
        self.gpu = None
        self.gpu_slot = 0
        self.gpu_handle = 0
        self.requested_size = (640, 480)
        self.gpu_height = 1440
        self.slow_frames = 0
        self.shadow_context = None
        self.scene_option.flags[mujoco.mjtVisFlag.mjVIS_RANGEFINDER] = False
        self.grid = self.labels = True
        self.grid_spacing = 0.
        self.robot_label = self.gate_label = None
        self.gate_index = -1
        self.gates = [(i, np.array((item["x"], item["y"], item["z"] + gate_opening_half_size(item)[1] + .18)))
                      for i, item in enumerate(course) if item["kind"] == "gate"]
        self.anchor = self.target.copy()
        self.world_bounds = self.bounds(sim)
        self.mode = "home"
        self.revision = 0
        self.cursor_offset = np.zeros(3)
        self.animate = True
        self.transition_end = 0.0
        self.initialized = False

    def bounds(self, sim):
        model, data = sim.model, sim.data
        origin = data.xpos[sim.drone_id]
        ground = model.geom("ground").id
        floor = data.geom_xpos[ground]
        half = np.minimum(model.geom_size[ground, :2], 8)
        low = np.minimum(origin - self.radius, floor - (*half, 0))
        high = np.maximum(origin + self.radius, floor + (*half, 0))
        for geom in range(model.ngeom):
            root = model.body_rootid[model.geom_bodyid[geom]]
            name = mujoco.mj_id2name(model, mujoco.mjtObj.mjOBJ_BODY, root) or ""
            if name.startswith("course_"):
                half = np.abs(data.geom_xmat[geom].reshape(3, 3)) @ model.geom_size[geom]
                low = np.minimum(low, data.geom_xpos[geom] - half)
                high = np.maximum(high, data.geom_xpos[geom] + half)
        return low, high

    def framing(self, sim, view):
        azimuth, elevation, zoom, follow, *_ = view
        azimuth += self.azimuth
        elevation = float(np.clip(self.elevation + elevation, -85, -8))
        yaw, pitch = np.radians((azimuth, elevation))
        forward = np.array((math.cos(pitch) * math.cos(yaw), math.cos(pitch) * math.sin(yaw), math.sin(pitch)))
        right = np.array((math.sin(yaw), -math.cos(yaw), 0.0))
        up = np.cross(right, forward)
        tan_v = math.tan(math.radians(self.render_model.vis.global_.fovy) / 2)
        tan_h = tan_v * self.renderer.width / self.renderer.height
        safe_robot = self.radius / math.sin(math.atan(.80 * min(tan_v, tan_h)))
        min_distance = 1.25 * self.radius
        center = self.anchor
        if follow or self.mode == "robot":
            base = safe_robot * 1.25
            min_distance = safe_robot
            if follow:
                center = sim.data.xpos[sim.drone_id]
        elif self.mode == "world":
            low, high = self.world_bounds
            center = (low + high) / 2
            x, y, z = (high - low) / 2
            corners = np.array([(i, j, k) for i in (-x, x) for j in (-y, y) for k in (-z, z)])
            base = float(np.max(np.maximum(np.abs(corners @ right) / tan_h,
                                           np.abs(corners @ up) / tan_v) / .86 - corners @ forward))
        else:
            base = self.distance * max(1, tan_v / tan_h)
        distance = float(np.clip(base * .88 ** zoom, min_distance, max(28, base * 5)))
        return center, distance, azimuth, elevation, right * tan_h, up * tan_v

    def apply_view(self, sim, view, options):
        old_view = self.view
        mode, revision, animate, x, y, self.grid, self.labels = options
        self.animate = animate
        if revision != self.revision:
            self.revision = revision
            self.mode = mode
            if mode == "world":
                self.world_bounds = self.bounds(sim)
            self.anchor = sim.data.xpos[sim.drone_id].copy() if mode == "robot" else self.target.copy()
            self.cursor_offset[:] = 0
            self.transition_end = time.monotonic() + .38
        elif view[3] != old_view[3]:
            self.mode = "robot"
            self.anchor = sim.data.xpos[sim.drone_id].copy()
            self.cursor_offset[:] = 0
            self.transition_end = time.monotonic() + .38
        elif view[2] != old_view[2] and not view[3]:
            _, before, *_ = self.framing(sim, (*view[:2], old_view[2], *view[3:]))
            _, after, _, _, right, up = self.framing(sim, view)
            self.cursor_offset += (before - after) * (right * x + up * y)
        self.view = view

    def frame(self, sim):
        if self.pending:
            command, size, options = self.pending.pop()
            self.resize(sim, size)
            self.apply_view(sim, command, options)
        if self.renderer is None:
            self.resize(sim, (sim.renderer.width, sim.renderer.height) if sim.renderer is not None else (640, 480))
        center, distance, azimuth, elevation, _, _ = self.framing(sim, self.view)
        offset = np.asarray(self.view[4:]) + self.cursor_offset
        follow = self.view[3]
        if follow:
            offset *= min(1., self.radius * .40 / max(1e-8, np.linalg.norm(offset)))
        target = center + offset
        minimum_z = distance * math.sin(math.radians(elevation))
        if target[2] < minimum_z:
            if not follow:
                self.cursor_offset[2] += minimum_z - target[2]
            target[2] = minimum_z
        now = time.monotonic()
        dt = min(now - self.last_frame, .15)
        self.last_frame = now
        blend = 1.
        if self.animate and self.initialized:
            blend = -math.expm1(-dt / (.115 if now < self.transition_end else .040))
        camera = self.camera
        camera.lookat[:] += (target - camera.lookat) * blend
        camera.distance += (distance - camera.distance) * blend
        camera.azimuth += math.remainder(azimuth - camera.azimuth, 360) * blend
        camera.elevation += (elevation - camera.elevation) * blend
        self.initialized = True
        if follow and now >= self.transition_end:
            residual = camera.lookat - target
            camera.lookat[:] = target + residual * min(1., self.radius * .55 / max(1e-8, np.linalg.norm(residual)))
            camera.distance = max(camera.distance, distance / 1.25)
        camera.lookat[2] = max(camera.lookat[2], camera.distance * math.sin(math.radians(camera.elevation)))
        model = self.render_model
        model.vis.map.znear = max(.003, camera.distance * .018) / model.stat.extent
        world_span = np.linalg.norm(self.world_bounds[1] - self.world_bounds[0])
        model.vis.map.zfar = max(40., camera.distance + world_span * 1.6) / model.stat.extent
        return self.render(sim, camera)


    def resize(self, sim, size):
        if size:
            self.requested_size = size
        size = self.requested_size
        if self.tello_live or self.gpu_enabled:
            height_limit = self.gpu_height if self.gpu_enabled else 1080
            scale = min(1., height_limit / size[1], 4096 / size[0])
            size = tuple(max(64, round(axis * scale)) for axis in size)
        else:
            size = LiveResolution.fit(size, LiveResolution.MAX_PIXELS)
        if self.renderer is not None and size == (self.renderer.width, self.renderer.height):
            return
        self.close_surfaces()
        super().resize(sim, size, samples=2 if self.resolution else 4)

    def close_surfaces(self):
        if self.gpu is not None:
            self.gpu.close()
            self.gpu = None

    def close(self):
        self.close_surfaces()
        super().close()

    def disable_gpu(self, reason):
        print(f"Observer GPU viewport unavailable: {reason}. Using the compatibility path.", file=sys.stderr)
        self.close_surfaces()
        self.gpu_enabled = False
        self.gpu_handle = 0

    def filter_shadows(self):
        renderer = self.renderer
        if not self.filtered_shadows or self.shadow_context is renderer:
            return
        from OpenGL import GL
        renderer._gl_context.make_current()
        binding = GL.glGetIntegerv(GL.GL_TEXTURE_BINDING_2D)
        GL.glBindTexture(GL.GL_TEXTURE_2D, renderer._mjr_context.shadowTex)
        # Comparison-mode depth textures filter the comparison results (PCF).
        for parameter in (GL.GL_TEXTURE_MIN_FILTER, GL.GL_TEXTURE_MAG_FILTER):
            GL.glTexParameteri(GL.GL_TEXTURE_2D, parameter, GL.GL_LINEAR)
        # Apply partial visibility to light intensity. Classic MuJoCo's
        # alpha test would otherwise discard every partially lit PCF sample.
        GL.glTexParameteri(GL.GL_TEXTURE_2D, GL.GL_DEPTH_TEXTURE_MODE, GL.GL_LUMINANCE)
        GL.glBindTexture(GL.GL_TEXTURE_2D, binding)
        self.shadow_context = renderer

    def place_shadow_light(self, scene):
        for light in scene.lights[:scene.nlight]:
            if light.castshadow:
                # The directional map covers the full lab, including its
                # diagonal. Center coverage on the floor, independent of orbit.
                light.pos[:] = (0, 0, .4) - 13 * light.dir
                break
        from OpenGL import GL
        # Receiver bias in metres, converted to reversed orthographic depth.
        # Apply on the shadow unit only. Regular materials use texture unit 0.
        camera = scene.camera[0]
        bias = .004 / (camera.frustum_far - camera.frustum_near)
        GL.glActiveTexture(GL.GL_TEXTURE1)
        GL.glMatrixMode(GL.GL_TEXTURE)
        GL.glLoadIdentity()
        GL.glTranslatef(0, 0, bias)
        GL.glMatrixMode(GL.GL_MODELVIEW)
        GL.glActiveTexture(GL.GL_TEXTURE0)

    def style_floor(self, scene, projection):
        if self.finish.editor_room:
            self.grid_spacing = 1. if self.grid else 0.
            if not self.grid:
                for geom in scene.geoms[:scene.ngeom]:
                    if geom.objtype == mujoco.mjtObj.mjOBJ_GEOM and geom.objid == self.finish.ground:
                        geom.texid = self.render_model.texture("lab_plain").id
                        break
            return
        self.lab.upload(self.renderer, self.grid)
        self.grid_spacing = .5 if self.grid else 0.
        for geom in scene.geoms[:scene.ngeom]:
            if geom.objtype == mujoco.mjtObj.mjOBJ_GEOM and geom.objid == self.finish.ground:
                geom.size[:2] = self.floor_half
                geom.size[2] = 2.
                geom.matid = self.lab.material
                geom.texid = self.lab.texture
                geom.texuniform = 1
                # MuJoCo's uniform plane coordinates span one half-extent.
                # One complete 16 m tile must cover the four lab boundaries.
                geom.texrepeat[:] = 1 / self.floor_half
                break
        self.lab.draw(scene, projection.eye)

    def label_at(self, sim, projection, point, margin, *, exclude=-1):
        ray = point - projection.eye
        depth = ray @ projection.forward
        if depth <= 0 or margin / depth < .018:
            return None
        x = .5 + (ray @ projection.right) / (depth * projection.scale * projection.aspect)
        y = .5 - (ray @ projection.up) / (depth * projection.scale)
        if not (.08 <= x <= .92 and .14 <= y <= .88):
            return None
        length = np.linalg.norm(ray)
        hit = mujoco.mj_ray(self.render_model, sim.data, projection.eye, ray / length,
                            self.scene_option.geomgroup, True, exclude, None)
        if 0 <= hit < length - margin:
            return None
        return float(x), float(y)

    def render(self, sim, camera):
        if self.filtered_shadows:
            self.renderer._gl_context.make_current()
        if self.finish.editor_room:
            yaw, pitch = np.radians((camera.azimuth, camera.elevation))
            forward = np.array([math.cos(pitch)*math.cos(yaw), math.cos(pitch)*math.sin(yaw), math.sin(pitch)])
            eye = camera.lookat - camera.distance * forward
            for ids, axis, sign, limit in self.shell:
                self.render_model.geom_group[ids] = 5 if sign * eye[axis] >= limit else 0
        else:
            self.filter_shadows()
        self.renderer.update_scene(sim.data, camera=camera, scene_option=self.scene_option)
        scene = self.renderer.scene
        scene.flags[mujoco.mjtRndFlag.mjRND_FOG] = False
        scene.flags[mujoco.mjtRndFlag.mjRND_SHADOW] = True
        scene.flags[mujoco.mjtRndFlag.mjRND_REFLECTION] = False
        self.finish.apply(scene, sim, observer=True)
        if self.filtered_shadows and not self.finish.editor_room:
            self.place_shadow_light(scene)
        self.projection = projection = PreviewProjection(self.renderer)
        self.style_floor(scene, projection)
        self.robot_label = self.gate_label = None
        self.gate_index = -1
        if self.labels:
            robot = sim.data.xpos[sim.drone_id]
            self.robot_label = self.label_at(sim, projection, robot + (0, 0, self.radius * .18),
                                             self.radius, exclude=sim.drone_id)
            for index, anchor in sorted(self.gates, key=lambda gate: np.linalg.norm(gate[1] - robot)):
                self.gate_label = self.label_at(sim, projection, anchor, .20)
                if self.gate_label is not None:
                    self.gate_index = index
                    break
        width, height = self.renderer.width, self.renderer.height
        if self.gpu_enabled:
            from OpenGL.error import GLError
            renderer = self.renderer
            renderer._gl_context.make_current()
            try:
                if self.gpu is None:
                    self.gpu = SharedSurfaces(renderer)
                rect = mujoco.MjrRect(0, 0, width, height)
                mujoco.mjr_render(rect, scene, renderer._mjr_context)
                self.gpu_handle = self.gpu.publish(self.gpu_slot)
                return None
            except (GpuTransportError, OSError, GLError) as exc:
                self.disable_gpu(exc)
        if self.tello_live and height > 1080:
            width, height = round(width * 1080 / height), 1080
        elif self.resolution and not self.tello_live:
            width, height = self.resolution.fit((width, height), self.resolution.budget)
        shape = (height, width, 4 if self.resolution else 3)
        if self.rgb_buffer is None or self.rgb_buffer.shape != shape:
            self.rgb_buffer = np.empty(shape, dtype=np.uint8)
        if self.resolution:
            # Render into a smaller rectangle of the existing multisample FBO.
            # No context rebuild or texture re-upload at a quality transition.
            renderer = self.renderer
            renderer._gl_context.make_current()
            rect = mujoco.MjrRect(0, 0, width, height)
            mujoco.mjr_render(rect, scene, renderer._mjr_context)
            # Read the GPU's native BGRA layout. The single flip into the
            # published slot also handles OpenGL's bottom-left origin.
            from OpenGL.GL import GL_BGRA
            renderer._mjr_context.readPixelFormat = GL_BGRA
            mujoco.mjr_readPixels(self.rgb_buffer, None, rect, renderer._mjr_context)
            return self.rgb_buffer
        rgb = self.renderer.render(out=self.rgb_buffer)
        return rgb if self.direct_rgb else cv2.cvtColor(rgb, cv2.COLOR_RGB2BGR)


class LiveResolution:
    """Bound readback cost with hysteresis. Keep projection and UI in viewport units."""

    MAX_PIXELS = 1_500_000
    LEVELS = (450_000, 640_000, 900_000, 1_160_000, MAX_PIXELS)

    def __init__(self):
        self.level = 2
        self.samples = []

    @property
    def budget(self):
        return self.LEVELS[self.level]

    @staticmethod
    def fit(size, budget):
        w, h = size
        if w * h <= budget:
            return size
        factor = math.sqrt(budget / (w*h))
        return max(64, int(w*factor)), max(64, int(h*factor))

    def observe(self, seconds):
        self.samples.append(seconds)
        if len(self.samples) < 60:
            return
        tail = sorted(self.samples)[53]
        self.samples.clear()
        if tail > .015:
            self.level = max(0, self.level - 1)
        elif tail < .010:
            self.level = min(len(self.LEVELS) - 1, self.level + 1)


class LiveOverview:
    """Single writer, single reader. Never overwrite the published or held slot."""

    HEADER = 160
    LIVE_HEADER = 168  # Existing projection fields followed by the shared GPU handle.
    CONTROL = 24
    MAX_CPU_PIXELS = 4096 * 1080
    SLOT = LIVE_HEADER + MAX_CPU_PIXELS * 4
    CAPACITY = CONTROL + 3 * SLOT

    def __init__(self, sim, tag, size, *, stopped=None, course=(), world_poses=False, pending=None):
        self.shared_pose = None
        self.pending = pending if pending is not None else deque(maxlen=1)
        if pending is None:
            Thread(target=read_view_commands, args=(sys.stdin.fileno(), self.pending, stopped), daemon=True).start()
        if world_poses:
            # The WPF World renderer owns the camera and immutable scene.
            # Only publish the live body transform and propeller state.
            self.shared_pose = mmap.mmap(-1, self.CONTROL + 3*self.LIVE_HEADER, tagname=tag)
            self.sequence = 0
            self.update(sim)
            return
        self.model = copy(sim.model)
        self.poses = ()
        self.update(sim)
        self.stop = Event()
        self.shared_frames = mmap.mmap(-1, self.CAPACITY, tagname=tag)
        self.thread = Thread(target=self.render, args=(tag, size, sim.drone_id, sim.robot_model_id, course), daemon=True)
        self.thread.start()

    def update(self, sim):
        angles = getattr(sim, "propeller_angles", None)
        if self.shared_pose is not None:
            current, held = struct.unpack_from("<ii", self.shared_pose)
            slot = next(i for i in (1, 2, 3) if i not in (current, held))
            offset = self.CONTROL + (slot - 1)*self.LIVE_HEADER
            self.sequence += 1
            body = sim.drone_id
            spinning = sim.data.ctrl[:4] >= .01*sim.model.actuator_ctrlrange[:4, 1]
            struct.pack_into("<i17d", self.shared_pose, offset, self.sequence,
                             *sim.data.xpos[body], *sim.data.xquat[body],
                             *(angles[:4] if angles is not None else (0.,)*4), *spinning,
                             sim.data.time, time.monotonic())
            struct.pack_into("<i", self.shared_pose, 0, slot)
            return
        pose = (time.monotonic(), sim.data.time, sim.data.qpos.copy(), angles,
                sim.data.ctrl.copy() if angles is not None else None)
        # Publish immutable snapshots across threads. At 50 updates/s this
        # retains considerably more than one 40 ms presentation delay.
        self.poses = (*self.poses[-7:], pose)

    def close(self):
        if self.shared_pose is not None:
            self.shared_pose.close()
            return
        self.stop.set()
        self.thread.join()
        self.shared_frames.close()

    @property
    def preview_mask(self):
        # Reserved overview control byte: bit 0 suppresses forward JPEG,
        # bit 1 suppresses downward JPEG. Zero preserves standalone consumers.
        mapping = self.shared_pose if self.shared_pose is not None else self.shared_frames
        return mapping[20]

    def render(self, tag, size, drone_id, robot_model_id, course):
        model = self.model
        data = mujoco.MjData(model)
        data.qpos[:] = self.poses[-1][2]
        mujoco.mj_forward(model, data)
        sim = SimpleNamespace(model=model, data=data, drone_id=drone_id, robot_model_id=robot_model_id, renderer=None)
        camera = ObserverCamera(sim, direct_rgb=True, course=course, isolated_model=True)
        camera.pending = self.pending
        camera.gpu_enabled = sys.platform == "win32" and robot_model_id == "ryze_tello"
        sequence = published = 0
        next_frame = time.monotonic()
        velocity = np.empty(model.nv)
        profile = os.environ.get("MANEUVER_VIEWPORT_PROFILE")
        profile_file = open(profile, "w", encoding="ascii") if profile else None
        try:
            camera.resize(sim, size or (640, 480))
            with nullcontext(self.shared_frames) as shared:
                while not self.stop.is_set():
                    started = time.monotonic()
                    poses = self.poses
                    display_at = started - .04
                    latest = poses[-1]
                    past = poses[-2] if len(poses) > 1 else latest
                    for sample in reversed(poses[:-1]):
                        past = sample
                        if past[0] <= display_at:
                            break
                        latest = past
                    span = latest[0] - past[0]
                    phase = min(1, max(0, (display_at - past[0]) / span)) if span > 0 else 1
                    data.qpos[:] = past[2]
                    mujoco.mj_differentiatePos(model, velocity, 1, past[2], latest[2])
                    mujoco.mj_integratePos(model, data.qpos, velocity, phase)
                    data.time = past[1] + phase * (latest[1] - past[1])
                    if latest[3] is not None:
                        sim.propeller_angles = past[3] + phase * (latest[3] - past[3])
                        sim.propeller_thrust = past[4] + phase * (latest[4] - past[4])
                    mujoco.mj_forward(model, data)
                    held = struct.unpack_from("<i", shared, 4)[0]
                    slot = next(i for i in (1, 2, 3) if i != held and i != published)
                    camera.gpu_slot = slot
                    if camera.gpu_enabled and struct.unpack_from("<i", shared, 16)[0]:
                        camera.disable_gpu("Direct3D surface rejected by WPF")
                        camera.resize(sim, None)
                    bgra = camera.frame(sim)
                    rendered = time.monotonic()
                    if bgra is None:
                        width, height = camera.renderer.width, camera.renderer.height
                    else:
                        height, width = bgra.shape[:2]
                    projection = camera.projection
                    base = self.CONTROL + (slot - 1) * self.SLOT
                    sequence += 1
                    struct.pack_into("<iii14d", shared, base, sequence, width, height,
                                     *projection.eye, *projection.forward, *projection.up, *projection.right,
                                     projection.scale, projection.aspect)
                    robot_label = camera.robot_label or (-1., -1.)
                    gate_label = camera.gate_label or (-1., -1.)
                    struct.pack_into("<6fi2f", shared, base + 124, camera.camera.distance, camera.grid_spacing,
                                     *robot_label, *gate_label, camera.gate_index, *(camera.floor_half * 2))
                    struct.pack_into("<Q", shared, base + self.HEADER, camera.gpu_handle)
                    if bgra is not None:
                        dest = np.ndarray((height, width, 4), np.uint8, buffer=shared, offset=base + self.LIVE_HEADER)
                        cv2.flip(bgra, 0, dst=dest)
                        del dest
                    # Aligned DWORD publication on the win-x64 shared-memory transport.
                    struct.pack_into("<i", shared, 0, slot)
                    published = slot
                    finished = time.monotonic()
                    if bgra is not None:
                        if not camera.tello_live:
                            camera.resolution.observe(finished - started)
                        elif camera.renderer.height > 1080:
                            camera.resize(sim, None)
                    elif height > 1080:
                        # Sustained render overruns select 1080p for the rest
                        # of this run. Keep projection aspect and avoid oscillation.
                        camera.slow_frames = max(0, camera.slow_frames + (3 if finished - started > .016 else -1))
                        if camera.slow_frames >= 90:
                            camera.gpu_height = 1080
                            camera.resize(sim, None)
                    if profile_file:
                        print(started, (rendered - started) * 1000, (finished - rendered) * 1000,
                              width, height, camera.renderer._mjr_context.offSamples, int(bgra is None),
                              sep=",", file=profile_file, flush=sequence % 60 == 0)
                    # Phase-lock to WPF's composition clock, allowing a full
                    # refresh for GPU work. Coast through delayed UI ticks.
                    tick = struct.unpack_from("<d", shared, 8)[0]
                    period = 1 / 60
                    next_frame += period
                    if 0 <= finished - tick < 2 * period:
                        phase_error = math.remainder(tick - next_frame, period)
                        next_frame += max(-.0015, min(.0015, phase_error * .5))
                    next_frame = max(next_frame, finished)
                    delay = next_frame - finished
                    if delay > 0:
                        time.sleep(delay)
        finally:
            camera.close()
            if profile_file:
                profile_file.close()


class PreviewProjection:
    def __init__(self, renderer):
        scene = renderer.scene
        camera = scene.camera[0]
        self.eye = (camera.pos + scene.camera[1].pos) / 2
        self.forward = camera.forward.copy()
        self.up = camera.up.copy()
        self.right = np.cross(self.forward, self.up)
        self.scale = (camera.frustum_top - camera.frustum_bottom) / camera.frustum_near
        self.aspect = renderer.width / renderer.height

    def point_on_plane(self, uv, z):
        ray = self.forward + self.scale * ((uv[0] - 0.5) * self.aspect * self.right + (0.5 - uv[1]) * self.up)
        if abs(ray[2]) < 0.04:
            return None
        distance = (z - self.eye[2]) / ray[2]
        return self.eye + distance * ray if 0 < distance < 45 else None


def projection_packet(renderer, projection=None, *, distance=None, observer=None):
    if projection is None:
        projection = PreviewProjection(renderer)
    return {"eye": projection.eye.tolist(), "forward": projection.forward.tolist(),
            "up": projection.up.tolist(), "right": projection.right.tolist(),
            "scale": projection.scale, "aspect": projection.aspect, "distance": distance,
            **({"grid_spacing": observer.grid_spacing, "observer_robot": observer.robot_label,
                "observer_gate": observer.gate_label, "observer_gate_index": observer.gate_index,
                "floor_width": float(2 * observer.floor_half[0]),
                "floor_depth": float(2 * observer.floor_half[1])} if observer else {})}


class CoursePreview:
    def __init__(self, sim, course, *, observer=False):
        self.sim = sim
        self.course = course
        self.camera = ObserverCamera(sim, course=course) if observer else OverviewCamera(sim)
        roots = sim.model.body_rootid
        robot_geoms = roots[sim.model.geom_bodyid] == roots[sim.drone_id]
        probe = mujoco.mj_name2id(sim.model, mujoco.mjtObj.mjOBJ_GEOM, "tello_editor_mount_probe")
        if probe >= 0:
            robot_geoms[probe] = False
        offsets = sim.data.geom_xpos[robot_geoms] - sim.data.xpos[sim.drone_id]
        radii = np.linalg.norm(offsets, axis=1) + sim.model.geom_rbound[robot_geoms]
        self.camera.follow_distance = 3.5 * float(np.max(radii, initial=0.1))
        visual_ids = np.flatnonzero(robot_geoms & (sim.model.geom_rgba[:, 3] > 0))
        if probe >= 0:
            visual_ids = np.asarray([i for i in visual_ids if not sim.model.geom(i).name.startswith("editor_")], dtype=int)
        if visual_ids.size and np.all(sim.model.geom_type[visual_ids] == mujoco.mjtGeom.mjGEOM_MESH):
            vertices = []
            for geom_id in visual_ids:
                mesh = sim.model.geom_dataid[geom_id]
                start = sim.model.mesh_vertadr[mesh]
                stop = start + sim.model.mesh_vertnum[mesh]
                rotation = sim.data.geom_xmat[geom_id].reshape(3, 3)
                offset = sim.data.geom_xpos[geom_id] - sim.data.xpos[sim.drone_id]
                vertices.append(sim.model.mesh_vert[start:stop] @ rotation.T + offset)
            points = np.concatenate(vertices)
            self.robot_preview_center = (points.min(axis=0) + points.max(axis=0)) / 2
            self.robot_preview_vertices = points - self.robot_preview_center
        else:
            self.robot_preview_center = np.zeros(3)
            self.robot_preview_vertices = None
        self.bodies = {sim.model.body(f"course_{index + 1}").id: index for index in range(len(course))}
        self.materials = sim.model.geom_matid.copy()
        self.colors = sim.model.geom_rgba.copy()
        self.selected = None
        self.drag = None

    def set_view(self, azimuth=0, elevation=0, zoom=0, pan=(0, 0, 0), robot=False):
        self.camera.minimum_distance = min(0.75, self.camera.follow_distance * 0.42) if robot else 0.75
        self.camera.preview_center = self.robot_preview_center if robot else np.zeros(3)
        self.camera.preview_vertices = self.robot_preview_vertices if robot else None
        self.camera.follow_weight = float(robot)
        self.camera.follow_target[:] = (self.sim.data.xpos[self.sim.drone_id] + self.camera.preview_center
                                        if robot else self.camera.target)
        if robot:
            azimuth += self.sim.robot_model.preview_azimuth_offset_deg
        self.camera.view = (azimuth, elevation - (12 if robot else 0), zoom, robot, *pan)

    def pick_body(self, point, hit):
        sim = self.sim
        scene = self.camera.renderer.scene
        ids = [np.zeros(1, dtype=np.int32) for _ in range(3)]
        return mujoco.mjv_select(sim.model, sim.data, self.camera.scene_option,
                                self.camera.renderer.width / self.camera.renderer.height,
                                point[0], 1 - point[1], scene, hit, *ids)

    def select(self, point, mode):
        hit = np.zeros(3)
        body = self.pick_body(point, hit)
        self.selected = self.bodies.get(body)
        self.drag = None
        if self.selected is None or mode == "inspect":
            return
        self.drag = (point, mode, hit, PreviewProjection(self.camera.renderer), self.course[self.selected].copy())

    def selection_visible(self, body, geometry, projection):
        # Test in the rendered scene so foreground geometry can hide the editor label.
        hit = np.zeros(3)
        for center in self.sim.data.geom_xpos[geometry]:
            delta = center - projection.eye
            depth = delta @ projection.forward
            if depth <= 0.05:
                continue
            u = 0.5 + (delta @ projection.right) / (depth * projection.scale * projection.aspect)
            v = 0.5 - (delta @ projection.up) / (depth * projection.scale)
            if 0 <= u <= 1 and 0 <= v <= 1 and self.pick_body((u, v), hit) == body:
                return True
        return False

    def move(self, point):
        if self.drag is None:
            return None
        start, mode, hit, projection, original = self.drag
        item = original.copy()
        if point == start:
            self.place(item)
            return item
        if mode == "yaw":
            angle = original.get("yaw_deg", 0) + (point[0] - start[0]) * 200
            item["yaw_deg"] = (round(angle, 1) + 180) % 360 - 180
            item["yaw_deg"] = round(item["yaw_deg"], 1)
        elif mode == "height":
            minimum = course_minimum_height(original)
            depth = float((hit - projection.eye) @ projection.forward)
            item["z"] = max(minimum, round(original["z"] + (start[1] - point[1]) * projection.scale * depth, 3))
        else:
            anchor = projection.point_on_plane(start, hit[2])
            target = projection.point_on_plane(point, hit[2])
            if anchor is None or target is None:
                return None
            item["x"] = round(original["x"] + float(target[0] - anchor[0]), 3)
            item["y"] = round(original["y"] + float(target[1] - anchor[1]), 3)
        self.place(item)
        return item

    def dropped_object(self, kind, point):
        position = PreviewProjection(self.camera.renderer).point_on_plane(point, 0)
        if position is None:
            return None
        x, y = (round(float(coordinate), 3) for coordinate in position[:2])
        return {"kind": kind, "x": x, "y": y, "z": 1.65 if kind == "gate" else 0.25}

    def place(self, item):
        sim = self.sim
        index = self.selected
        self.course[index] = item
        name = f"course_{index + 1}"
        mocap = sim.model.body(name).mocapid[0]
        sim.data.mocap_pos[mocap] = [item["x"], item["y"], item["z"]]
        sim.data.mocap_quat[mocap] = yaw_quaternion(item.get("yaw_deg", 0))
        if item["kind"] == "gate":
            z = item["z"]
            stand = max(0.001, z - course_minimum_height(item) - 0.055)
            for side in (-1, 1):
                sim.model.geom(f"{name}_foot_{side}").pos[2] = 0.030 - z
                sim.model.geom(f"{name}_stripe_{side}").pos[2] = 0.057 - z
                geom = sim.model.geom(f"{name}_stand_{side}")
                geom.pos[2] = 0.055 + stand / 2 - z
                geom.size[2] = stand / 2
        mujoco.mj_forward(sim.model, sim.data)

    def frame(self, shared=None):
        sim = self.sim
        observer = self.camera if isinstance(self.camera, ObserverCamera) else None
        selected = self.selected if observer is None else None
        if observer is None:
            sim.model.geom_matid[:] = self.materials
            sim.model.geom_rgba[:] = self.colors
        dimensions = None
        if selected is not None:
            body = sim.model.body(f"course_{selected + 1}").id
            highlight = (sim.model.geom_bodyid == body) & (sim.model.geom_contype != 0)
            if np.any(highlight):
                centers, half_sizes = sim.model.geom_pos[highlight], sim.model.geom_size[highlight]
                dimensions = (np.max(centers + half_sizes, axis=0)
                              - np.min(centers - half_sizes, axis=0)).tolist()
            if self.course[selected]["kind"] != "gate":
                sim.model.geom_matid[highlight] = -1
                sim.model.geom_rgba[highlight] = [1, 0.65, 0.22, 1]
        item = None if selected is None else self.course[selected]
        image = self.camera.frame(sim)
        projection = PreviewProjection(self.camera.renderer)
        packet = {"selected": selected, "item": item, "dimensions": dimensions,
                  "selection_visible": selected is not None and self.selection_visible(body, highlight, projection),
                  "projection": projection_packet(self.camera.renderer, projection,
                                                  distance=self.camera.camera.distance, observer=observer)}
        if shared is None:
            packet["overview"] = encode_overview(image)
        else:
            height, width = image.shape[:2]
            struct.pack_into("<ii", shared, 4, width, height)
            shared.seek(LiveOverview.HEADER)
            shared.write(memoryview(image).cast("B"))
        return packet


MANUFACTURER_BATTERIES = SCENE.parent / "components" / "batteries"


def load_battery(path):
    return ComponentDefinition.load(path, manufacturer_directory=MANUFACTURER_BATTERIES)


def battery_catalog(user_directory):
    sources = [(MANUFACTURER_BATTERIES, "components/batteries")]
    if user_directory is not None:
        sources.append((user_directory, "user/components/batteries"))
    for directory, prefix in sources:
        for path in sorted(directory.glob("*.json")):
            try:
                component = load_battery(path)
            except (OSError, ValueError) as error:
                print(error, file=sys.stderr)
                continue
            yield {
                "component_id": component.component_id,
                "definition_ref": f"{prefix}/{path.name}",
                "definition_sha256": hashlib.sha256(path.read_bytes()).hexdigest(),
                "manufacturer": component.manufacturer,
                "sku": component.sku,
                "display_name": component.display_name,
                "specification": asdict(component.specification),
            }


def edit_course(args, stream):
    user_directory = args.user_batteries
    scenario = args.scenario_data
    initial_course = validate_course(json.loads(args.course_json))
    course_x = [0, *(item["x"] for item in initial_course)]
    overview_center = (min(course_x) + max(course_x)) / 2 if initial_course else (0 if args.world_preset == "empty" else 2.8)

    battery = load_battery(args.battery) if args.battery is not None else None
    position = args.battery_position_m

    from simulation.model.robot_definition import RobotDefinition
    from simulation.model.tello_mount_preview import (add_preview_parts, check_placement, draft_mass_properties,
                                                     paint_studio_floor, prepare_studio_scene)

    component_workspace = args.robot_preview and args.robot_model.model_id == "ryze_tello"
    laboratory_preview = args.observer_preview and args.world_preset == "tello_laboratory"
    configuration = args.component_configuration if component_workspace or laboratory_preview else None
    root_body = RobotDefinition.load(args.robot_model.manifest_path).root_body if component_workspace else None

    def create_preview(course, payload, mounting, component_config=None):
        preview_course = [] if component_workspace else course
        base_scene = compose_scene(args.robot_model, preview_course, editable=True, overview_center=overview_center,
                                 world_preset="empty" if component_workspace else args.world_preset,
                                 laboratory_file=args.laboratory_file, robot_pose=args.robot_pose)
        preview_scene = (add_preview_parts(prepare_studio_scene(base_scene), root_body, component_config)
                         if component_workspace else base_scene)
        sim = Simulation(scene_xml=preview_scene, battery=payload, battery_position_m=mounting,
                         robot_model_id=args.robot_model.model_id, preview_only=True,
                         component_configuration=component_config, render=not component_workspace)
        try:
            if scenario and not args.robot_pose:
                sim.data.qpos[:2] += scenario["initial_offset_m"]
                mujoco.mj_forward(sim.model, sim.data)
            if component_workspace:
                paint_studio_floor(sim.model)
                for mount in component_config.experimental_attachments:
                    sim.model.geom(f"component_{mount.sensor_id}").rgba[3] = 0
            preview = CoursePreview(sim, preview_course, observer=args.observer_preview)
            preview.component_base_scene = base_scene if component_workspace else None
            preview.camera.direct_rgb = args.overview_map is not None
            preview.camera.editor_studio = component_workspace
            preview.camera.resize(sim, args.preview_size or ((960, 640) if component_workspace else None))
            return preview
        except Exception:
            sim.close()
            raise

    editor = create_preview(initial_course, battery, position, configuration)
    shared = None
    try:
        if args.overview_map:
            shared = mmap.mmap(-1, LiveOverview.HEADER + 2_500_000 * 3, tagname=args.overview_map)
        if args.robot_preview:
            editor.set_view(robot=True)
        frame = editor.frame(shared)
        payload_mass = battery.specification.approximate_mass_kg if battery is not None else 0
        robot = editor.sim.robot_properties
        frame["effective_mass_kg"] = robot["total_mass_kg"]
        frame["default_total_mass_kg"] = robot["total_mass_kg"] - payload_mass
        motor_xy = np.asarray([rotor["position_body_m"][:2] for rotor in robot["rotors"]])
        frame["robot_preview"] = {
            "model_id": editor.sim.robot_model_id,
            "motor_count": len(motor_xy),
            "motor_spacing_xy_m": np.ptp(motor_xy, axis=0).tolist() if len(motor_xy) >= 2 else None,
            "wheelbase_m": (float(np.linalg.norm(motor_xy[:, None] - motor_xy[None, :], axis=2).max())
                            if len(motor_xy) >= 2 else None),
            "cameras": list(robot["camera_vertical_fov_deg"]),
        }
        if component_workspace:
            frame["tello_components"] = tello_component_preview(editor.sim, editor.component_base_scene, configuration)
        if shared is not None and not args.observer_preview and not component_workspace:
            frame["battery_catalog"] = list(battery_catalog(user_directory))
        print(json.dumps(frame), file=stream, flush=True)
        for line in sys.stdin:
            message = json.loads(line)
            command = message["command"]
            commit = False
            replacement = None
            notice = None
            created = None
            if command == "component_placement" and component_workspace:
                properties = {}
                try:
                    if configuration.mode != "creative":
                        raise ValueError("Switch to Creative to mount an experimental sensor.")
                    mount = check_placement(editor.sim, message["mount"])
                    properties = draft_mass_properties(editor.sim, configuration, mount)
                except ValueError as error:
                    notice = str(error)
                print(json.dumps({"command": command, "revision": message["revision"], "notice": notice, **properties}),
                      file=stream, flush=True)
                continue
            if command == "drop":
                item = editor.dropped_object(message["kind"], message["point"])
                if item is None:
                    notice = "Drop the part over the floor of the 3D view."
                else:
                    replacement = [*editor.course, item]
                    selected = len(editor.course)
            elif command == "replace":
                replacement = message["course"]
                selected = message["selected"]
            if replacement is not None:
                course = validate_course(replacement)
                view = editor.camera.view
                editor.camera.close()
                editor.sim.close()
                editor = None
                editor = create_preview(course, battery, position, configuration)
                editor.camera.view = view
                editor.selected = selected
            elif command == "battery":
                try:
                    path = message["definition"]
                    candidate = load_battery(path) if path is not None else None
                    mounting = message["position_m"]
                    updated = create_preview(editor.course, candidate, mounting, configuration)
                except (ValueError, OSError) as error:
                    notice = str(error)
                else:
                    updated.camera.view = editor.camera.view
                    updated.camera.follow_weight = editor.camera.follow_weight
                    updated.camera.follow_target[:] = editor.camera.follow_target
                    updated.selected = editor.selected
                    editor.camera.close()
                    editor.sim.close()
                    editor = updated
                    battery, position = candidate, mounting
            elif command == "component_configuration" and component_workspace:
                try:
                    candidate = ComponentConfiguration.from_data(message.get("configuration"))
                    if message.get("placement") is not None:
                        check_placement(editor.sim, message["placement"])
                    updated = create_preview(editor.course, battery, position, candidate)
                    if message.get("validate_assembly"):
                        try:
                            for mount in candidate.experimental_attachments:
                                check_placement(updated.sim, mount.to_data())
                        except ValueError:
                            updated.camera.close()
                            updated.sim.close()
                            raise
                except (ValueError, OSError) as error:
                    notice = str(error)
                else:
                    updated.set_view(robot=True)
                    updated.camera.view = editor.camera.view
                    updated.camera.follow_weight = editor.camera.follow_weight
                    updated.camera.follow_target[:] = editor.camera.follow_target
                    editor.camera.close()
                    editor.sim.close()
                    editor = updated
                    configuration = candidate
            elif command == "create_battery":
                try:
                    if user_directory is None:
                        raise ValueError("user battery directory is unavailable")
                    created = ComponentDefinition.create_battery_variant(
                        user_directory, MANUFACTURER_BATTERIES, **message["variant"])
                except (OSError, ValueError) as error:
                    notice = str(error)
            elif command == "view":
                camera = editor.camera
                if args.observer_preview:
                    view = (message["azimuth"], message["elevation"], message["zoom"], False, *view_pan(message))
                    camera.apply_view(editor.sim, view, observer_options({**message, "animate": False}))
                else:
                    editor.set_view(message["azimuth"], message["elevation"], message["zoom"], view_pan(message),
                                    robot=message.get("robotPreview") is True)
                size = preview_size(message.get("size"))
                if size is not None:
                    editor.camera.resize(editor.sim, size)
                    args.preview_size = size
            elif command == "select_index":
                index = message["selected"]
                editor.selected = index if type(index) is int and 0 <= index < len(editor.course) else None
                editor.drag = None
            elif command == "select":
                editor.select(message["point"], message["mode"])
            elif command in ("move", "end"):
                editor.move(message["point"])
                if command == "end":
                    commit = editor.drag is not None
                    editor.drag = None
            elif command == "cancel" and editor.drag is not None:
                editor.place(editor.drag[-1])
                editor.drag = None
            elif command == "clear":
                editor.selected = None
            frame = {**editor.frame(shared), "commit": commit, "command": command}
            if command == "component_configuration" and component_workspace and notice is None:
                frame["tello_components"] = tello_component_preview(editor.sim, editor.component_base_scene, configuration)
            if command == "battery":
                frame["effective_mass_kg"] = editor.sim.robot_properties["total_mass_kg"]
            if replacement is not None:
                frame["course"] = editor.course
            if created is not None:
                frame["battery_catalog"] = list(battery_catalog(user_directory))
                frame["created_battery_id"] = created.stem
            if notice:
                frame["notice"] = notice
            print(json.dumps(frame), file=stream, flush=True)
    finally:
        if shared is not None:
            shared.close()
        if editor is not None:
            editor.camera.close()
            editor.sim.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    controller = parser.add_mutually_exclusive_group()
    controller.add_argument("--mission", type=Path)
    parser.add_argument("--auto-tello", action="store_true", help="Resolve a Tello Python controller at runtime")
    controller.add_argument("--tello-sdk", type=Path, help="Run a Python controller against the loopback Tello SDK")
    parser.add_argument("--tello-video", action="store_true", help="Enable optional H.264 SDK video for this run")
    parser.add_argument("--tello-edu-pads", type=Path, help="Opt into simulated EDU downward mission pads from JSON")
    controller.add_argument("--native-controller", type=Path, help="Explicitly select a native SIL executable")
    parser.add_argument("--native-timeout-s", type=float, default=0.5)
    parser.add_argument("--native-camera-rate-hz", type=float, help="Opt in to SIL2 raw forward-camera frames")
    scenario = parser.add_mutually_exclusive_group()
    scenario.add_argument("--scenario", type=Path)
    scenario.add_argument("--scenario-json")
    parser.add_argument("--course-json", default="[]")
    parser.add_argument("--laboratory-file", type=Path)
    parser.add_argument("--world-preset", choices=("hangar", "empty", "tello_laboratory"), default="hangar")
    parser.add_argument("--robot-model", dest="robot_model_id")
    parser.add_argument("--record", type=Path)
    parser.add_argument("--steps", type=int)
    parser.add_argument("--imu-rate-hz", type=float, help="Enable the ideal virtual IMU at this sampling rate")
    parser.add_argument("--downward-range", action="store_true", help="Enable the ideal body-downward range sensor")
    parser.add_argument("--low-level-control", action="store_true", help="Use the mission's direct rotor commands")
    mass_model = parser.add_mutually_exclusive_group()
    mass_model.add_argument("--total-mass-kg", type=positive_mass_kg,
                            help="Scale a supported robot to this total mass in kilograms")
    mass_model.add_argument("--battery", type=Path, help="Battery component definition JSON")
    parser.add_argument("--battery-position-m", type=float, nargs=3, metavar=("X", "Y", "Z"),
                        help="Battery centre in body-frame metres")
    parser.add_argument("--interactive-view", action="store_true")
    parser.add_argument("--edit-course", action="store_true")
    parser.add_argument("--robot-preview", action="store_true")
    configurations = parser.add_mutually_exclusive_group()
    configurations.add_argument("--component-configuration", type=Path, help="Saved Tello component configuration")
    configurations.add_argument("--component-configuration-json", help="Tello component configuration snapshot")
    parser.add_argument("--observer-preview", action="store_true")
    parser.add_argument("--user-batteries", type=Path)
    parser.add_argument("--preview-size", type=int, nargs=2)
    parser.add_argument("--overview-map")
    parser.add_argument("--world-poses", action="store_true")
    parser.add_argument("--forward-map")
    parser.add_argument("--mirror", type=json.loads)
    parser.add_argument("--describe-tello", action="store_true")
    parser.add_argument("--robot-pose", type=float, nargs=4, metavar=("X","Y","Z","HEADING"))
    args = parser.parse_args()
    if args.describe_tello:
        from simulation.model.tello_world import assembly
        print(json.dumps(assembly(args.component_configuration_json), separators=(",",":")))
        return
    if args.world_preset=="tello_laboratory" and not args.edit_course and args.robot_pose is None:
        parser.error("Place My Robot in the laboratory before running.")
    if args.robot_pose and (args.robot_model_id!="ryze_tello" or not all(np.isfinite(args.robot_pose))):
        parser.error("Invalid Tello initial pose.")
    if args.auto_tello and (args.mission is None or args.robot_model_id != "ryze_tello"):
        parser.error("--auto-tello requires a Tello Python mission")
    if args.tello_video and args.tello_sdk is None and not args.auto_tello:
        parser.error("--tello-video requires a Tello SDK or automatic run")
    if args.tello_sdk is not None and (args.low_level_control or args.imu_rate_hz is not None or args.downward_range):
        parser.error("Tello SDK uses the stock Tello sensors and flight controller")
    if args.native_camera_rate_hz is not None and args.native_controller is None:
        parser.error("--native-camera-rate-hz requires --native-controller")
    if args.preview_size and preview_size(args.preview_size) is None:
        parser.error(f"preview size must be within {MAX_VIEWPORT_DIMENSION} pixels per axis "
                     f"and {MAX_VIEWPORT_PIXELS:,} pixels total")
    if (args.battery is None) != (args.battery_position_m is None):
        parser.error("--battery and --battery-position-m must be supplied together")
    if args.edit_course and (args.imu_rate_hz is not None or args.downward_range
                             or args.low_level_control or args.native_controller is not None):
        parser.error("virtual sensors and low-level control apply to flights")
    configuration_path = args.component_configuration
    configuration_json = args.component_configuration_json
    if configuration_path is not None or configuration_json is not None:
        laboratory_preview = args.observer_preview and args.world_preset == "tello_laboratory"
        if args.robot_model_id != "ryze_tello" or (args.edit_course and not (args.robot_preview or laboratory_preview)):
            parser.error("component configuration requires a Tello Robot preview, laboratory observer or flight")
        if args.battery is not None or args.total_mass_kg is not None:
            parser.error("component configuration cannot be combined with a mass override")
    args.component_configuration = None
    if args.edit_course and args.total_mass_kg is not None:
        parser.error("--total-mass-kg applies to flights")
    if not args.edit_course and all(
            source is None for source in (args.mission, args.native_controller, args.tello_sdk)):
        parser.error("a flight requires one controller source")
    args.controller_interface = None
    if not args.edit_course:
        if args.tello_sdk is not None:
            args.controller_interface = "tello_sdk"
        elif args.native_controller is not None:
            args.controller_interface = "native_sil1" if args.native_camera_rate_hz is None else "native_sil2"
        else:
            args.controller_interface = "python_direct_rotor" if args.low_level_control else "python_mission"
    try:
        args.robot_model = get_robot_model(args.robot_model_id)
        if args.robot_model.model_id == "ryze_tello":
            if configuration_path is not None:
                args.component_configuration = ComponentConfiguration.load(configuration_path)
            elif configuration_json is not None:
                args.component_configuration = ComponentConfiguration.from_data(json.loads(configuration_json))
            else:
                args.component_configuration = ComponentConfiguration("ryze_tello")
            if args.component_configuration.robot_id != args.robot_model.model_id:
                raise ValueError("component configuration belongs to a different robot model")
        args.robot_model.require_mass_configuration(battery=args.battery, total_mass_kg=args.total_mass_kg)
        args.scenario_data = (load_scenario(args.scenario) if args.scenario else
                              parse_scenario(args.scenario_json) if args.scenario_json else None)
        if args.scenario_data and args.robot_pose:
            args.scenario_data = {**args.scenario_data, "initial_offset_m": [0.,0.]}
        if args.scenario_data and args.scenario_data.get("camera_dropout") is not None:
            args.robot_model.require(cameras=("downward",))
        sensors = [name for name, enabled in (("imu", args.imu_rate_hz is not None),
                                               ("downward_range", args.downward_range)) if enabled]
        args.robot_model.require(controller=args.controller_interface, sensors=sensors,
                                 cameras=("forward",) if args.controller_interface == "native_sil2" else ())
        # A Python mission can execute arbitrary code when imported. Check
        # the configured assembly before importing it. SDK flights validate
        # in TelloFlight.open before binding or spawning their child.
        if (not args.edit_course and args.tello_sdk is None and (args.robot_pose or
                (args.mission is not None and args.component_configuration is not None and args.component_configuration.has_installations))):
            course = validate_course(json.loads(args.course_json))
            with closing(Simulation(robot_model_id=args.robot_model.model_id, scene_xml=flight_scene(args, course),
                                    preview_only=True, render=False,
                                    component_configuration=args.component_configuration)) as checked:
                if args.robot_pose:
                    from simulation.model.tello_world import validate_resting_pose
                    validate_resting_pose(checked)
    except (OSError, ValueError) as exc:
        parser.error(str(exc))
    stream = sys.stdout
    with redirect_stdout(sys.stderr):
        if args.edit_course:
            edit_course(args, stream)
        elif args.tello_sdk is not None:
            run_tello_sdk(args, stream)
        elif args.auto_tello:
            run_tello_python(args, stream)
        elif args.native_controller is not None:
            args.low_level_control = True
            with NativeController(args.native_controller, args.native_timeout_s) as native:
                run(args, stream, native)
                if native.failure:
                    print(f"Native SIL disabled: {native.failure}", file=sys.stderr)
        else:
            from simulation.control.python_mission import managed_mission

            with managed_mission(args.mission) as mission:
                run(args, stream, mission)


def advance_tello_propellers(angles, model, steps):
    """Integrate estimated RPM from the thrust applied at each simulation step."""
    if not steps:
        return angles
    thrust = np.asarray(steps if isinstance(steps, RotorSamples) else [step["rotor_ctrl"] for step in steps])
    fraction = np.clip(thrust / model.actuator_ctrlrange[:, 1], 0, 1)
    # Thrust is approximately proportional to RPM squared. 12,000 RPM at
    # full thrust is an uncalibrated visual estimate. Rotor spin opposes
    # the reaction torque applied to the aircraft.
    spin = -np.sign(model.actuator_gear[:, 5])
    return angles + spin * (12000 / 60 * math.tau * model.opt.timestep) * np.sqrt(fraction).sum(axis=0)


def create_tello_review_view(sim):
    sim.propeller_angles = np.zeros(sim.model.nu)
    view = OverviewCamera(sim, frame_live_robot=True)
    view.camera.azimuth = 135
    view.camera.elevation = -32
    view.camera.distance = view.live_robot_radius * 4
    return view


def tello_review_frame(view, sim):
    view.camera.lookat[:] = sim.data.xpos[sim.drone_id]
    return view.render(sim, view.camera)


class LaboratoryJudge(CourseJudge):
    """Observe contacts and plane crossings without exposing pose to the controller."""

    def __init__(self, sim, path):
        super().__init__(sim, [])
        self.robot = sim.model.body_rootid[sim.model.geom_bodyid] == sim.drone_id
        for index, obj in enumerate(json.loads(path.read_text(encoding="utf-8")), 1):
            body = sim.model.body(f"lab_asset_{index-1}")
            for gid in range(int(body.geomadr[0]), int(body.geomadr[0]+body.geomnum[0])):
                self.geometry[gid] = index
            opening = obj.get("opening")
            if opening:
                right, up = np.array(opening["right"]), np.array(opening["up"])
                self.gates.append((index, np.array(opening["center"]), np.cross(up, right),
                                   right/(right@right), up/(up@up), opening["ring"]))
        self.crossed = set()

    def update(self, sim):
        now = sim.data.time
        touching = set()
        for contact in sim.data.contact:
            a, b = contact.geom
            if contact.dist > 0 or self.robot[a] == self.robot[b]:
                continue
            other = b if self.robot[a] else a
            if other in self.geometry:
                touching.add(self.geometry[other])
            elif sim.model.geom(other).name != "ground":
                touching.add(0)
        self.score_contacts(touching, now)
        current = sim.data.qpos[:3]
        for index, center, normal, right, up, ring in self.gates:
            if index in self.crossed:
                continue
            a, b = (self.position-center)@normal, (current-center)@normal
            if (a < 0) == (b < 0):
                continue
            fraction = a/(a-b)
            offset = self.position + fraction*(current-self.position) - center
            x, z = offset@right, offset@up
            if (x*x+z*z <= 1 if ring else max(abs(x),abs(z)) <= 1):
                self.crossed.add(index)
                self.passed += 1
                t = now - (1-fraction)*sim.model.opt.timestep
                self.events.append(dict(kind="gate", object=index, time_s=t,
                                        offset_m=offset.tolist(), position_m=(offset+center).tolist()))
                if self.passed == len(self.gates):
                    self.finish_s = t-self.started_s
        self.position[:] = current


def flight_scene(args, course):
    return (compose_scene(args.robot_model, course, world_preset=args.world_preset,
                        laboratory_file=args.laboratory_file, robot_pose=args.robot_pose)
            if course or args.world_preset != "hangar" else None)


def run_tello_python(args, stream):
    from queue import Empty, Queue

    from simulation.control.python_mission import PythonMission
    from simulation.studio_tello import STATE_PORT, controller_process
    from simulation.tello_sdk import command_socket

    with (command_socket(0, STATE_PORT) as udp,
          controller_process(args.mission, udp, args.tello_video, automatic=True) as child):
        pending = view_commands = None
        if args.interactive_view:
            pending, stopped = deque(maxlen=1), Event()
            view_commands = (pending, stopped)
            Thread(target=read_view_commands, args=(sys.stdin.fileno(), pending, stopped), daemon=True).start()
            selection = Queue(maxsize=1)
            Thread(target=lambda: selection.put(child.stdout.readline().strip()), daemon=True).start()
            while not stopped.is_set():
                try:
                    mode = selection.get(timeout=.05)
                    break
                except Empty:
                    continue
            if stopped.is_set():
                return
        else:
            mode = child.stdout.readline().strip()
        if mode in ("sdk", "raw-sdk"):
            args.controller_interface = "tello_sdk"
            run_tello_sdk(args, stream, automatic=(udp, child), raw_udp=mode == "raw-sdk",
                          view_commands=view_commands)
        elif mode == "mission":
            print(json.dumps({"controller_mode": "mission"}), file=stream, flush=True)
            run(args, stream, PythonMission(child), pending=pending)
            child.stdin.close()
            if child.wait(timeout=5):
                raise SystemExit(13)
        elif mode or child.wait():
            print("Managed Python controller could not start. See controller output.", file=sys.stderr)
            raise SystemExit(13)


def run_tello_sdk(args, stream, *, automatic=None, raw_udp=False, view_commands=None):
    from simulation.control.module_camera_capture import ModuleCameraCapture
    from simulation.control.tello_flight import TelloFlight
    from simulation.model.tello_camera_module import camera_sensor
    from simulation.studio_tello import STATE_PORT, controller_process, describe_connection, validate_controller
    from simulation.tello_sdk import TelloSdk, command_socket

    try:
        validate_controller(args.tello_video, **({"check_listener_ports": False} if raw_udp else {}))
    except (OSError, ValueError) as error:
        print(error, file=sys.stderr)
        raise SystemExit(12) from None

    course = validate_course(json.loads(args.course_json))
    scene = args.robot_model.scene_path
    scene_xml = flight_scene(args, course)
    from simulation.control.tello_pads import MissionPads, add_pad_geometry, load_pads
    pad_path = args.tello_edu_pads or os.environ.get("MANEUVER_STUDIO_TELLO_EDU_PADS")
    with ExitStack() as stack:
        try:
            pads = load_pads(Path(pad_path)) if pad_path else None
            if pads:
                scene_xml = add_pad_geometry(scene_xml or build_scene(scene, []), pads)
            flight = stack.enter_context(TelloFlight.open(scene_xml=scene_xml, render=not args.world_poses or not args.forward_map,
                                                           component_configuration=args.component_configuration))
        except (OSError, ValueError) as error:
            print(f"Tello configuration rejected: {error}", file=sys.stderr)
            raise SystemExit(2) from None
        if args.robot_pose:
            from simulation.model.tello_world import validate_resting_pose
            validate_resting_pose(flight.sim)
        udp = automatic[0] if automatic is not None else stack.enter_context(command_socket(0, STATE_PORT))
        sim = flight.sim
        sim.mirror = getattr(args, "mirror", None)
        sample_path = None
        camera = camera_sensor(sim.model)
        sensors = {sensor.sensor_id: asdict(sensor) for sensor in sim.module_sensors}
        if camera is not None:
            sensors[camera[1].sensor_id] = asdict(camera[1])
        published = {}
        if sensors:
            sample_path = Path(stack.enter_context(TemporaryDirectory(prefix="maneuver-sensors-"))) / "snapshot.json"
            sample_path.write_text(json.dumps({"sensors": sensors, "readings": {}}), encoding="utf-8")
        if args.scenario_data is not None:
            sim.scenario = args.scenario_data
            sim.data.qpos[:2] += sim.scenario["initial_offset_m"]
            mujoco.mj_forward(sim.model, sim.data)
        if args.world_preset == "tello_laboratory" and args.laboratory_file:
            sim.course = LaboratoryJudge(sim, args.laboratory_file)
        elif course:
            sim.course = CourseJudge(sim, course)

        sim.propeller_angles = np.zeros(sim.model.nu)
        review_view = None if args.world_poses or not args.record else create_tello_review_view(sim)
        pending, stopped = view_commands if view_commands is not None else (None, Event())
        if args.overview_map:
            view = LiveOverview(sim, args.overview_map, args.preview_size, stopped=stopped,
                                course=course, world_poses=args.world_poses, pending=pending)
        else:
            view = ObserverCamera(sim, course=course)
            if pending is None:
                Thread(target=read_view_commands, args=(sys.stdin.fileno(), view.pending, stopped), daemon=True).start()
            else:
                view.pending = pending

        with closing(view), ExitStack() as capture_stack:
            log = capture_stack.enter_context(closing(FlightLog(args.record, sim, scene))) if args.record else None
            if stopped.is_set():
                return
            capture = None
            if camera is not None:
                capture = capture_stack.enter_context(closing(ModuleCameraCapture(
                    sim, *camera, sample_path.parent, args.record)))
                capture.submit(sim)
            profile = MissionPads(flight, pads) if pads else None
            sdk = TelloSdk(udp, flight, djitellopy=not raw_udp, raw_udp=raw_udp,
                           video_enabled=args.tello_video, pads=profile)
            commands = []
            next_frame = 0.0

            shared = None
            if args.world_poses and args.forward_map:
                from simulation.studio_forward import StudioForward
                shared = capture_stack.enter_context(closing(StudioForward(sdk.video, args.forward_map,
                                                                          recording=log is not None)))

            # The review camera and telemetry retain their original cadence.
            # Only the review worker waits for the matching forward exposure.
            pending_preview = None
            review_data = None
            if args.world_poses and log is not None:
                from concurrent.futures import ThreadPoolExecutor
                from simulation.engine import WIDTH, HEIGHT

                pool = capture_stack.enter_context(ThreadPoolExecutor(1, thread_name_prefix="Preview"))
                model = copy(sim.model)
                model.vis.quality.offsamples = 0
                renderer = pool.submit(create_renderer, model, width=WIDTH, height=HEIGHT).result()
                capture_stack.callback(lambda: pool.submit(renderer.close).result())
                initial = SimpleNamespace(model=model, data=sim.data, renderer=renderer,
                                          drone_id=sim.drone_id, robot_model_id=sim.robot_model_id)
                review_view = create_tello_review_view(initial)

            def deliver(sample, steps, exposure=None):
                if exposure is None:
                    forward = Simulation.frame(sample, sample.forward_camera_id)
                else:
                    # Preserve the log's 4:3 field at the same vertical FOV.
                    rgb = exposure.result()
                    width = rgb.shape[0] * WIDTH // HEIGHT
                    left = (rgb.shape[1] - width) // 2
                    crop = cv2.resize(rgb[:, left:left+width], (WIDTH, HEIGHT), interpolation=cv2.INTER_AREA)
                    forward = cv2.cvtColor(crop, cv2.COLOR_RGB2BGR)
                overview = tello_review_frame(review_view, sample)
                row = log.record(sample, None, None, steps, forward=forward, overview=overview)
                frame = flight_frame(sample, row, None, None, None)
                if shared is None and (not args.overview_map or not view.preview_mask & 1):
                    frame["forward"] = encode_preview(forward)
                if not args.overview_map:
                    frame["overview"] = encode_overview(view.frame(sample), live=True)
                    frame["projection"] = projection_packet(view.renderer, view.projection,
                                                            distance=view.camera.distance, observer=view)
                print(json.dumps(frame), file=stream, flush=True)

            def publish(force=False):
                nonlocal next_frame, pending_preview, review_data
                # Continue sampling even before SDK connection and after streamoff.
                # Same-timestamp requests reuse the future from the physics tick.
                exposure = shared.capture(sim.data, final=force) if shared is not None else None
                if log is None:
                    if not force and sim.data.time + 1e-9 < next_frame:
                        return
                    next_frame = sim.data.time + .10
                    need_preview = shared is None and (not args.overview_map or not view.preview_mask & 1)
                    forward = sim.frame(sim.forward_camera_id) if need_preview else None
                    frame = flight_frame(sim, live_course_row(sim), None, forward, None)
                    if not args.overview_map:
                        frame["overview"] = encode_overview(view.frame(sim), live=True)
                        frame["projection"] = projection_packet(view.renderer, view.projection,
                                                                distance=view.camera.distance, observer=view)
                    print(json.dumps(frame), file=stream, flush=True)
                    return
                if pending_preview is not None:
                    if not force and not pending_preview.done():
                        return
                    pending_preview.result()
                    pending_preview = None
                if not commands or (not force and sim.data.time + 1e-9 < next_frame):
                    return
                if shared is not None and exposure is None:
                    return
                next_frame = sim.data.time + 0.10
                if args.world_poses:
                    # Sample only on admission. Retain every step and judge event
                    # between samples, even if a slow display skips a deadline.
                    # The prior review job has finished, so it no longer reads this buffer.
                    if review_data is None:
                        review_data = mujoco.MjData(model)
                    mujoco.mj_copyData(review_data, model, sim.data)
                    course_sample = None
                    if sim.course is not None:
                        race = sim.course.take_sample(sim.data.time)
                        course_sample = SimpleNamespace(take_sample=lambda _: race)
                    sample = SimpleNamespace(
                        model=model, data=review_data, renderer=renderer, drone_id=sim.drone_id,
                        robot_model_id=sim.robot_model_id, robot_model=sim.robot_model,
                        forward_camera_id=sim.forward_camera_id, mirror=sim.mirror, _onboard_scene_option=sim._onboard_scene_option,
                        propeller_angles=sim.propeller_angles.copy(), landing_state=sim.landing_state,
                        altitude=sim.altitude, camera_available=sim.camera_available, course=course_sample,
                        range_sample=getattr(sim, "range_sample", None), height_target=sim.height_target,
                        horizontal_velocity_target=sim.horizontal_velocity_target.copy())
                    pending_preview = pool.submit(deliver, sample, commands.copy(), exposure)
                    if force:
                        pending_preview.result()
                else:
                    deliver(sim, commands)
                commands.clear()

            def on_batch(batch):
                nonlocal published
                if capture is not None:
                    capture.submit(sim)
                if sample_path is not None and sim.module_readings != published:
                    pending = sample_path.with_suffix(".tmp")
                    readings = {sensor_id: asdict(reading) for sensor_id, reading in sim.module_readings.items()}
                    pending.write_text(json.dumps({"sensors": sensors, "readings": readings}), encoding="utf-8")
                    try:
                        pending.replace(sample_path)
                    except PermissionError:
                        # Windows may have the old snapshot open during a controller poll.
                        pass
                    else:
                        published = sim.module_readings.copy()
                sim.propeller_angles = advance_tello_propellers(sim.propeller_angles, sim.model, batch)
                if log is not None:
                    commands.extend(batch)
                if args.overview_map:
                    view.update(sim)
                publish()

            if automatic is not None:
                child = automatic[1]
                describe_connection(udp, args.tello_video)
                child.stdin.write(json.dumps({"sensor_snapshot": str(sample_path) if sample_path else None}) + "\n")
                child.stdin.flush()
                controller = nullcontext(child)
            else:
                controller = controller_process(args.tello_sdk, udp, args.tello_video, sensor_snapshot_path=sample_path)
            with controller as child:
                landed = sdk.serve(lambda: stopped.is_set() or child.poll() is not None, on_batch,
                                   batch_factory=list if log is not None else RotorSamples)
                publish(force=True)
                if not landed:
                    print("Tello SDK worker disarmed before verified touchdown.", file=sys.stderr)
                    raise SystemExit(13)
                if not stopped.is_set() and child.returncode != 0:
                    print(f"Tello SDK controller exited with status {child.returncode}.", file=sys.stderr)
                    raise SystemExit(13)


def live_course_row(sim):
    return {"race": sim.course.take_sample(sim.data.time)} if sim.course is not None else {}


def flight_frame(sim, row, onboard, forward, offset):
    packet = {
        "time": sim.data.time,
        "altitude": sim.altitude,
        "speed": float(np.linalg.norm(sim.data.qvel[:3])),
        "verticalSpeed": float(sim.data.qvel[2]),
        "state": sim.landing_state,
        "cameraAvailable": sim.camera_available,
        "offset": offset,
        "race": row.get("race"),
        "onboard": encode_preview(onboard),
        "forward": encode_preview(forward),
    }
    if "downward_range" in sim.robot_model.built_in_sensors:
        sample = sim.range_sample
        packet["rangeM"] = sample.distance_m if sample is not None and sample.valid else None
    return packet


def run(args, stream, mission, *, pending=None):
    course = validate_course(json.loads(args.course_json))
    scene_xml = flight_scene(args, course)
    battery = load_battery(args.battery) if args.battery is not None else None
    sim = Simulation(mission=mission, scene_xml=scene_xml,
                     total_mass_kg=args.total_mass_kg, battery=battery,
                     battery_position_m=args.battery_position_m, imu_rate_hz=args.imu_rate_hz,
                     downward_range=args.downward_range, low_level_control=args.low_level_control,
                     robot_model_id=args.robot_model.model_id, controller_interface=args.controller_interface,
                     component_configuration=args.component_configuration)
    sim.mirror = getattr(args, "mirror", None)
    overview_camera = None
    live_overview = None
    try:
        camera_stream = None
        if args.native_camera_rate_hz is not None:
            camera_stream = ForwardCameraStream(sim, args.native_camera_rate_hz)
            mission.camera_source = camera_stream
        if args.scenario_data is not None:
            sim.scenario = args.scenario_data
            sim.data.qpos[:2] += sim.scenario["initial_offset_m"]
            mujoco.mj_forward(sim.model, sim.data)
        if course:
            sim.course = CourseJudge(sim, course)
        is_tello = sim.robot_model_id == "ryze_tello"
        review_view = create_tello_review_view(sim) if is_tello and args.record else None
        if is_tello and review_view is None:
            sim.propeller_angles = np.zeros(sim.model.nu)
        if args.overview_map:
            live_overview = LiveOverview(sim, args.overview_map, args.preview_size, course=course,
                                         world_poses=args.world_poses, pending=pending)
        elif args.interactive_view:
            overview_camera = ObserverCamera(sim, course=course)
            if pending is None:
                Thread(target=read_view_commands, args=(sys.stdin.fileno(), overview_camera.pending), daemon=True).start()
            else:
                overview_camera.pending = pending
            overview_camera.resize(sim, args.preview_size)
        native = isinstance(mission, NativeController)
        log = FlightLog(args.record, sim, args.robot_model.scene_path, native_sil=native) if args.record else None
        try:
            steps = 0
            while args.steps is None or steps < args.steps:
                started = time.monotonic()
                batch = STEPS_PER_FRAME if args.steps is None else min(STEPS_PER_FRAME, args.steps - steps)
                commands = [] if log else RotorSamples() if is_tello else None
                for _ in range(batch):
                    sim.step(commands)
                steps += batch
                if is_tello:
                    sim.propeller_angles = advance_tello_propellers(sim.propeller_angles, sim.model, commands)
                if live_overview:
                    live_overview.update(sim)
                mask = live_overview.preview_mask if live_overview else 0
                forward_guidance = not args.low_level_control and callable(sim.guide_forward)
                downward_guidance = not args.low_level_control and not forward_guidance
                onboard, center = observe(sim) if log or downward_guidance or not mask & 2 else (None, None)
                forward = None
                if sim.forward_camera_id >= 0 and (log or forward_guidance or not mask & 1):
                    forward = (camera_stream.render(sim.data.time) if camera_stream is not None
                               else sim.frame(sim.forward_camera_id))
                offset = marker_offset(onboard, center)
                gate = sim.guide(offset, forward)
                overview = tello_review_frame(review_view, sim) if review_view is not None else None
                row = log.record(sim, onboard, offset, commands, forward=forward, gate=gate, overview=overview,
                                 controller_fault=mission.failure_event if native else None) if log else live_course_row(sim)
                packet = flight_frame(sim, row, None if mask & 2 else onboard, None if mask & 1 else forward, offset)
                if live_overview is None:
                    packet["overview"] = encode_overview(
                        overview_camera.frame(sim) if overview_camera else (
                            overview if overview is not None else sim.frame("overview")), live=True)
                    packet["projection"] = projection_packet(
                        overview_camera.renderer if overview_camera else sim.renderer,
                        distance=overview_camera.camera.distance if overview_camera else None,
                        observer=overview_camera)
                print(json.dumps(packet), file=stream, flush=True)
                time.sleep(max(0, batch * sim.model.opt.timestep - (time.monotonic() - started)))
        finally:
            if log:
                log.close()
    finally:
        if live_overview is not None:
            live_overview.close()
        if overview_camera is not None:
            overview_camera.close()
        sim.close()
