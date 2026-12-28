"""MJCF loading shared by simulation, world composition and recording."""

import xml.etree.ElementTree as ET


def load_scene_tree(scene):
    """Inline MJCF fragments before editing or recording a scene."""
    root = ET.parse(scene).getroot()
    for parent in list(root.iter()):
        for index in range(len(parent) - 1, -1, -1):
            include = parent[index]
            if include.tag == "include":
                fragment = ET.parse(scene.parent / include.attrib["file"]).getroot()
                parent[index:index + 1] = list(fragment)
    return root
