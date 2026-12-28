from contextlib import closing
import unittest

import mujoco
import numpy as np

from simulation.engine import Simulation
from simulation.model.course import build_scene
from simulation.model.robot_registry import LEGACY_MODEL_ID, get_robot_model
from simulation.studio_worker import LiveResolution, ObserverCamera, OverviewCamera, PreviewProjection, preview_size


HOME = (0, 0, 0, False, 0, 0, 0)


def screen_point(point, projection):
    offset = point - projection.eye
    depth = offset @ projection.forward
    return 2 * np.array((offset @ projection.right / projection.aspect, offset @ projection.up)) / (
        depth * projection.scale)


class ObserverCameraTests(unittest.TestCase):
    def test_cursor_anchor_survives_zoom_and_reset_restores_home(self):
        for model in (LEGACY_MODEL_ID, "ryze_tello"):
            with self.subTest(model=model), closing(Simulation(robot_model_id=model, preview_only=True)) as sim, closing(
                ObserverCamera(sim)
            ) as camera:
                camera.frame(sim)
                home = camera.camera.lookat.copy(), camera.camera.distance
                projection = PreviewProjection(camera.renderer)
                x, y = .63, -.25
                cursor_target = camera.camera.lookat.copy() + camera.camera.distance * projection.scale / 2 * (
                    x * projection.aspect * projection.right + y * projection.up)
                camera.apply_view(sim, (0, 0, 2, False, 0, 0, 0), ("home", 0, False, x, y, True, True))
                camera.frame(sim)
                self.assertLess(camera.camera.distance, home[1])
                np.testing.assert_allclose(screen_point(cursor_target, PreviewProjection(camera.renderer)), (x, y),
                                           atol=2e-6)
                camera.apply_view(sim, HOME, ("home", 1, False, 0, 0, True, True))
                camera.frame(sim)
                np.testing.assert_allclose(camera.camera.lookat, home[0])
                self.assertAlmostEqual(camera.camera.distance, home[1])

    def test_follow_keeps_moving_robot_visible_and_world_fits_floor(self):
        for model in (LEGACY_MODEL_ID, "ryze_tello"):
            with self.subTest(model=model), closing(Simulation(robot_model_id=model, preview_only=True)) as sim, closing(
                ObserverCamera(sim)
            ) as camera:
                previous = sim.model.vis.map.znear, sim.model.vis.map.zfar
                camera.apply_view(sim, (172, -32, 16, True, 0, 0, 0), ("robot", 1, False, 0, 0, True, True))
                for travel in ((0, 0, 0), (.7, -.2, .5)):
                    sim.data.qpos[:3] += travel
                    mujoco.mj_forward(sim.model, sim.data)
                    camera.frame(sim)
                    np.testing.assert_allclose(camera.camera.lookat, sim.data.xpos[sim.drone_id])
                    self.assertGreater(camera.camera.distance, camera.radius)
                camera.apply_view(sim, HOME, ("world", 2, False, 0, 0, True, True))
                camera.frame(sim)
                low, high = camera.world_bounds
                projection = PreviewProjection(camera.renderer)
                for x in (low[0], high[0]):
                    for y in (low[1], high[1]):
                        for z in (low[2], high[2]):
                            self.assertLess(np.max(np.abs(screen_point((x, y, z), projection))), .88)
                self.assertEqual((sim.model.vis.map.znear, sim.model.vis.map.zfar), previous)

    def test_observer_style_preserves_onboard_and_legacy_frames(self):
        for model_id in (LEGACY_MODEL_ID, "ryze_tello"):
            model = get_robot_model(model_id)
            for preset in ("hangar", "empty"):
                xml = build_scene(model.scene_path, [], world_preset=preset)
                with self.subTest(model=model_id, world=preset), closing(
                    Simulation(robot_model_id=model_id, scene_xml=xml, preview_only=True)
                ) as sim, closing(ObserverCamera(sim)) as observer:
                    legacy = OverviewCamera(sim)
                    old_view = legacy.frame(sim)
                    sensors = [i for i in (sim.forward_camera_id, sim.downward_camera_id) if i >= 0]
                    before = [sim.frame(i) for i in sensors]
                    qpos, ctrl = sim.data.qpos.copy(), sim.data.ctrl.copy()
                    geometry = sim.model.geom_rgba.copy()
                    texture = sim.model.tex_data.copy()
                    visual = (sim.model.vis.map.znear, sim.model.vis.map.zfar, sim.model.vis.map.fogend)
                    styled = observer.frame(sim)
                    self.assertGreater(observer.grid_spacing, 0)
                    scene = observer.renderer.scene
                    geom_count = scene.ngeom
                    ground = next(geom for geom in scene.geoms[:geom_count]
                                  if geom.objtype == mujoco.mjtObj.mjOBJ_GEOM and geom.objid == observer.finish.ground)
                    np.testing.assert_array_equal(ground.size[:2], observer.floor_half)
                    np.testing.assert_allclose(ground.texrepeat, 1 / observer.floor_half)
                    self.assertEqual(observer.grid_spacing, .5)
                    np.testing.assert_array_equal(styled, observer.frame(sim))
                    self.assertFalse(scene.flags[mujoco.mjtRndFlag.mjRND_FOG])
                    observer.apply_view(sim, HOME, ("home", 0, False, 0, 0, False, False))
                    no_grid = observer.frame(sim)
                    self.assertEqual(observer.grid_spacing, 0)
                    self.assertEqual(observer.renderer.scene.ngeom, geom_count)
                    self.assertIsNone(observer.robot_label)
                    self.assertFalse(np.array_equal(styled, no_grid))
                    np.testing.assert_array_equal(legacy.frame(sim), old_view)
                    for i, pixels in zip(sensors, before):
                        np.testing.assert_array_equal(sim.frame(i), pixels)
                    np.testing.assert_array_equal(sim.data.qpos, qpos)
                    np.testing.assert_array_equal(sim.data.ctrl, ctrl)
                    np.testing.assert_array_equal(sim.model.geom_rgba, geometry)
                    np.testing.assert_array_equal(sim.model.tex_data, texture)
                    self.assertEqual((sim.model.vis.map.znear, sim.model.vis.map.zfar, sim.model.vis.map.fogend), visual)

    def test_hangar_visibility_never_removes_floor_or_retains_lane(self):
        for model in (LEGACY_MODEL_ID, "ryze_tello"):
            with self.subTest(model=model), closing(Simulation(robot_model_id=model, preview_only=True)) as sim, closing(
                ObserverCamera(sim)
            ) as observer:
                observer.resize(sim, (640, 360))
                for angle in (0, 25, 45, 65, 110, 180, 270, 360):
                    observer.apply_view(sim, (angle, 0, -17, False, 0, 0, 0),
                                        ("home", 0, False, 0, 0, True, True))
                    pixels = observer.frame(sim)
                    scene = observer.renderer.scene
                    visible = [g.objid for g in scene.geoms[:scene.ngeom]
                               if g.objtype == mujoco.mjtObj.mjOBJ_GEOM and g.objid >= 0]
                    self.assertEqual(visible.count(observer.finish.ground), 1)
                    self.assertNotIn(sim.model.geom("hangar_side").id, visible)
                    self.assertNotIn(sim.model.geom("hangar_end").id, visible)
                    self.assertFalse(any(sim.model.geom_size[i, 2] < .005 and
                                         max(sim.model.geom_size[i, :2]) > 1 for i in visible))
                    if angle == 0:
                        first = pixels.copy()
                np.testing.assert_array_equal(first, pixels)

    def test_rendered_grid_matches_world_coordinates(self):
        with closing(Simulation(robot_model_id="ryze_tello", preview_only=True)) as sim, closing(
            ObserverCamera(sim)
        ) as observer:
            observer.resize(sim, (800, 800))
            camera = observer.camera
            camera.azimuth, camera.elevation, camera.distance = 90, -90, 24
            camera.lookat[:] = 0
            image = observer.render(sim, camera)
            projection = observer.projection

            def intensity(x):
                # Average along the line, clear of the robot and walls.
                u, _ = screen_point(np.array((x, 0, 0)), projection)
                column = round((1 + u) * 400)
                return image[260:340, column-1:column+1].mean()

            for x in (-4, -2, 1, 3):
                major, minor = intensity(x), intensity(x + .5)
                self.assertLess(major, minor)
                self.assertLess(minor, intensity(x + .25))

    def test_adaptive_readback_budget_and_hysteresis(self):
        control = LiveResolution()
        for duration, expected in ((.021, 640_000), (.012, 640_000), (.006, 900_000)):
            for _ in range(60):
                control.observe(duration)
            self.assertEqual(control.budget, expected)
            width, height = control.fit((4450, 2285), control.budget)
            self.assertLessEqual(width * height, expected)
            self.assertAlmostEqual(width / height, 4450 / 2285, delta=.005)

    def test_observer_preserves_small_requests_and_bounds_large_surfaces(self):
        size = (1344, 688)
        with closing(Simulation(robot_model_id="ryze_tello", preview_only=True)) as sim, closing(
            ObserverCamera(sim, direct_rgb=True)
        ) as observer:
            observer.resize(sim, size)
            self.assertEqual(observer.frame(sim).shape, (size[1], size[0], 3))
            observer.resize(sim, (4450, 2285))
            self.assertLessEqual(observer.renderer.width * observer.renderer.height, LiveResolution.MAX_PIXELS)
        self.assertEqual(preview_size((4449, 2285)), (4449, 2285))
        self.assertIsNone(preview_size((8192, 8192)))

    def test_live_bgra_matches_regular_render_after_vertical_flip(self):
        # Exercise the actual live transfer format on a worker-owned model.
        with closing(Simulation(robot_model_id="ryze_tello", preview_only=True)) as sim, closing(
            ObserverCamera(sim, direct_rgb=True, isolated_model=True)
        ) as observer:
            observer.resize(sim, (640, 360))
            bgra = observer.frame(sim)
            self.assertEqual(bgra.shape, (360, 640, 4))
            renderer = observer.renderer
            from OpenGL.GL import GL_RGB
            renderer._mjr_context.readPixelFormat = GL_RGB
            np.testing.assert_array_equal(bgra[::-1, :, 2::-1], renderer.render())

    def test_tello_gpu_resolution_and_shadow_settings_are_observer_only(self):
        from OpenGL import GL

        with closing(Simulation(robot_model_id="ryze_tello", preview_only=True)) as sim, closing(
            ObserverCamera(sim, direct_rgb=True, isolated_model=False)
        ) as observer:
            onboard = sim.frame(sim.forward_camera_id)
            original = sim.model.vis.quality.shadowsize
            observer.gpu_enabled = True
            observer.resize(sim, (2560, 1440))
            self.assertEqual((observer.renderer.width, observer.renderer.height), (2560, 1440))
            self.assertEqual(observer.renderer._mjr_context.shadowSize, 4096)
            observer.filter_shadows()
            GL.glBindTexture(GL.GL_TEXTURE_2D, observer.renderer._mjr_context.shadowTex)
            self.assertEqual(GL.glGetTexParameteriv(GL.GL_TEXTURE_2D, GL.GL_TEXTURE_MIN_FILTER), GL.GL_LINEAR)
            self.assertEqual(GL.glGetTexParameteriv(GL.GL_TEXTURE_2D, GL.GL_DEPTH_TEXTURE_MODE), GL.GL_LUMINANCE)
            observer.gpu_height = 1080
            observer.resize(sim, None)
            self.assertEqual((observer.renderer.width, observer.renderer.height), (1920, 1080))
            self.assertEqual(sim.model.vis.quality.shadowsize, original)
            np.testing.assert_array_equal(onboard, sim.frame(sim.forward_camera_id))

    def test_gate_label_is_available_for_an_unobstructed_view(self):
        model = get_robot_model("ryze_tello")
        course = [dict(kind="gate", x=.85, y=.09, z=.48, opening_width_m=.78, opening_height_m=.58)]
        xml = build_scene(model.scene_path, course, world_preset="empty")
        with closing(Simulation(robot_model_id=model.model_id, scene_xml=xml, preview_only=True)) as sim, closing(
            ObserverCamera(sim, course=course)
        ) as observer:
            observer.resize(sim, (640, 480))
            camera = observer.camera
            camera.azimuth, camera.elevation, camera.distance = 35, -25, 2.2
            camera.lookat[:] = (.55, 0, .4)
            observer.render(sim, camera)
            self.assertEqual(observer.gate_index, 0)
            self.assertIsNotNone(observer.gate_label)
            observer.labels = False
            observer.render(sim, camera)
            self.assertIsNone(observer.gate_label)
