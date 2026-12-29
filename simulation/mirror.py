"""Finite, first-surface optics for a fixed MuJoCo camera. All resources are renderer-local."""

import cv2
import mujoco
import numpy as np


def render_rgb(renderer, config, model, camera):
    if model.camera(camera).name != config["camera"]:
        return renderer.render()
    optics = getattr(renderer, "_mirror", None)
    if optics is None or optics.config != config:
        optics = renderer._mirror = _Mirror(renderer, config)
    return optics.render(renderer)


class _Mirror:
    def __init__(self, renderer, config):
        self.config = config
        center = np.asarray(config["center"], float) * .001
        normal = np.asarray(config["normal"], float)
        width_axis = np.asarray(config["width_axis"], float)
        sizes = np.array([config["width"], config["height"]], float) * .001
        axes = np.stack((width_axis, normal))
        if (center.shape != (3,) or axes.shape != (2, 3) or sizes.shape != (2,)
                or not np.isfinite(center).all() or not np.isfinite(sizes).all()
                or not (sizes > 0).all() or not np.allclose(axes @ axes.T, np.eye(2), atol=1e-10, rtol=0)):
            raise ValueError("Invalid planar mirror dimensions or mounting frame")
        distance = center @ normal
        self.visible = False
        if abs(distance) < 1e-13:
            return

        # Intersect pixel-center rays (forward, left, up) with the four
        # pupil-to-edge half spaces. Use the actual mono frustum after update_scene.
        left, right = renderer.scene.camera
        near = left.frustum_near
        h, w = renderer.height, renderer.width
        dy = (left.frustum_top - left.frustum_bottom) / (near*h)
        mid = (left.frustum_center + right.frustum_center) / (2*near)
        x = mid + (np.arange(w) - (w-1)/2)*dy
        y = left.frustum_top/near - (np.arange(h)[:, None]+.5)*dy
        mask = np.ones((h,w), bool)
        for axis, size in zip((width_axis, np.cross(width_axis, normal)), sizes):
            for sign in (-1, 1):
                edge = np.sign(distance)*((size/2 + sign*(center @ axis))*normal - sign*distance*axis)
                mask &= edge[0] - edge[1]*x + edge[2]*y >= 0
        if not mask.any():
            return
        self.visible = True
        self.mask = None if mask.all() else mask.view(np.uint8)
        self.buffer = None if self.mask is None else np.empty((h,w,3), np.uint8)
        self.normal = normal
        self.displacement = 2*distance
        # The virtual camera inverts up. In its eye frame the original ray
        # is (-z,-x,-y). Keep only points beyond the optical surface.
        self.clip = np.r_[-np.sign(distance)*normal[[1,2,0]], -abs(distance)]
        self.near = min(near, abs(distance)/np.sqrt(1+max(abs(x[0]),abs(x[-1]))**2+
                                                    max(abs(y[0,0]),abs(y[-1,0]))**2))
        from OpenGL import GL
        self.gl = GL

    def render(self, renderer):
        if not self.visible:
            return renderer.render()
        direct = renderer.render() if self.mask is not None else None
        if renderer._gl_context:
            renderer._gl_context.make_current()
        scene = renderer.scene
        for eye in scene.camera:
            f, l, u = self.normal
            n = f*eye.forward + l*np.cross(eye.up, eye.forward) + u*eye.up
            eye.pos[:] += self.displacement*n
            eye.forward[:] -= 2*(eye.forward @ n)*n
            eye.up[:] = 2*(eye.up @ n)*n - eye.up
            ratio = self.near/eye.frustum_near
            eye.frustum_near = self.near
            eye.frustum_top, eye.frustum_bottom = -eye.frustum_bottom*ratio, -eye.frustum_top*ratio
            eye.frustum_center *= ratio
            eye.frustum_width *= ratio

        gl = self.gl
        gl.glMatrixMode(gl.GL_MODELVIEW)
        gl.glPushMatrix()
        try:
            gl.glLoadIdentity()
            gl.glClipPlane(gl.GL_CLIP_PLANE5, self.clip)
        finally:
            gl.glPopMatrix()
        gl.glEnable(gl.GL_CLIP_PLANE5)
        try:
            mujoco.mjr_render(renderer._rect, scene, renderer._mjr_context)
        finally:
            gl.glDisable(gl.GL_CLIP_PLANE5)
        # Bottom-up readback supplies the required odd parity without a flip.
        rgb = self.buffer if direct is not None else np.empty((renderer.height,renderer.width,3), np.uint8)
        mujoco.mjr_readPixels(rgb, None, renderer._rect, renderer._mjr_context)
        if direct is None:
            return rgb
        cv2.copyTo(rgb, self.mask, direct)
        return direct
