"""Build the TLW004 display mesh with Blender 4.5.

Run with blender -b --factory-startup --python author_visual.py -- OUTPUT_DIRECTORY
The MJCF mesh coordinates are metres. The layout dimensions below are millimetres.
"""

import bpy
import bmesh
import json
import math
import sys
import xml.etree.ElementTree as ET
from pathlib import Path
from mathutils import Matrix, Vector


PALETTE = {
    "cap": ("Warm white cover", (0.84, 0.86, 0.86), 0.29, 0.0),
    "frame": ("Graphite molded frame", (0.075, 0.083, 0.095), 0.43, 0.0),
    "pack": ("Battery polymer", (0.049, 0.054, 0.059), 0.37, 0.0),
    "rubber": ("Rubber feet and apertures", (0.021, 0.025, 0.03), 0.62, 0.0),
    "metal": ("Motor and port metal", (0.19, 0.22, 0.25), 0.32, 0.64),
    "prop": ("Dark propeller nylon", (0.053, 0.061, 0.072), 0.35, 0.0),
    "glass": ("Camera glass", (0.037, 0.105, 0.16), 0.11, 0.4),
    "led": ("Status indicator", (0.12, 0.63, 0.34), 0.28, 0.0),
}
# Photo-derived stations set the layout inside the published nominal envelope.
MOTOR_X = 41.25
MOTOR_Y = 44.0
ROTOR_PLANE_Z = 16.2
PROP_RADIUS = 38.1
SEGMENTS = 48


def rgba(color):
    return (*color, 1)


def material(label, color, roughness, metallic):
    result = bpy.data.materials.new(label)
    result.diffuse_color = rgba(color)
    result.use_nodes = True
    shader = result.node_tree.nodes.get("Principled BSDF")
    shader.inputs["Base Color"].default_value = rgba(color)
    shader.inputs["Roughness"].default_value = roughness
    shader.inputs["Metallic"].default_value = metallic
    return result


def mesh_object(name, material_key, vertices_mm, faces):
    mesh = bpy.data.meshes.new(name)
    mesh.from_pydata([tuple(component * 0.001 for component in point) for point in vertices_mm], [], faces)
    mesh.update()
    body = bmesh.new()
    body.from_mesh(mesh)
    bmesh.ops.recalc_face_normals(body, faces=list(body.faces))
    body.to_mesh(mesh)
    body.free()
    obj = bpy.data.objects.new(name, mesh)
    aircraft.objects.link(obj)
    obj.data.materials.append(materials[material_key])
    obj["tello_material"] = material_key
    for polygon in mesh.polygons:
        polygon.use_smooth = len(polygon.vertices) == 4
    return obj


def loft(name, material_key, rings, closed=False):
    """Sweep ordered equal-size section loops, with optional closure around a hole."""
    count = len(rings[0])
    faces = []
    for row in range(len(rings) if closed else len(rings) - 1):
        next_row = (row + 1) % len(rings)
        for col in range(count):
            next_col = (col + 1) % count
            faces.append((row * count + col, row * count + next_col,
                          next_row * count + next_col, next_row * count + col))
    if not closed:
        faces.extend([tuple(reversed(range(count))),
                      tuple(range((len(rings) - 1) * count, len(rings) * count))])
    return mesh_object(name, material_key, [point for ring in rings for point in ring], faces)


def smooth_outline(points):
    """Catmull-Rom interpolation preserves the recorded outline landmarks."""
    result = []
    n = len(points)
    for i, point in enumerate(points):
        a, b, c, d = (Vector(points[j % n]) for j in (i - 1, i, i + 1, i + 2))
        for fraction in (0, 0.25, 0.5, 0.75):
            t2 = fraction * fraction
            t3 = t2 * fraction
            result.append(tuple(0.5 * (2 * b + (c - a) * fraction
                                       + (2 * a - 5 * b + 4 * c - d) * t2
                                       + (3 * b - a - 3 * c + d) * t3)))
    return result


def molded_body():
    outline = smooth_outline([
        (-34.0, 0), (-34.0, -6.0), (-33.4, -10.0), (-33.3, -13.1), (-31.5, -15.0),
        (-24.0, -16.3), (-10.0, -16.0), (3.0, -16.1), (18.0, -17.1), (27.0, -16.0),
        (31.7, -13.1), (33.4, -7.8), (34.0, 0),
        (33.4, 7.8), (31.7, 13.1), (27.0, 16.0), (18.0, 17.1), (3.0, 16.1),
        (-10.0, 16.0), (-24.0, 16.3), (-31.5, 15.0), (-33.3, 13.1), (-33.4, 10.0), (-34.0, 6.0),
    ])
    base = [(0.92, 0.79, -13.0), (1.0, 0.93, -11.2),
            (1.025, 0.995, -7.2), (1.022, 1.012, -1.0), (0.995, 0.986, 2.8)]
    loft("Lower molded chassis", "frame",
         [[(x * sx, y * sy, z) for x, y in outline] for sx, sy, z in base])
    crown = [(1.0, 0.992, 2.5), (1.012, 1.022, 3.8), (1.002, 1.012, 6.6),
             (0.982, 0.977, 9.0), (0.933, 0.898, 11.6), (0.876, 0.823, 12.9),
             (0.77, 0.71, 13.8), (0.52, 0.50, 14.45), (0.20, 0.20, 14.65)]
    rings = []
    for sx, sy, z in crown:
        loop = []
        for x, y in outline:
            rear_cutout = max(0, min(1, (-x - 26) / 7)) * max(0, 1 - (y / 10.5) ** 4)
            notch_weight = max(0.0, min(1.0, (12.0 - z) / 8.5))
            xx = x * sx + 3.25 * rear_cutout * notch_weight
            zz = z + 0.24 * x / 34 - 0.55 * rear_cutout * notch_weight
            loop.append((xx, y * sy, zz))
        rings.append(loop)
    loft("Snap-on upper cover", "cap", rings)


def softened_box(name, material_key, center, size, bevel):
    bpy.ops.mesh.primitive_cube_add(size=1, location=tuple(coord * 0.001 for coord in center))
    obj = bpy.context.object
    obj.name = name
    obj.dimensions = tuple(component * 0.001 for component in size)
    bpy.ops.object.transform_apply(location=False, rotation=False, scale=True)
    edge = obj.modifiers.new("Molded edge", "BEVEL")
    edge.width = bevel * 0.001
    edge.segments = 4
    bpy.ops.object.modifier_apply(modifier=edge.name)
    normals = obj.modifiers.new("Area-weighted normals", "WEIGHTED_NORMAL")
    bpy.ops.object.modifier_apply(modifier=normals.name)
    for collection in list(obj.users_collection):
        collection.objects.unlink(obj)
    aircraft.objects.link(obj)
    obj.data.materials.append(materials[material_key])
    obj["tello_material"] = material_key
    return obj


def circular_section(name, material_key, center, profile, axis="z", closed=False):
    rings = []
    for radius, level in profile:
        ring = []
        for i in range(SEGMENTS):
            angle = i * math.tau / SEGMENTS
            a, b = radius * math.cos(angle), radius * math.sin(angle)
            offset = (level, a, b) if axis == "x" else (a, b, level)
            ring.append(tuple(Vector(center) + Vector(offset)))
        rings.append(ring)
    return loft(name, material_key, rings, closed=closed)


def strut(name, sections):
    rings = []
    for idx, (x, y, z, width, height) in enumerate(sections):
        previous = Vector(sections[max(0, idx - 1)][:3])
        following = Vector(sections[min(idx + 1, len(sections) - 1)][:3])
        along = following - previous
        across = Vector((-along.y, along.x, 0)).normalized()
        ring = []
        for index in range(16):
            angle = index * math.tau / 16
            u, v = math.cos(angle), math.sin(angle)
            across_dist = width / 2 * math.copysign(abs(u) ** 0.68, u)
            up = height / 2 * math.copysign(abs(v) ** 0.68, v)
            ring.append((x + across.x * across_dist, y + across.y * across_dist, z + up))
        rings.append(ring)
    return loft(name, "frame", rings)


def blade(name, center, heading, handed):
    # Radial station, chord, chord offset, thickness and geometric pitch.
    sections = [(2.6, 2.7, -0.45, 1.4, 34), (5.4, 4.7, -0.30, 1.55, 30),
                (9.3, 7.2, 0.2, 1.21, 26), (14.2, 8.5, 0.9, 0.96, 20),
                (19.8, 7.7, 1.5, 0.80, 16), (25.6, 6.0, 1.7, 0.65, 12),
                (31.2, 4.55, 1.45, 0.58, 9), (35.8, 3.55, 1.17, 0.46, 8),
                (37.5, 2.4, 1.0, 0.37, 7), (38.1, 0.25, 0, 0.18, 7)]
    yaw = math.radians(heading)
    direction = Vector((math.cos(yaw), math.sin(yaw), 0))
    chord_axis = Vector((-math.sin(yaw), math.cos(yaw), 0))
    rings = []
    for radius, chord, shift, thickness, pitch in sections:
        ring = []
        twist = math.radians(pitch * handed)
        for index in range(20):
            angle = index * math.tau / 20
            across = (shift + 0.5 * chord * math.cos(angle)) * handed
            camber = 0.11 * math.sin(angle) ** 2 * math.sin(math.pi * radius / PROP_RADIUS)
            thickness_offset = thickness / 2 * math.sin(angle) + camber
            tangent = across * math.cos(twist) - thickness_offset * math.sin(twist)
            z = across * math.sin(twist) + thickness_offset * math.cos(twist)
            limiter = min(1, PROP_RADIUS / math.hypot(radius, tangent))
            point = (Vector(center) + direction * radius * limiter
                     + chord_axis * tangent * limiter + Vector((0, 0, z)))
            ring.append(tuple(point))
        rings.append(ring)
    return loft(name, "prop", rings)


def motors_and_arms():
    for corner, x_sign, y_sign, angle, handed in (
        ("FL", 1, 1, -46, 1), ("FR", 1, -1, 46, -1),
        ("RR", -1, -1, -47, 1), ("RL", -1, 1, 47, -1),
    ):
        x, y = x_sign * MOTOR_X, y_sign * MOTOR_Y
        strut(f"{corner} swept main spar", [
            (x_sign * 7.5, y_sign * 14.5, -4.7, 4.8, 4.65),
            (x_sign * 14, y_sign * 21, -4.7, 3.95, 4.1),
            (x - x_sign * 13.4, y - y_sign * 10.8, -3.4, 3.15, 3.5),
            (x - x_sign * 3.3, y - y_sign * 3.3, -2.5, 3.3, 3.3),
        ])
        strut(f"{corner} outer brace", [
            (x_sign * 29.5, y_sign * 13.9, -4.0, 3.2, 3.6),
            (x_sign * 32, y_sign * 21.3, -3.75, 2.2, 2.95),
            (x_sign * 37.6, y_sign * 35.5, -2.8, 2.25, 2.7),
            (x + x_sign * 0.25, y - y_sign * 4.3, -2.2, 2.75, 3.2),
        ])
        circular_section(f"{corner} motor frame hoop", "frame", (x, y, 0),
                         [(4.8, -5.3), (5.0, -4.5), (5.0, -0.7), (4.72, 0.2),
                          (4.29, 0.2), (4.25, -5.3)], closed=True)
        circular_section(f"{corner} brushed motor can", "metal", (x, y, 0),
                         [(3.88, -8.65), (4.24, -8.2), (4.25, 11.08), (4.02, 11.6)])
        circular_section(f"{corner} lower motor mount", "frame", (x, y, 0),
                         [(4.1, -17.3), (4.55, -16.7), (4.64, -9.0), (4.33, -7.5)])
        circular_section(f"{corner} landing pad", "rubber", (x, y, 0),
                         [(3.7, -20.0), (4.08, -19.65), (4.15, -17.6), (3.95, -16.9)])
        circular_section(f"{corner} shaft", "metal", (x, y, 0),
                         [(0.85, 11.57), (0.85, 15.5)])
        circular_section(f"{corner} propeller hub", "prop", (x, y, 0),
                         [(3.15, 13.15), (3.38, 13.7), (3.38, 18.2),
                          (2.83, 20.25), (2.1, 21.0), (0.72, 21.0)])
        circular_section(f"{corner} hub insert", "rubber", (x, y, 0),
                         [(0.64, 20.8), (0.64, 21.0)])
        for half in (0, 180):
            blade(f"{corner} blade {half}", (x, y, ROTOR_PLANE_Z), angle + half, handed)


def front_rear_and_underside():
    softened_box("Nose fascia", "frame", (32.7, 0, -3.8), (7.4, 27.1, 13.2), 2.15)
    softened_box("Recessed camera opening", "rubber", (36.35, 1.1, -3.4), (0.65, 11.3, 7.7), 0.28)
    circular_section("Lens barrel rim", "metal", (36.65, 1.1, -3.3),
                     [(3.27, 0), (3.27, 0.25), (2.92, 0.32), (2.73, 0.1)], axis="x", closed=True)
    circular_section("Forward lens", "glass", (36.66, 1.1, -3.3),
                     [(2.73, -0.1), (2.65, 0.11), (2.1, 0.25), (0.61, 0.29)], axis="x")
    circular_section("Status light bezel", "rubber", (36.40, -9.8, -3.4),
                     [(1.58, -0.4), (1.58, 0), (1.2, 0.17)], axis="x")
    circular_section("Status LED", "led", (36.56, -9.8, -3.4),
                     [(1.1, -0.04), (1.1, 0.10), (0.84, 0.18)], axis="x")

    softened_box("Rear battery recess", "rubber", (-34.3, 0, -4.3), (3.0, 26.2, 13.0), 0.9)
    softened_box("Battery cartridge face", "pack", (-35.25, 0, -4.8), (2.55, 22.8, 10.8), 0.86)
    softened_box("Battery latch recess", "rubber", (-36.54, 0, -4.2), (0.40, 13.1, 2.35), 0.15)
    softened_box("Battery release tab", "frame", (-36.73, 0, -3.85), (0.55, 10.3, 1.24), 0.20)
    for y in (-7.7, -3.9, 0, 3.9, 7.7):
        softened_box("Battery latch grip", "frame", (-36.96, y, -6.8), (0.26, 1.9, 0.46), 0.11)

    softened_box("Micro USB bezel", "metal", (16, -17.27, -4.3), (7.35, 1.35, 2.65), 0.5)
    softened_box("Micro USB recess", "rubber", (16, -18.04, -4.3), (5.85, 0.35, 1.55), 0.16)
    softened_box("Power button recess", "rubber", (13.7, 16.6, -4.25), (5.1, 0.7, 2.85), 0.29)
    softened_box("Power button", "frame", (13.7, 17.0, -4.25), (3.45, 0.75, 1.74), 0.37)

    softened_box("Underside sensor carrier", "frame", (-10.5, 0, -12.9), (22.5, 23.8, 3.1), 0.9)
    for y in (-6.2, 6.2):
        circular_section("Infrared sensor well", "rubber", (-10.1, y, -14.7),
                         [(2.65, -0.10), (2.83, 0.21), (2.83, 0.88)])
        circular_section("Infrared window", "glass", (-10.1, y, -14.7),
                         [(1.94, -0.14), (2.18, 0.01), (2.28, 0.36)])
    circular_section("Downward optics bezel", "rubber", (-17.35, 0, -14.7),
                     [(2.5, -0.22), (2.72, 0.05), (2.72, 0.76)])
    circular_section("Internal positioning optics", "glass", (-17.35, 0, -14.7),
                     [(1.35, -0.25), (1.9, -0.21), (2.0, 0.11)])
    for x in (-5.1, -1.8, 1.5, 4.8, 8.1, 11.4, 14.7, 18.0):
        shortened = 12.1 if x >= 14 else 15.0
        softened_box("Underside cooling slot recess", "rubber", (x, 0, -13.05),
                    (1.55, shortened, 0.57), 0.235)
    for x in (-25.5, 22.7):
        for y in (-9.8, 9.8):
            circular_section("Underside fastener seat", "rubber", (x, y, -12.85),
                             [(1.72, -0.52), (1.85, -0.34), (1.85, 0.46)])
            circular_section("Recessed fastener head", "metal", (x, y, -12.85),
                             [(0.88, -0.55), (1.10, -0.39), (1.12, 0.0)])


def export_visual(output):
    names = {key: f"tello_mesh_{key}" for key in materials if key != "prop"}
    names.update((f"prop_{corner}", f"tello_mesh_prop_{corner}") for corner in ("fl", "fr", "rr", "rl"))
    xml_root = ET.Element("mujocoinclude")
    all_vertices = []
    airframe = []
    exported_parts = {}
    for key, name in names.items():
        vertices, triangles = [], []
        for obj in aircraft.objects:
            material = obj["tello_material"]
            group = f"prop_{obj.name[:2].lower()}" if material == "prop" else material
            if group != key:
                continue
            mesh = obj.data
            mesh.calc_loop_triangles()
            offset = len(vertices)
            positions = [obj.matrix_world @ vertex.co for vertex in mesh.vertices]
            vertices.extend(positions)
            exported_parts[obj.name] = positions
            if " blade " not in obj.name:
                airframe.extend(positions)
            triangles.extend(tuple(offset + i for i in tri.vertices) for tri in mesh.loop_triangles)
        all_vertices.extend(vertices)
        # Bevelled small details are combined only by material for the runtime asset.
        ET.SubElement(xml_root, "mesh", {
            "name": name,
            "vertex": " ".join(f"{coordinate:.8f}" for vertex in vertices for coordinate in vertex),
            "face": " ".join(str(index) for triangle in triangles for index in triangle),
        })
    ET.indent(xml_root)
    with (output / "visual_meshes.xml").open("w", encoding="utf-8", newline="\n") as dest:
        dest.write("<!-- Generated with author_visual.py. Coordinates are metres. -->\n")
        dest.write(ET.tostring(xml_root, encoding="unicode") + "\n")

    def extent(points):
        low = [1000 * min(v[i] for v in points) for i in range(3)]
        high = [1000 * max(v[i] for v in points) for i in range(3)]
        return {"min": [round(x, 3) for x in low], "max": [round(x, 3) for x in high],
                "size": [round(b - a, 3) for a, b in zip(low, high)]}

    rotor_centers = []
    radial_limits = []
    corners = ("FL", "FR", "RR", "RL")
    for corner in corners:
        hoop = extent(exported_parts[f"{corner} motor frame hoop"])
        center = [(lo + hi) / 2 for lo, hi in zip(hoop["min"], hoop["max"])]
        rotor_centers.append(center)
        blades = exported_parts[f"{corner} blade 0"] + exported_parts[f"{corner} blade 180"]
        radial_limits.append(max(math.hypot(1000 * p.x - center[0], 1000 * p.y - center[1]) for p in blades))
    dx = max(v[0] for v in rotor_centers) - min(v[0] for v in rotor_centers)
    dy = max(v[1] for v in rotor_centers) - min(v[1] for v in rotor_centers)
    sweep = [max(center[i] + radius for center, radius in zip(rotor_centers, radial_limits))
             - min(center[i] - radius for center, radius in zip(rotor_centers, radial_limits)) for i in (0, 1)]
    lens = extent(exported_parts["Forward lens"])
    windows = extent([vertex for name, points in exported_parts.items()
                      if name.startswith("Infrared window") for vertex in points])
    # Small rendering clearances sit just outside the modeled lens and windows.
    forward_camera = [round(lens["max"][0] + 0.10, 3),
                      *(round((lens["min"][i] + lens["max"][i]) / 2, 3) for i in (1, 2))]
    downward_tof = [*(round((windows["min"][i] + windows["max"][i]) / 2, 3) for i in (0, 1)),
                    round(windows["min"][2] - 0.06, 3)]
    landmarks = {f"rotor_{corner.lower()}": [*center[:2], ROTOR_PLANE_Z]
                 for corner, center in zip(corners, rotor_centers)}
    landmarks.update(tello_forward=forward_camera, tello_tof=downward_tof)
    metadata = {"units": "mm", "airframe": extent(airframe), "posed_blades": extent(all_vertices),
                "motor_centers_xy": [center[:2] for center in rotor_centers],
                "motor_spacing_xy": [dx, dy], "motor_diagonal": round(math.hypot(dx, dy), 3),
                "propeller_diameters": [round(2 * radius, 3) for radius in radial_limits],
                "swept_xy": [round(span, 3) for span in sweep], "landmark_origins": landmarks}
    (output / "measurements.json").write_text(json.dumps(metadata, indent=2) + "\n", encoding="utf-8")
    return landmarks


def save_editable_source(output, landmarks):
    references = bpy.data.collections.new("Simulation alignment datums")
    bpy.context.scene.collection.children.link(references)
    for name, coordinates in landmarks.items():
        marker = bpy.data.objects.new(name, None)
        references.objects.link(marker)
        marker.location = tuple(coordinate * 0.001 for coordinate in coordinates)
        marker.empty_display_type = "ARROWS"
        marker.empty_display_size = 0.006
    # Marker +Z points along the modeled ray or thrust direction.
    bpy.data.objects["tello_forward"].rotation_euler.y = math.pi / 2
    bpy.data.objects["tello_tof"].rotation_euler.x = math.pi
    for screen in bpy.data.screens:
        for area in screen.areas:
            if area.type == "VIEW_3D":
                view = area.spaces.active
                view.clip_start = 0.001
                view.region_3d.view_location = (0, 0, 0)
                view.region_3d.view_distance = 0.31
                view.region_3d.view_rotation = Vector((0.85, -1.05, 0.72)).to_track_quat("Z", "Y")
    bpy.ops.wm.save_as_mainfile(filepath=str(output / "tello.blend"), compress=True)


def render_review(output):
    scene = bpy.context.scene
    scene.render.engine = "CYCLES"
    scene.cycles.samples = 24
    scene.cycles.use_denoising = True
    scene.render.resolution_x = 1140
    scene.render.resolution_y = 840
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = "PNG"
    scene.world.use_nodes = True
    background = scene.world.node_tree.nodes.get("Background")
    background.inputs["Color"].default_value = (0.32, 0.37, 0.44, 1)
    background.inputs["Strength"].default_value = 0.37

    def lamp(name, position, power, size, color):
        data = bpy.data.lights.new(name, type="AREA")
        data.energy, data.shape, data.size, data.color = power, "DISK", size, color
        light = bpy.data.objects.new(name, data)
        scene.collection.objects.link(light)
        light.location = position
        light.rotation_euler = (-light.location).to_track_quat("-Z", "Y").to_euler()

    lamp("Large key", (0.18, -0.17, 0.26), 1.00, 0.24, (1.0, 0.93, 0.86))
    lamp("Cool fill", (0.12, 0.23, 0.13), 0.58, 0.22, (0.85, 0.90, 1.0))
    lamp("Edge light", (-0.20, 0.06, 0.24), 1.20, 0.20, (1.0, 1.0, 1.0))
    lamp("Underside fill", (0.00, -0.10, -0.21), 0.66, 0.24, (0.9, 0.95, 1.0))

    surface = material("Review backdrop", (0.19, 0.225, 0.27), 0.87, 0.0)
    bpy.ops.mesh.primitive_plane_add(size=3, location=(0, 0, -0.0202))
    ground = bpy.context.object
    ground.name = "Review backdrop"
    ground.data.materials.append(surface)
    camera_data = bpy.data.cameras.new("Review camera")
    camera = bpy.data.objects.new("Review camera", camera_data)
    scene.collection.objects.link(camera)
    scene.camera = camera
    camera_data.clip_start = 0.001
    camera_data.type = "ORTHO"
    camera_data.ortho_scale = 0.203
    for name, direction, up in (
        ("front", (1, 0, 0), (0, 0, 1)),
        ("top", (0, 0, 1), (1, 0, 0)),
        ("side", (0, -1, 0), (0, 0, 1)),
        ("underside", (0, 0, -1), (1, 0, 0)),
        ("perspective", (0.85, -1.05, 0.72), (0, 0, 1)),
    ):
        if name == "perspective":
            camera_data.type = "PERSP"
            camera_data.lens = 58
            camera.location = Vector(direction).normalized() * 0.36
        else:
            camera.location = Vector(direction).normalized() * 0.42
        backward = camera.location.normalized()
        right = Vector(up).cross(backward).normalized()
        vertical = backward.cross(right)
        camera.rotation_euler = Matrix((right, vertical, backward)).transposed().to_euler()
        ground.hide_render = name in ("front", "side", "underside")
        scene.render.filepath = str(output / f"{name}.png")
        bpy.ops.render.render(write_still=True)


output = Path(sys.argv[sys.argv.index("--") + 1]).resolve()
output.mkdir(parents=True, exist_ok=True)
bpy.ops.object.select_all(action="SELECT")
bpy.ops.object.delete(use_global=False)
scene = bpy.context.scene
scene.unit_settings.system = "METRIC"
scene.unit_settings.length_unit = "MILLIMETERS"
aircraft = bpy.data.collections.new("Tello visual assembly")
scene.collection.children.link(aircraft)
materials = {key: material(*description) for key, description in PALETTE.items()}
molded_body()
motors_and_arms()
front_rear_and_underside()
bpy.context.view_layer.update()
landmarks = export_visual(output)
options = sys.argv[sys.argv.index("--") + 2:]
if "--blend" in options:
    save_editable_source(output, landmarks)
if "--render" in options:
    render_review(output)
