"""Verify the pinned detectors against their canonical boundary-ID prints."""

import ctypes

import cv2
import numpy as np
from pupil_apriltags import Detector
from pupil_apriltags.bindings import _ApriltagFamily, _ImageU8, _image_u8_get_array


PUPIL = ("tag16h5", "tag25h9", "tag36h11", "tagCircle21h7", "tagCircle49h12",
         "tagCustom48h12", "tagStandard41h12", "tagStandard52h13")
OPENCV = ("16h5", "25h9", "36h10", "36h11")


def perspective_tile(pattern, index):
    rows, cols = pattern.shape
    pattern = np.pad(pattern, 4, constant_values=int(pattern[0, 0]))
    source = np.float32([[0, 0], [cols + 7, 0], [cols + 7, rows + 7], [0, rows + 7]])
    quad = np.float32([[41, 28], [227, 9], [251, 242], [22, 269]])
    if index:
        quad = quad[[2, 3, 0, 1]]
    matrix = cv2.getPerspectiveTransform(source, quad)
    return cv2.warpPerspective(pattern, matrix, (280, 280), flags=cv2.INTER_NEAREST,
                               borderValue=int(pattern[0, 0]))


def verify_pupil():
    for family in PUPIL:
        detector = Detector(families=family, quad_decimate=1)
        handle = detector.tag_families[family]
        render = detector.libc.apriltag_to_image
        render.argtypes = [ctypes.POINTER(_ApriltagFamily), ctypes.c_int]
        render.restype = ctypes.POINTER(_ImageU8)
        destroy = detector.libc.image_u8_destroy
        destroy.argtypes = [ctypes.POINTER(_ImageU8)]
        destroy.restype = None
        last_id = handle.contents.ncodes - 1
        tiles = []
        for index, tag_id in enumerate((0, last_id)):
            if family[3:] in OPENCV:
                dictionary = cv2.aruco.getPredefinedDictionary(
                    getattr(cv2.aruco, "DICT_APRILTAG_" + family[3:]))
                pattern = cv2.aruco.generateImageMarker(dictionary, tag_id, dictionary.markerSize + 2)
                pattern = np.pad(pattern, 1, constant_values=255)
            else:
                image = render(handle, tag_id)
                try:
                    pattern = _image_u8_get_array(image)[:, :image.contents.width].copy()
                finally:
                    destroy(image)
            tiles.append(perspective_tile(pattern, index))
        detections = detector.detect(np.hstack(tiles))
        assert {0, last_id} <= {value.tag_id for value in detections}, (family, detections)
        assert all(result.corners.shape == (4, 2) and result.center.shape == (2,) for result in detections)
        print(f"PASS pupil {family} IDs 0 and {last_id}", flush=True)


def verify_opencv():
    for name in OPENCV:
        dictionary = cv2.aruco.getPredefinedDictionary(getattr(cv2.aruco, "DICT_APRILTAG_" + name))
        last_id = len(dictionary.bytesList) - 1
        tiles = []
        for index, tag_id in enumerate((0, last_id)):
            pattern = cv2.aruco.generateImageMarker(dictionary, tag_id, dictionary.markerSize + 2)
            tiles.append(perspective_tile(np.pad(pattern, 1, constant_values=255), index))
        corners, ids, _ = cv2.aruco.ArucoDetector(dictionary).detectMarkers(np.hstack(tiles))
        assert ids is not None and {0, last_id} <= set(ids.ravel()), name
        assert all(corner.shape == (1, 4, 2) for corner in corners)
        print(f"PASS OpenCV tag{name} IDs 0 and {last_id}", flush=True)


if __name__ == "__main__":
    verify_pupil()
    verify_opencv()
