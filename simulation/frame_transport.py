"""Studio's existing Windows frame layouts. One writer, one reader per named map."""

import mmap
import struct
import time

import cv2
import numpy as np


def writable_slot(mapping):
    published, held = struct.unpack_from("<ii", mapping)
    return next(i for i in (1, 2, 3) if i not in (published, held))


def scene_mapping(tag):
    # Scene commands acknowledge consumption before another RGB frame is written.
    return mmap.mmap(-1, OverviewFrames.HEADER + 2_500_000 * 3, tagname=tag)


def write_scene(shared, image):
    height, width = image.shape[:2]
    struct.pack_into("<ii", shared, 4, width, height)
    shared.seek(OverviewFrames.HEADER)
    shared.write(memoryview(image).cast("B"))


class OverviewFrames:
    HEADER = 160
    LIVE_HEADER = 168  # Projection followed by the shared GPU handle.
    CONTROL = 24
    MAX_CPU_PIXELS = 4096 * 1080
    SLOT = LIVE_HEADER + MAX_CPU_PIXELS * 4
    CAPACITY = CONTROL + 3 * SLOT

    def __init__(self, tag, world_poses):
        size = self.CONTROL + 3 * self.LIVE_HEADER if world_poses else self.CAPACITY
        self.mapping = mmap.mmap(-1, size, tagname=tag)
        self.sequence = 0
        self.published = 0

    def close(self):
        self.mapping.close()

    @property
    def preview_mask(self):
        # Bits 0/1 suppress forward/downward JPEGs respectively.
        return self.mapping[20]

    @property
    def gpu_rejected(self):
        return struct.unpack_from("<i", self.mapping, 16)[0]

    @property
    def composition_tick(self):
        return struct.unpack_from("<d", self.mapping, 8)[0]

    def next_slot(self):
        held = struct.unpack_from("<i", self.mapping, 4)[0]
        return next(i for i in (1, 2, 3) if i != held and i != self.published)

    def publish_pose(self, position, rotation, angles, spinning, simulation_time):
        slot = writable_slot(self.mapping)
        offset = self.CONTROL + (slot - 1) * self.LIVE_HEADER
        self.sequence += 1
        struct.pack_into("<i17d", self.mapping, offset, self.sequence, *position, *rotation,
                         *angles, *spinning, simulation_time, time.monotonic())
        struct.pack_into("<i", self.mapping, 0, slot)

    def publish_frame(self, slot, camera, bgra, width, height):
        shared = self.mapping
        projection = camera.projection
        base = self.CONTROL + (slot - 1) * self.SLOT
        self.sequence += 1
        struct.pack_into("<iii14d", shared, base, self.sequence, width, height,
                         *projection.eye, *projection.forward, *projection.up, *projection.right,
                         projection.scale, projection.aspect)
        robot_label = camera.robot_label or (-1., -1.)
        gate_label = camera.gate_label or (-1., -1.)
        struct.pack_into("<6fi2f", shared, base + 124, camera.camera.distance, camera.grid_spacing,
                         *robot_label, *gate_label, camera.gate_index, *(camera.floor_half * 2))
        struct.pack_into("<Q", shared, base + self.HEADER, camera.gpu_handle)
        if bgra is not None:
            dest = np.ndarray((height, width, 4), np.uint8, buffer=shared, offset=base + self.LIVE_HEADER)
            try:
                cv2.flip(bgra, 0, dst=dest)
            finally:
                del dest
        # Publish only after completing the slot. GPU handles remain renderer-owned.
        struct.pack_into("<i", shared, 0, slot)
        self.published = slot
