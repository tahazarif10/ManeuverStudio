"""Robot-only visual parts and interference checks for experimental mounts."""

import xml.etree.ElementTree as ET
from itertools import product

import mujoco
import numpy as np

from simulation.model.sensor_mounting import CAMERA_ID, SensorMount


PROBE = "tello_editor_mount_probe"
# Standard Tello's documented 76.2 mm diameter. The height range covers
# the authored blade geometry (13.15–21.00 mm in body coordinates).
ROTOR_INTERFERENCE = "Mount intersects a rotor swept volume. Keep the module clear of the blades."
SWEEP_RADIUS_M = .0381
SWEEP_Z_M = (.01315, .021)
ATTACHMENT_GAP_M = .0006


def module_visual(profile):
    """Primitives shared by the mounted model and the placement overlay."""
    width, height, depth = profile.dimensions_m
    camera = profile.kind == "camera"
    board = .001 if camera else .00065
    front = depth / 2
    pieces = [("board", "box", (0, 0, (board-depth)/2), (width/2, height/2, board/2),
               profile.color)]
    if camera:
        pieces.extend([
            ("housing", "box", (0, 0, .0005), (.0062, .006, .0045), ".08 .09 .10 1"),
            ("lens", "cylinder", (0, 0, front-.0010), (.0044, .0010), ".09 .20 .29 1"),
        ])
    else:
        pieces.append(("package", "box", (0, 0, front-.0006), (.00245, .00125, .0006), ".07 .08 .09 1"))
        pieces.extend((f"window_{i}", "box", (x, 0, front-.00004), (.00060, .00055, .00004), ".66 .49 .25 1")
                      for i, x in enumerate((-.0013, .0013)))
    return pieces


def experimental_anchors(sim):
    """Mount suggestions on the modeled shell proxy, never stock hardware datums."""
    shell = sim.model.geom("airframe")
    return [
        {"name": name, "surface_m": [float(shell.pos[0] + direction * shell.size[0] * .46),
                                      float(shell.pos[1]), float(shell.pos[2] + shell.size[2])]}
        for name, direction in (("Forward roof", 1.30), ("Center roof", 0), ("Rear roof", -1.30))
    ]
CLEARANCE_TOLERANCE_M = 0.00015


def add_preview_parts(base_scene, root_body, configuration):
    tree = ET.fromstring(base_scene)
    body = next(item for item in tree.iter("body") if item.get("name") == root_body)
    # The nonidentity initial rotation prevents the compiler from caching a
    # body-aligned frame for the probe, whose orientation changes during edits.
    ET.SubElement(body, "geom", name=PROBE, type="box", size=".005 .005 .005",
                  pos="0 0 2", quat="1 0 0 .1", mass="0", contype="0", conaffinity="0", rgba="0 0 0 0")
    for mount in configuration.experimental_attachments:
        rotation = np.asarray(mount.orientation_wxyz)
        for part, shape, center, size, rgba in module_visual(mount.profile):
            offset = np.empty(3)
            mujoco.mju_rotVecQuat(offset, np.asarray(center, dtype=np.float64), rotation)
            ET.SubElement(body, "geom", name=f"editor_{mount.sensor_id}_{part}", type=shape,
                          size=" ".join(map(str, size)), pos=" ".join(map(str, mount.position_m + offset)),
                          quat=" ".join(map(str, rotation)), mass="0", contype="0", conaffinity="0", rgba=rgba)

    return ET.tostring(tree, encoding="unicode")


def prepare_studio_scene(scene):
    """Style only the isolated Robot preview."""
    root = ET.fromstring(scene)
    ET.SubElement(root, "statistic", extent=".30", center="0 0 .025")
    headlight = root.find("visual/headlight")
    headlight.set("ambient", ".28 .28 .29")
    headlight.set("diffuse", ".43 .43 .43")
    headlight.set("specular", ".06 .06 .06")
    assets = root.find("asset")
    ET.SubElement(assets, "texture", name="editor_studio_floor", type="2d", builtin="flat", width="768", height="768")
    ET.SubElement(assets, "material", name="editor_studio_floor", texture="editor_studio_floor",
                  texrepeat="1 1", emission=".16", specular="0", shininess="0", reflectance="0")
    world = root.find("worldbody")
    ground = world.find("geom[@name='ground']")
    ground.set("material", "editor_studio_floor")
    ground.set("rgba", "1 1 1 1")
    ground.set("size", ".97 .97 .1")
    ground.set("group", "5")
    for light in world.findall("light"):
        world.remove(light)
    ET.SubElement(world, "light", name="editor_key", pos=".18 -.23 .36", dir="-.18 .23 -.36",
                  castshadow="false", diffuse=".49 .49 .47", specular=".22 .22 .20",
                  cutoff="65", exponent="3", attenuation="1 .6 1.4")
    ET.SubElement(world, "light", name="editor_fill", pos="-.19 .15 .20", dir=".14 -.10 -.21",
                  castshadow="false", diffuse=".32 .32 .38", specular=".08 .08 .10",
                  cutoff="70", exponent="3", attenuation="1 .6 2")
    return ET.tostring(root, encoding="unicode")


def paint_studio_floor(model):
    """Bake a neutral light pool and soft contact occlusion once before upload."""
    texture = model.texture("editor_studio_floor").id
    height = int(model.tex_height[texture])
    width = int(model.tex_width[texture])
    half = model.geom("ground").size[:2]
    x = np.linspace(-half[0], half[0], width)[None, :]
    y = np.linspace(half[1], -half[1], height)[:, None]
    light = .51 + .16 * np.exp(-((x - .025) / .16)**2 - ((y + .035) / .14)**2)
    light -= .18 * np.exp(-(x / .042)**2 - (y / .026)**2)
    for name in ("foot_fl", "foot_fr", "foot_rr", "foot_rl"):
        fx, fy = model.geom(name).pos[:2]
        light -= .24 * np.exp(-(((x-fx)/.009)**2 + ((y-fy)/.009)**2))
    color = np.rint(255 * np.clip(light[:, :, None] * (.965, .955, 1.03), 0, 1)).astype(np.uint8)
    start = int(model.tex_adr[texture])
    model.tex_data[start:start + color.size] = color.ravel()


def _supports_mount(shell, mount):
    """Require the PCB rear interface near a shell face, with its normal facing out."""
    rotation = np.empty(9)
    mujoco.mju_quat2Mat(rotation, np.asarray(mount.orientation_wxyz))
    axes = rotation.reshape(3, 3)
    normal = axes[:, 2]
    axis = int(np.argmax(np.abs(normal)))
    if abs(normal[axis]) < .995:
        return False

    width, length, depth = mount.profile.dimensions_m
    rear = np.asarray(mount.position_m) - normal * depth / 2 - shell.pos
    side = np.sign(normal[axis])
    # The central rear interface must be supported. The component envelope
    # may extend past the shell as long as it clears the other geometry.
    for u in (-width * .20, width * .20):
        for v in (-length * .20, length * .20):
            point = rear + u * axes[:, 0] + v * axes[:, 1]
            gap = side * point[axis] - shell.size[axis]
            if not -CLEARANCE_TOLERANCE_M <= gap <= ATTACHMENT_GAP_M:
                return False
            if any(abs(point[j]) > shell.size[j] for j in range(3) if j != axis):
                return False
    return True


def draft_mass_properties(sim, configuration, mount):
    props = sim.robot_properties
    mass = props["total_mass_kg"]
    moment = np.asarray(props["center_of_mass_body_m"]) * mass
    for previous in configuration.experimental_attachments:
        if previous.sensor_id == mount.sensor_id:
            mass -= previous.profile.mass_kg
            moment -= np.asarray(previous.position_m) * previous.profile.mass_kg
            break
    mass += mount.profile.mass_kg
    moment += np.asarray(mount.position_m) * mount.profile.mass_kg
    return {"draft_mass_kg": mass, "draft_center_m": (moment / mass).tolist()}


def _swept_rotor_interference(sim, mount):
    """Intersect the rotated box with the blade slab, then test its XY footprint."""
    rotation = np.empty(9)
    mujoco.mju_quat2Mat(rotation, np.asarray(mount.orientation_wxyz))
    corners = np.asarray(list(product((-1, 1), repeat=3))) * (np.asarray(mount.profile.dimensions_m) / 2)
    corners = corners @ rotation.reshape(3, 3).T + mount.position_m
    low, high = SWEEP_Z_M
    points = [tuple(point[:2]) for point in corners if low <= point[2] <= high]
    for i, start in enumerate(corners):
        for bit in (1, 2, 4):
            if i & bit:
                continue
            end = corners[i | bit]
            for z in (low, high):
                if min(start[2], end[2]) < z < max(start[2], end[2]):
                    t = (z - start[2]) / (end[2] - start[2])
                    points.append(tuple((start + t * (end - start))[:2]))
    if not points:
        return False

    def cross(a, b, c):
        return (b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0])

    def chain(vertices):
        hull = []
        for point in vertices:
            while len(hull) >= 2 and cross(hull[-2], hull[-1], point) <= 0:
                hull.pop()
            hull.append(point)
        return hull

    ordered = sorted(set(points))
    hull = chain(ordered)[:-1] + chain(reversed(ordered))[:-1] if len(ordered) > 1 else ordered
    segments = list(zip(hull, hull[1:] + hull[:1]))
    for site in sim.robot_definition.rotor_sites:
        center = sim.model.site(site).pos[:2]
        if len(hull) > 2 and all(cross(a, b, center) >= 0 for a, b in segments):
            return True
        for a, b in segments:
            start = np.asarray(a)
            edge = np.asarray(b) - start
            length_sq = edge @ edge
            t = np.clip((center - start) @ edge / length_sq, 0, 1) if length_sq else 0
            offset = center - start - t * edge
            if offset @ offset <= SWEEP_RADIUS_M ** 2:
                return True
    return False


def check_placement(sim, draft):
    mount = SensorMount.from_data(draft)
    model, data = sim.model, sim.data
    probe = model.geom(PROBE).id
    saved = tuple(arr[probe].copy() for arr in (model.geom_pos, model.geom_quat, model.geom_size))
    model.geom_pos[probe] = mount.position_m
    model.geom_quat[probe] = mount.orientation_wxyz
    model.geom_size[probe] = np.asarray(mount.profile.dimensions_m) / 2
    try:
        mujoco.mj_forward(model, data)
        for geom in range(model.ngeom):
            if model.geom_bodyid[geom] != sim.drone_id:
                continue
            name = model.geom(geom).name
            if not model.geom_contype[geom] or name == f"component_{mount.sensor_id}":
                continue
            distance = mujoco.mj_geomDistance(model, data, probe, geom, .002, None)
            if distance < -CLEARANCE_TOLERANCE_M:
                if name.startswith("prop_sweep_"):
                    raise ValueError(ROTOR_INTERFERENCE)
                label = f"mounted sensor {name.removeprefix('component_')}" if name.startswith("component_") else "Tello airframe"
                raise ValueError(f"Mount intersects the {label}. Adjust its position or orientation.")
        if data.geom_xpos[probe, 2] - np.abs(data.geom_xmat[probe].reshape(3, 3)[2]) @ model.geom_size[probe] < -.00015:
            raise ValueError("Mount intersects the floor at the starting pose.")
        if _swept_rotor_interference(sim, mount):
            raise ValueError(ROTOR_INTERFERENCE)
        if not _supports_mount(model.geom("airframe"), mount):
            raise ValueError("Mount is disconnected or its rear interface is unsupported. Seat it flat on the modeled shell.")
        return mount
    finally:
        model.geom_pos[probe], model.geom_quat[probe], model.geom_size[probe] = saved
        mujoco.mj_forward(model, data)
