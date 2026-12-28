"""Presentation-only laboratory for the Simulation observer.

All model edits here target the observer's private copy. The Hangar and Empty
project presets still determine the physical course and onboard images.
"""

import cv2
import mujoco
import numpy as np


def retire_hangar(model, option):
    # The Tello walls share visibility group zero with the ground. Never
    # switch whole original groups during orbit. Preserve pad, obstacles,
    # course feet/stripes and all moving bodies.
    for i in np.flatnonzero(model.geom_bodyid == 0):
        geom = model.geom(i)
        material = model.mat(geom.matid[0]).name if geom.matid[0] >= 0 else ""
        if material in ("panel", "steel", "fixture") or (
                material == "stripe" and geom.type[0] == mujoco.mjtGeom.mjGEOM_BOX
                and max(geom.size) > 1):
            model.geom_group[i] = 5
    option.geomgroup[5] = 0


def epoxy(grid):
    """16 m square, 128 texels/m. Origin and inlays stay fixed through zoom."""
    n = 2048
    rng = np.random.default_rng(92)
    grain = rng.normal(0, 1.6, (n, n)).astype(np.float32)
    for count, amplitude in ((24, 1.3), (6, 2.4)):
        grain += cv2.resize(rng.normal(0, amplitude, (count, count)).astype(np.float32),
                            (n, n), interpolation=cv2.INTER_CUBIC)
    edge = np.minimum(np.arange(n), np.arange(n)[::-1]).astype(np.float32)
    # Soft overhead washes and ambient occlusion below the perimeter plinth.
    wash = 8 * np.exp(-((edge - 170) / 88) ** 2) - 48 * np.exp(-edge / 26)
    grain += wash[None, :] + wash[:, None]
    if grid:
        # Pre-filter sub-texel inlays before mipmap generation.
        u = np.arange(n, dtype=np.float32) + .5
        ink = sum(strength * np.exp(-(((u + step/2) % step - step/2) / .95) ** 2)
                  for step, strength in ((64, 15), (128, 18)))
        grain -= np.maximum(ink[:, None], ink[None, :])
    pixels = cv2.cvtColor(np.clip(204 + grain, 0, 255).astype(np.uint8), cv2.COLOR_GRAY2RGB)
    for margin, thickness, color in ((25, 16, (106, 122, 132)), (46, 3, (239, 244, 246)),
                                     (52, 2, (137, 154, 164))):
        cv2.rectangle(pixels, (margin, margin), (n-1-margin, n-1-margin), color, thickness, cv2.LINE_AA)
    for side in range(4):
        for x in range(256, n, 512):
            cv2.rectangle(pixels, (x-78, 17), (x+78, 33), (73, 203, 189), -1)
        for x in range(128, n, 128):
            cv2.line(pixels, (x, 47), (x, 63), (238, 243, 244), 3)
        cv2.putText(pixels, f"LAB  /  0{side+1}", (908, 99), cv2.FONT_HERSHEY_DUPLEX,
                    1.2, (108, 121, 130), 2, cv2.LINE_AA)
        pixels = cv2.rotate(pixels, cv2.ROTATE_90_CLOCKWISE)
    return pixels


class Laboratory:
    def __init__(self, model, option, ground):
        retire_hangar(model, option)
        self.material = int(model.geom_matid[ground])
        self.texture = int(model.mat_texid[self.material, mujoco.mjtTextureRole.mjTEXROLE_RGB])
        self.tiles = {}
        self.uploaded = None
        self.walls = []
        # Cache the static trim. Only the faces between the eye and the lab
        # are omitted when viewing from outside the room.
        for axis in (0, 1):
            for sign in (-1, 1):
                wall = []
                self.walls.append((axis, sign, wall))

                def block(x, inset, z, w, depth, h, color, glow=0):
                    pos, size = [sign * (8 - inset), x, z], [depth, w, h]
                    if axis:
                        pos[:2], size[:2] = pos[1::-1], size[1::-1]
                    wall.append((np.array(size), np.array(pos), np.array((*color, 1), np.float32), glow))

                alloy = (.25, .31, .36)
                graphite = (.115, .155, .19)
                trim = (.12, .68, .64)
                block(0, -.10, 1.85, 8, .09, 1.85, alloy)
                block(0, .064, .135, 8, .073, .135, graphite)
                block(0, .067, .28, 8, .076, .01, trim, .28)
                block(0, .05, 3.50, 8, .059, .19, graphite)
                for x in (-6, -2, 2, 6):
                    for panel in (-1.5, -.5, .5, 1.5):
                        block(x+panel, .023, .575, .49, .031, .28, (.59, .66, .70))
                        block(x+panel, .023, 2.91, .49, .031, .39, (.69, .74, .77))
                    block(x, .054, 1.69, 1.94, .062, .81, graphite)
                    for dx in (-.94, .94):
                        block(x+dx, .123, 1.69, .916, .015, .753, (.18, .29, .36), .12)
                        block(x+dx, .143, 2.23, .914, .008, .197, (.28, .42, .50), .17)
                        block(x+dx, .147, 1.17, .914, .013, .023, (.55, .74, .79), .19)
                    block(x, .115, .879, 1.962, .12, .031, alloy)
                    block(x, .115, 3.32, 1.83, .079, .062, graphite)
                    block(x, .20, 3.32, 1.69, .014, .029, (.83, .95, 1.), .85)
                for x in (-4, 0, 4):
                    block(x, .1, 1.8, .058, .118, 1.5, alloy)
                    block(x, .22, 1.8, .023, .008, 1.42, (.65, .71, .76))
        self.identity = np.eye(3).ravel()
        self.cached = None

    def upload(self, renderer, grid):
        # MuJoCo owns this texture and its lifetime. Upload only in this
        # renderer's context, once per grid switch/context recreation.
        if self.uploaded == (renderer, grid):
            return
        from OpenGL import GL
        if grid not in self.tiles:
            self.tiles[grid] = epoxy(grid)
        renderer._gl_context.make_current()
        texture = int(renderer._mjr_context.texture[self.texture])
        previous = int(GL.glGetIntegerv(GL.GL_TEXTURE_BINDING_2D))
        try:
            target = GL.GL_TEXTURE_2D
            GL.glBindTexture(target, texture)
            pixels = self.tiles[grid]
            GL.glTexImage2D(target, 0, GL.GL_RGB8, 2048, 2048, 0, GL.GL_RGB, GL.GL_UNSIGNED_BYTE, pixels)
            GL.glGenerateMipmap(target)
            GL.glTexParameteri(target, GL.GL_TEXTURE_MIN_FILTER, GL.GL_LINEAR_MIPMAP_LINEAR)
            GL.glTexParameteri(target, GL.GL_TEXTURE_MAG_FILTER, GL.GL_LINEAR)
            if b"GL_EXT_texture_filter_anisotropic" in (GL.glGetString(GL.GL_EXTENSIONS) or b""):
                GL.glTexParameterf(target, 0x84FE, min(4., float(GL.glGetFloatv(0x84FF))))
        finally:
            GL.glBindTexture(GL.GL_TEXTURE_2D, previous)
        self.uploaded = renderer, grid

    def draw(self, scene, eye):
        # mjv_updateScene rewrites the model prefix. The decor suffix of
        # this private scene stays valid until the prefix or cutaway changes.
        visible = tuple(sign * eye[axis] < 7.76 for axis, sign, _ in self.walls)
        key = (scene, scene.ngeom, visible)
        # MuJoCo uses the first free geom as scratch when it rejects an
        # invisible site (notably Tello ToF). Always rewrite that slot.
        reuse = self.cached == key
        self.cached = None
        for show, (_, _, wall) in zip(visible, self.walls):
            if not show:
                continue
            for size, pos, color, emission in wall:
                if scene.ngeom >= scene.maxgeom:
                    return
                geom = scene.geoms[scene.ngeom]
                mujoco.mjv_initGeom(geom, mujoco.mjtGeom.mjGEOM_BOX, size, pos, self.identity, color)
                geom.category = mujoco.mjtCatBit.mjCAT_DECOR
                geom.castshadow = False
                geom.emission = emission
                geom.specular = .10
                scene.ngeom += 1
                if reuse:
                    scene.ngeom = self.end
                    self.cached = key
                    return
        self.cached, self.end = key, scene.ngeom
