"""Generate solid course objects and score them on the simulation clock."""

import json
import math
import re
import sys
from pathlib import Path
import xml.etree.ElementTree as ET


from simulation import ASSET_ROOT
from simulation.model.apriltag_attachment import AprilTagAttachment, MOUNTS
from simulation.model.mjcf import load_scene_tree


GATE_HALF_WIDTH = 0.65
GATE_HALF_HEIGHT = 0.58
BAR = 0.045


def gate_opening_half_size(item):
    width = item.get("opening_width_m", 2 * GATE_HALF_WIDTH)
    height = item.get("opening_height_m", 2 * GATE_HALF_HEIGHT)
    return width / 2, height / 2


def course_minimum_height(item):
    return gate_opening_half_size(item)[1] + 2 * BAR if item["kind"] == "gate" else 0.25


def yaw_quaternion(degrees):
    half_angle = math.radians(degrees) / 2
    return math.cos(half_angle), 0, 0, math.sin(half_angle)


def validate_course(course):
    if not isinstance(course, list):
        raise ValueError("A course must be a list of objects.")
    for item in course:
        if (not isinstance(item, dict) or item.get("kind") not in ("gate", "obstacle")
                or not all(type(item.get(axis)) in (int, float) and math.isfinite(item[axis])
                           for axis in ("x", "y", "z"))
                or type(item.get("yaw_deg", 0)) not in (int, float)
                or not math.isfinite(item.get("yaw_deg", 0))):
            raise ValueError("Course objects need a kind and finite coordinates and yaw.")
        for field in ("opening_width_m", "opening_height_m"):
            if field in item:
                value = item[field]
                if (item["kind"] != "gate" or type(value) not in (int, float)
                        or not 0 < value <= sys.float_info.max
                        or value / 2 == 0):
                    raise ValueError("Gate opening dimensions must be finite positive metres.")
        if "frame_color" in item and (
            item["kind"] != "gate" or not isinstance(item["frame_color"], str)
            or not re.fullmatch(r"#[0-9a-fA-F]{6}", item["frame_color"])
        ):
            raise ValueError("Gate frame color must use #RRGGBB.")
        if "april_tag" in item:
            if item["kind"] != "gate":
                raise ValueError("AprilTag attachments are supported on gates.")
            AprilTagAttachment.from_data(item["april_tag"])
        if item["z"] < course_minimum_height(item):
            raise ValueError("Course objects must stay above the ground.")
    return course


def add_laboratory_objects(world, assets, path):
    """Compile the editor's metre-space hulls. Only printed geometry is non-contact."""
    def numbers(values):
        if not all(math.isfinite(value) for value in values):
            raise ValueError("Invalid laboratory coordinates")
        return " ".join(map(str, values))

    materials = {}
    decal_images = set()
    with open(path, encoding="utf-8") as source:
        objects = json.load(source)
    for index, obj in enumerate(objects):
        body = ET.SubElement(world, "body", name=f"lab_asset_{index}")
        if "decal" in obj:
            decal = obj["decal"]
            digest = decal["hash"]
            if not re.fullmatch(r"[a-f0-9]{64}", digest):
                raise ValueError("Invalid decal image identifier")
            name = "decal_" + digest
            if digest not in decal_images:
                image = Path(path).resolve().parent / "decals" / (digest + ".png")
                ET.SubElement(assets, "texture", name=name, type="2d", file=str(image), nchannel="4", colorspace="linear")
                # MuJoCo selects the transparent pass by material alpha, not texture alpha.
                ET.SubElement(assets, "material", name=name, texture=name, rgba="1 1 1 .99" if decal["alpha"] else "1 1 1 1",
                              specular="0")
                decal_images.add(digest)
            ET.SubElement(body, "site", type="box", material=name,
                          pos=numbers(decal["center"]), xyaxes=numbers(decal["x"] + decal["y"]),
                          size=numbers([decal["width"]/2, decal["height"]/2, .000001]))
        for i, part in enumerate(obj["parts"]):
            color = part["rgb"]
            if not re.fullmatch(r"#[0-9A-Fa-f]{6}", color):
                raise ValueError("Invalid laboratory color")
            printed = part.get("print", False)
            specular = float(part.get("specular", .18))
            gloss = float(part.get("power", 28)) / 128
            if not (0 <= specular <= 1 and 0 <= gloss <= 1):
                raise ValueError("Invalid laboratory material")
            key = color, printed, specular, gloss
            if key not in materials:
                name = f"lab_paint_{len(materials)}"
                materials[key] = name
                rgb = [int(color[j:j+2], 16) / 255 for j in (1, 3, 5)]
                ET.SubElement(assets, "material", name=name, rgba=numbers([*rgb, 1]),
                              specular="0" if printed else str(specular), shininess=str(gloss),
                              emission=".8" if printed else "0")
            attrs = {"material": materials[key]}
            if not part["solid"]:
                attrs["class"] = "decor"
            if "center" in part:
                x, y = part["x"], part["y"]
                size = [math.hypot(*x)/2, math.hypot(*y)/2, part["depth"]/2]
                ET.SubElement(body, "geom", attrs, type="box", pos=numbers(part["center"]),
                              xyaxes=numbers(x+y), size=numbers(size))
            else:
                mesh = f"lab_hull_{index}_{i}"
                vertices = [v for point in part["points"] for v in point]
                ET.SubElement(assets, "mesh", name=mesh, vertex=numbers(vertices))
                ET.SubElement(body, "geom", attrs, type="mesh", mesh=mesh)


def apply_laboratory_materials(root, room, directory):
    """Bind the same local images and metric tile sizes as the WPF room."""
    assets = room.find("asset")
    for item in room.findall("custom/text"):
        name = item.attrib["name"]
        image, meters = item.attrib["data"].split()
        tile = float(meters)
        ET.SubElement(assets, "texture", type="2d", name=name,
                      file=str(directory / (image + ".png")), colorspace="linear")
        if name == "lab_plain":
            continue
        material = assets.find(f"material[@name='{name}']")
        material.attrib.update(texture=name, rgba="1 1 1 1", texuniform="true",
                               texrepeat=f"{2/tile} {2/tile}")
        if name != "lab_floor":
            material.set("specular", "0")
    # MuJoCo projects 2D textures onto local XY. A cyclic permutation of
    # the box basis and half-extents leaves its occupied volume identical.
    for geom in room.findall("worldbody/body/geom"):
        if geom.get("material") not in ("lab_panel", "lab_glass"):
            continue
        x, y, z = geom.get("size").split()
        if float(x) > float(y):
            geom.attrib.update(size=f"{x} {z} {y}", xyaxes="1 0 0 0 0 1")
        else:
            geom.attrib.update(size=f"{y} {z} {x}", xyaxes="0 1 0 0 0 1")
    # Match the editor's ambient and two directional lights. The ceiling
    # encloses the room, so an exterior shadow caster would black out the floor.
    root.find("visual/headlight").attrib.update(ambient=".510 .525 .553", diffuse="0 0 0", specular="0 0 0")
    for name, direction, rgb in (("key", ".55 .65 -.78", ".451 .424 .380"),
                                 ("fill", "-.6 -.4 -.9", ".247 .282 .329")):
        root.find(f"worldbody/light[@name='{name}']").attrib.update(dir=direction, diffuse=rgb, specular=rgb)
    for surface in ("glass", "lamp", "strip"):
        material = assets.find(f"material[@name='lab_{surface}']")
        material.attrib.update(emission=".32", specular="0")


def build_scene(scene, course, *, editable=False, overview_center=None, world_preset="hangar", laboratory_file=None):
    root = load_scene_tree(scene)
    world = root.find("worldbody")
    assets = root.find("asset")
    if world_preset == "tello_laboratory":
        room = ET.parse(ASSET_ROOT / "worlds" / "laboratory.xml").getroot()
        for geom in world.findall("geom"):
            world.remove(geom)
        if laboratory_file is not None:
            apply_laboratory_materials(root, room, Path(laboratory_file).resolve().parent)
        course = ()  # Only the exported editor objects belong in this room.
        assets.extend(room.find("asset"))
        world.extend(room.find("worldbody"))
        if laboratory_file is not None:
            add_laboratory_objects(world, assets, laboratory_file)
    elif world_preset == "empty":
        for geom in world.findall("geom"):
            if geom.get("name") != "ground":
                world.remove(geom)
    elif world_preset != "hangar":
        raise ValueError(f"Unknown world preset: {world_preset}")

    for index, item in enumerate(course, 1):
        x, y, z = (item[axis] for axis in ("x", "y", "z"))
        yaw = item.get("yaw_deg", 0)
        angle = math.radians(yaw)
        turn = " ".join(map(str, yaw_quaternion(yaw)))
        name = f"course_{index}"
        parent = world
        if editable:
            parent = ET.SubElement(world, "body", name=name, mocap="true", pos=f"{x} {y} {z}", quat=turn)

        def box(geom_name, pos, size, material, *, decoration=False):
            attrs = {"name": geom_name} if geom_name else {}
            if decoration:
                attrs["class"] = "decor"
            if editable:
                pos = (pos[0] - x, pos[1] - y, pos[2] - z)
            elif yaw:
                dx, dy = pos[0] - x, pos[1] - y
                pos = (x + dx * math.cos(angle) - dy * math.sin(angle),
                       y + dx * math.sin(angle) + dy * math.cos(angle), pos[2])
                attrs["quat"] = turn
            ET.SubElement(parent, "geom", attrs, type="box", material=material,
                          pos=" ".join(map(str, pos)), size=" ".join(map(str, size)))

        if item["kind"] == "obstacle":
            box(name, (x, y, z), (0.25, 0.25, 0.25), "impact_panel")
        else:
            half_width, half_height = gate_opening_half_size(item)
            frame_material = "gate_frame"
            if "frame_color" in item:
                color = item["frame_color"]
                attrs = dict(assets.find("material[@name='gate_frame']").attrib)
                frame_material = f"{name}_frame"
                channels = [int(color[i:i + 2], 16) / 255 for i in (1, 3, 5)]
                attrs.update(name=frame_material, rgba=" ".join(map(str, [*channels, 1])))
                ET.SubElement(assets, "material", attrs)
            for side in (-1, 1):
                upright_y = y + side * (half_width + BAR)
                rail_z = z + side * (half_height + BAR)
                box(f"{name}_side_{side}", (x, upright_y, z),
                    (BAR, BAR, half_height + 2 * BAR), frame_material)
                box(f"{name}_bar_{side}", (x, y, rail_z),
                    (BAR, half_width, BAR), frame_material)
                # The stand sits below the cyan silhouette and does not add collisions.
                base_top = 0.055
                box(f"{name}_foot_{side}" if editable else None, (x, upright_y, 0.030),
                    (0.20, 0.12, base_top - 0.030), "gate_mount", decoration=True)
                box(f"{name}_stripe_{side}" if editable else None, (x, upright_y, 0.057),
                    (0.16, 0.015, 0.002), "stripe", decoration=True)
                stand_height = z - half_height - 2 * BAR - base_top
                if editable or stand_height > 0:
                    stand_height = max(0.001, stand_height)
                    box(f"{name}_stand_{side}" if editable else None, (x, upright_y, base_top + stand_height / 2),
                        (0.031, 0.032, stand_height / 2), "gate_mount", decoration=True)
            if "april_tag" in item:
                tag = AprilTagAttachment.from_data(item["april_tag"])
                tag.add_geometry(box, assets, f"{name}_apriltag", x - BAR,
                                 y + MOUNTS[tag.mount] * half_width, z + half_height)
    overview = world.find("camera[@name='overview']")
    if overview_center is None:
        along_course = [0, *(item["x"] for item in course)]
        overview_center = (min(along_course) + max(along_course)) / 2
    overview.set("pos", f"{overview_center - 4.65} -6.2 3.6")
    overview.set("xyaxes", "0.8 -0.6 0 0.18 0.24 0.954")
    overview.set("fovy", "50")
    return ET.tostring(root, encoding="unicode")
