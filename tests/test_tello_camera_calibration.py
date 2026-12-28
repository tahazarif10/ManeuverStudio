"""Measure the SDK camera from rendered metric targets and the script's resize path."""

from contextlib import closing
import math
import unittest

import cv2
import mujoco
import numpy as np

from simulation.control.tello_flight import TelloFlight
from simulation.engine import create_renderer
from simulation.tello_video import HEIGHT, WIDTH, TelloVideo
from test_tello_sdk_video import marker_scene


RESOLUTIONS = ((WIDTH, HEIGHT), (640, 480), (640, 360))
TAG_SIZE = 0.16
REFERENCE_DEPTH_M = 1.0168217583725512


class TelloCameraCalibrationTests(unittest.TestCase):
    def test_rendered_intrinsics_and_apriltag_distance(self):
        image_points = {size: [] for size in RESOLUTIONS}
        camera_points = []
        parameters = cv2.aruco.DetectorParameters()
        parameters.cornerRefinementMethod = cv2.aruco.CORNER_REFINE_SUBPIX
        detector = cv2.aruco.ArucoDetector(
            cv2.aruco.getPredefinedDictionary(cv2.aruco.DICT_APRILTAG_36h11), parameters)
        with TelloFlight.open(scene_xml=marker_scene(tag_size=TAG_SIZE)) as flight:
            video = TelloVideo(flight.sim, 0)
            model, camera = video.model, video.camera_id
            data = mujoco.MjData(model)
            mujoco.mj_forward(model, data)
            start = data.qpos[:3].copy()
            lens = data.cam_xpos[camera].copy()
            plate = model.geom("printed_42").id
            center = data.geom_xpos[plate].copy()
            # Tag plane is the front face of the ink on the white backing.
            center[0] -= model.geom_size[plate, 0] + .00010
            half = TAG_SIZE / 2
            corners = center + np.array(((0, half, half), (0, -half, half),
                                         (0, -half, -half), (0, half, -half)))
            with closing(create_renderer(model, width=WIDTH, height=HEIGHT)) as renderer:
                for depth, y, z in ((.55, .07, .08), (.8, -.18, -.07),
                                    (1.35, .29, -.09), (1.7, -.34, .12),
                                    (REFERENCE_DEPTH_M, 0, 0)):
                    data.qpos[:3] = start + center - (depth, y, z) - lens
                    mujoco.mj_forward(model, data)
                    local = (corners - data.cam_xpos[camera]) @ data.cam_xmat[camera].reshape(3, 3)
                    camera_points.extend(local[:, :2] * (1, -1) / -local[:, 2, None])
                    renderer.update_scene(data, camera=camera)
                    rgb = renderer.render()
                    for size in RESOLUTIONS:
                        # The accepted script converts color, resizes with default
                        # linear interpolation, then converts to grayscale.
                        frame = rgb if size == (WIDTH, HEIGHT) else cv2.resize(rgb, size)
                        gray = cv2.cvtColor(frame, cv2.COLOR_RGB2GRAY)
                        detected, ids, _ = detector.detectMarkers(gray)
                        self.assertIsNotNone(ids, f"Missing tag at {depth} m in {size}")
                        tag, = [points[0] for points, marker_id in zip(detected, ids.flat) if marker_id == 42]
                        image_points[size].extend(tag)
            fovy = float(model.cam_fovy[camera])

        x, y = np.asarray(camera_points).T
        native_focal = HEIGHT / (2 * math.tan(math.radians(fovy) / 2))
        for width, height in RESOLUTIONS:
            with self.subTest(resolution=(width, height)):
                pixels = np.asarray(image_points[width, height])
                fx, cx = np.linalg.lstsq(np.column_stack((x, np.ones_like(x))), pixels[:, 0], rcond=None)[0]
                fy, cy = np.linalg.lstsq(np.column_stack((y, np.ones_like(y))), pixels[:, 1], rcond=None)[0]
                rms_px = np.sqrt(np.mean((pixels - np.column_stack((fx * x + cx, fy * y + cy))) ** 2))
                np.testing.assert_allclose((fx, fy), (native_focal * width / WIDTH, native_focal * height / HEIGHT),
                                           rtol=.005)
                np.testing.assert_allclose((cx, cy), ((width - 1) / 2, (height - 1) / 2), atol=.6)
                self.assertLess(rms_px, .7)

                a, b, _, d = pixels[-4:]
                pixel_width = np.linalg.norm(b - a)
                pixel_height = np.linalg.norm(d - a)
                apparent_px = (pixel_width + pixel_height) / 2
                calibrated_m = TAG_SIZE * (fx + fy) / (2 * apparent_px)
                self.assertAlmostEqual(calibrated_m, REFERENCE_DEPTH_M, delta=.015)
                print(f"{width}x{height}: fx={fx:.3f}, fy={fy:.3f}, cx={cx:.3f}, cy={cy:.3f}, "
                      f"rms={rms_px:.3f}px; 16cm tag={apparent_px:.3f}px, "
                      f"calibrated={calibrated_m * 100:.3f}cm")
                if (width, height) == (640, 480):
                    supplied_cm = 100 * TAG_SIZE * 685 / apparent_px
                    historical_cm = 142.8 * (fx + fy) / (2 * 685)
                    self.assertAlmostEqual(supplied_cm, 142.8, delta=1.5)
                    print(f"685px estimate={supplied_cm:.3f}cm; "
                          f"previous 142.8cm reading recalibrates to {historical_cm:.3f}cm")
