"""Compose a simulation scene from the selected robot and environment."""

import math
import xml.etree.ElementTree as ET

from simulation.model.course import build_scene, yaw_quaternion
from simulation.model.robot_definition import RobotDefinition


def compose_scene(robot, course, *, world_preset, laboratory_file=None, robot_pose=None,
                  editable=False, overview_center=None):
    scene = build_scene(robot.scene_path, course, world_preset=world_preset,
                        laboratory_file=laboratory_file, editable=editable, overview_center=overview_center)
    if world_preset != "tello_laboratory" or robot_pose is None:
        return scene

    x, y, z, heading = robot_pose
    if not all(map(math.isfinite, robot_pose)) or not (-8 < x < 8 and -8 < y < 8 and 0 < z < 5.4):
        raise ValueError("Invalid laboratory robot pose")
    root = ET.fromstring(scene)
    body_name = RobotDefinition.load(robot.manifest_path).root_body
    body = next((node for node in root.find("worldbody").iter("body") if node.get("name") == body_name), None)
    if body is None:
        raise ValueError(f"Missing robot body {body_name!r} in the simulation scene")
    body.set("pos", f"{x} {y} {z}")
    body.set("quat", " ".join(map(str, yaw_quaternion(heading))))
    return ET.tostring(root, encoding="unicode")
