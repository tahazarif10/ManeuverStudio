"""Compile AprilTag dictionaries into self-contained MJCF geometry."""

from dataclasses import dataclass
import sys
import xml.etree.ElementTree as ET

import cv2


TAG36H11_MAX_ID = 586
MOUNTS = {"top-left": 1, "top-center": 0, "top-right": -1}
DICTIONARIES = {
    "tag16h5": "DICT_APRILTAG_16h5", "tag25h9": "DICT_APRILTAG_25h9",
    "tag36h10": "DICT_APRILTAG_36h10", "tag36h11": "DICT_APRILTAG_36h11",
}


def dictionary_for(family):
    aruco = getattr(cv2, "aruco", None)
    if aruco is None or not hasattr(aruco, "generateImageMarker"):
        raise RuntimeError("AprilTag attachments require OpenCV's AprilTag marker generator.")
    return aruco.getPredefinedDictionary(getattr(aruco, DICTIONARIES[family]))


def marker_pattern(marker_id, family="tag36h11"):
    dictionary = dictionary_for(family)
    return cv2.aruco.generateImageMarker(dictionary, marker_id, dictionary.markerSize + 2, borderBits=1)


@dataclass(frozen=True)
class AprilTagAttachment:
    marker_id: int
    size_m: float
    mount: str
    family: str = "tag36h11"

    @classmethod
    def from_data(cls, value):
        required = {"marker_id", "size_m", "mount"}
        if not isinstance(value, dict) or value.keys() not in (required, required | {"family"}):
            raise ValueError("An AprilTag attachment requires marker_id, size_m, and mount.")
        marker_id, size, mount = value["marker_id"], value["size_m"], value["mount"]
        family = value.get("family", "tag36h11")
        if not isinstance(family, str) or family not in DICTIONARIES:
            raise ValueError("Unknown AprilTag family.")
        max_id = len(dictionary_for(family).bytesList) - 1
        if type(marker_id) is not int or not 0 <= marker_id <= max_id:
            raise ValueError(f"{family} marker ID must be an integer from 0 to {max_id}.")
        if type(size) not in (int, float) or not 0 < size <= sys.float_info.max / 2 or size / 16 == 0:
            raise ValueError("AprilTag size must be a finite positive number of metres.")
        if not isinstance(mount, str) or mount not in MOUNTS:
            raise ValueError("AprilTag mount must be top-left, top-center, or top-right.")
        return cls(marker_id, size, mount, family)

    def add_geometry(self, box, assets, name, front_x, anchor_y, bottom_z):
        """Mount a printed board facing local -X, with +Z at its top."""
        pattern = marker_pattern(self.marker_id, self.family)
        modules = pattern.shape[0]
        center = (modules - 1) / 2
        for material, gray in (("apriltag_white", 1), ("apriltag_black", 0)):
            if assets.find(f"material[@name='{material}']") is None:
                ET.SubElement(assets, "material", name=material, rgba=f"{gray} {gray} {gray} 1",
                              emission=str(gray), specular="0", shininess="0")

        cell = self.size_m / modules
        board_half = self.size_m / 2 + cell  # One white module beyond the black border.
        center_z = bottom_z + board_half
        plate_half_depth = min(0.002, cell / 4)
        face = front_x - 2 * plate_half_depth
        box(name, (front_x - plate_half_depth, anchor_y, center_z),
            (plate_half_depth, board_half, board_half), "apriltag_white")

        # Thin, non-contact black squares lie on the white plate. Their
        # placement is embedded in MJCF, so captures need no external texture.
        ink = min(0.00005, cell / 16)
        for row in range(modules):
            for col in range(modules):
                if pattern[row, col] == 0:
                    box(None, (face - ink, anchor_y + (center - col) * cell,
                               center_z + (center - row) * cell),
                        (ink, cell / 2, cell / 2), "apriltag_black", decoration=True)
