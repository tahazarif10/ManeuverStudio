"""CPU presentation, consumer isolation and the existing Windows frame contracts."""

from collections import deque
from contextlib import closing
import mmap
import struct
import sys
import time
import unittest
from unittest.mock import Mock, patch
import uuid

import cv2
import numpy as np

from simulation.control.native_sil import ForwardCameraStream
from simulation.engine import Simulation
from simulation.frame_transport import OverviewFrames, scene_mapping, write_scene
from simulation.studio_cameras import mission_images
from simulation.studio_forward import StudioForward
from simulation.studio_worker import LiveOverview
from simulation.tello_video import TelloVideo


class CameraDemandTests(unittest.TestCase):
    def test_sil2_preview_never_consumes_a_controller_sample(self):
        sim = Mock(forward_camera_id=1, camera_available=True)
        sim.model.opt.timestep = .005
        sim.data.time = .04
        stream = ForwardCameraStream(sim, 25)
        image = mission_images(sim, True, False, 2, stream)[2]
        self.assertIs(stream(.04).pixels, image)
        self.assertIsNone(stream(.04))
        sim.data.time = .045
        self.assertEqual(mission_images(sim, True, False, 3, stream), (None, None, None))
        self.assertIsNone(stream(.045))
        sim.frame.assert_called_once_with(1)

    def test_hidden_preview_preserves_guidance_and_recording(self):
        sim = Mock(forward_camera_id=1)
        with patch("simulation.studio_cameras.observe", return_value=("down", "center")) as observe:
            self.assertIs(mission_images(sim, False, False, 3, None)[2], sim.frame.return_value)
            observe.assert_not_called()
            sim.guide_forward = None
            self.assertEqual(mission_images(sim, False, False, 3, None), ("down", "center", None))
            self.assertEqual(mission_images(sim, True, True, 3, None), ("down", "center", sim.frame.return_value))


@unittest.skipUnless(sys.platform == "win32", "Studio uses Windows named mappings")
class FrameTransportTests(unittest.TestCase):
    def test_scene_and_pose_layout_and_held_slot(self):
        with scene_mapping(uuid.uuid4().hex) as shared:
            image = np.arange(12, dtype=np.uint8).reshape(2, 2, 3)
            write_scene(shared, image)
            self.assertEqual(struct.unpack_from("<ii", shared, 4), (2, 2))
            self.assertEqual(shared[160:172], image.tobytes())
        with closing(OverviewFrames(uuid.uuid4().hex, True)) as frames:
            shared = frames.mapping
            self.assertEqual(len(shared), 24 + 3 * 168)
            shared[20] = 3
            self.assertEqual(frames.preview_mask, 3)
            struct.pack_into("<ii", shared, 0, 1, 2)
            frames.publish_pose((1,2,3), (1,0,0,0), (4,5,6,7), (1,0,0,1), .02)
            self.assertEqual(struct.unpack_from("<i", shared)[0], 3)
            row = struct.unpack_from("<i17d", shared, 24 + 2 * 168)
            self.assertEqual(row[:-1], (1,1,2,3,1,0,0,0,4,5,6,7,1,0,0,1,.02))
            self.assertGreater(row[-1], 0)
        self.assertTrue(shared.closed)

    def test_observer_rejection_falls_back_and_joins(self):
        tag = uuid.uuid4().hex
        with closing(Simulation(robot_model_id="ryze_tello", preview_only=True)) as sim, \
                mmap.mmap(-1, 24 + 3 * (168 + 4096*1080*4), tagname=tag) as shared:
            struct.pack_into("<i", shared, 16, 1)
            before = sim.data.time
            with closing(LiveOverview(sim, tag, (640,360), pending=deque(maxlen=1))) as view:
                deadline = time.monotonic() + 12
                while True:
                    slot = struct.unpack_from("<i", shared)[0]
                    if slot:
                        struct.pack_into("<i", shared, 4, slot)
                        if struct.unpack_from("<i", shared)[0] == slot:
                            break
                    self.assertLess(time.monotonic(), deadline)
                    time.sleep(.005)
                offset = 24 + (slot-1)*(168+4096*1080*4)
                sequence, width, height = struct.unpack_from("<iii", shared, offset)
                self.assertGreater(sequence, 0)
                self.assertEqual((width,height), (640,360))
                self.assertEqual(struct.unpack_from("<Q", shared, offset+160)[0], 0)
                self.assertTrue(any(shared[offset+168:offset+168+width*4]))
            view.close()
            self.assertTrue(view.frames.mapping.closed)
            self.assertFalse(view.thread.is_alive())
            self.assertEqual(sim.data.time, before)

    def test_forward_reuse_demand_and_session_identity(self):
        with closing(Simulation(robot_model_id="ryze_tello", preview_only=True)) as sim:
            video = TelloVideo(sim, 0)
            with closing(StudioForward(video, uuid.uuid4().hex)) as feed:
                self.assertIsNone(feed.capture(sim.data))
                sim.data.time = .020
                feed.mapping[24] = 1
                self.assertIsNone(feed.capture(sim.data))
                feed.mapping[24] = 0
                first = feed.capture(sim.data)
                rgb = first.result(timeout=10)
                self.assertIs(feed.capture(sim.data), first)
                slot = struct.unpack_from("<i", feed.mapping)[0]
                start = 8 + (slot-1)*(128+1280*720*4)
                self.assertEqual(struct.unpack_from("<id", feed.mapping, start), (1,.020))
                pixels = np.ndarray((720,1280,4), np.uint8, buffer=feed.mapping, offset=start+128)
                np.testing.assert_array_equal(pixels, cv2.cvtColor(rgb, cv2.COLOR_RGB2BGRA))
                del pixels
                # A held slot must survive later exposures. A hidden display
                # still permits recording, without publishing additional frames.
                struct.pack_into("<i", feed.mapping, 4, slot)
                sim.data.time = .055
                feed.capture(sim.data).result(timeout=10)
                sim.data.time = .090
                feed.capture(sim.data).result(timeout=10)
                self.assertEqual(struct.unpack_from("<id", feed.mapping, start), (1,.020))
                self.assertEqual(feed.sequence, 3)
                feed.mapping[24] = 1
                feed.recording = True
                sim.data.time = .125
                recorded = feed.capture(sim.data).result(timeout=10)
                self.assertEqual(recorded.shape, (720,1280,3))
                self.assertEqual(feed.sequence, 3)
                video.ready.set()
                video.offer_rgb(object(), rgb)
                self.assertIsNone(video.snapshot)
                video.ready.clear()
            feed.close()
            self.assertIsNone(video.shared)
            self.assertTrue(feed.mapping.closed)
            self.assertIsNone(feed.renderer)
            self.assertIsNone(feed.capture(sim.data))
