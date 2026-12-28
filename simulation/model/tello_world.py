"""Export body-local editor geometry from the compiled project robot."""
import json
import math
from contextlib import closing

import mujoco as mj
import numpy as np

from simulation.engine import Simulation
from simulation.model.component_mounting import ComponentConfiguration
from simulation.model.robot_definition import RobotDefinition
from simulation.model.robot_registry import get_robot_model
from simulation.model.tello_mount_preview import SWEEP_RADIUS_M, SWEEP_Z_M, add_preview_parts
from simulation.scene_composition import compose_scene


def validate_resting_pose(sim):
    """Check all four feet against the compiled collision scene before arming."""
    model, data = sim.model, sim.data
    root = model.body_rootid[model.geom_bodyid] == sim.drone_id
    for contact in data.contact:
        if root[contact.geom1] != root[contact.geom2] and contact.dist < -.0001:
            raise ValueError("Initial pose intersects the laboratory. Reposition My Robot in World.")
    groups = model.geom_group.copy()
    try:
        # Raycast only against the same physical surfaces used for contacts.
        model.geom_group[:] = np.where(~root & (model.geom_contype != 0), 0, 1)
        mask = np.array([1, 0, 0, 0, 0, 0], dtype=np.uint8)
        geom = np.array([-1], dtype=np.int32)
        normal = np.empty(3)
        for foot in sim.leg_ids:
            radius, half_height = model.geom_size[foot, :2]
            for angle in np.arange(16) * math.tau / 16:
                probe = data.geom_xpos[foot] + [radius*math.cos(angle), radius*math.sin(angle), .001-half_height]
                distance = mj.mj_ray(model, data, probe, np.array([0., 0., -1.]), mask, True, -1, geom, normal)
                if abs(distance-.001) > .0001 or normal[2] < .99999:
                    raise ValueError("Initial pose needs level support under every landing foot. Reposition My Robot in World.")
    finally:
        model.geom_group[:] = groups


def assembly(config_json):
    config = ComponentConfiguration.from_data(json.loads(config_json)) if config_json else ComponentConfiguration("ryze_tello")
    profile = get_robot_model(config.robot_id)
    root_body = RobotDefinition.load(profile.manifest_path).root_body
    scene = add_preview_parts(compose_scene(profile, [], world_preset="empty"), root_body, config)
    parts = []
    with closing(Simulation(robot_model_id=profile.model_id, component_configuration=config,
                            scene_xml=scene, preview_only=True, render=False)) as sim:
        m, d = sim.model, sim.data
        root = m.body(root_body).id
        for i in range(m.ngeom):
            if m.body_rootid[m.geom_bodyid[i]] != root:
                continue
            name = m.geom(i).name
            # The editor already exports the matching swept hull under its rotor pivot name.
            if name == "tello_editor_mount_probe" or name.startswith(("editor_probe", "prop_sweep_")):
                continue
            mesh = m.geom_type[i] == mj.mjtGeom.mjGEOM_MESH
            material = m.geom_matid[i]
            rgb = m.mat_rgba[material] if material >= 0 else m.geom_rgba[i]
            visual = rgb[3] > .01 and (mesh or name.startswith("editor_"))
            collision = bool(m.geom_contype[i] or m.geom_conaffinity[i]) or name.startswith("prop_inertia")
            if not (visual or collision):
                continue
            if mesh:
                k = m.geom_dataid[i]
                vertices = m.mesh_vert[m.mesh_vertadr[k]:m.mesh_vertadr[k]+m.mesh_vertnum[k]]
                faces = m.mesh_face[m.mesh_faceadr[k]:m.mesh_faceadr[k]+m.mesh_facenum[k]]
            else:
                x,y,z = m.geom_size[i]
                if m.geom_type[i] == mj.mjtGeom.mjGEOM_BOX:
                    vertices = [(a*x,b*y,c*z) for c in (-1,1) for b in (-1,1) for a in (-1,1)]
                    faces = [(a,b,c) for a,b,c,f in [(4,5,7,6),(2,3,1,0),(0,1,5,4),(3,2,6,7),(2,0,4,6),(1,3,7,5)] for a,b,c in [(a,b,c),(a,c,f)]]
                else:
                    # Circumscribed contact envelope for round proxies.
                    length = y + (x if m.geom_type[i] == mj.mjtGeom.mjGEOM_CAPSULE else 0)
                    radius = x / math.cos(math.pi/16)
                    vertices = [(radius*math.cos(j*math.tau/16),radius*math.sin(j*math.tau/16),s*length)
                                for s in (-1,1) for j in range(16)]
                    faces = [(a,b,c) for j in range(16) for a,b,c in
                             [(j,(j+1)%16,(j+1)%16+16),(j,(j+1)%16+16,j+16),(16,16+j,16+(j+1)%16),(0,(j+1)%16,j)]]
            local = (np.asarray(vertices) @ d.geom_xmat[i].reshape(3,3).T + d.geom_xpos[i]-d.xpos[root]) @ d.xmat[root].reshape(3,3)
            if name.startswith("prop_inertia"):
                center = np.mean(local, axis=0)
                local[:, :2] = center[:2] + (local[:, :2] - center[:2]) * (SWEEP_RADIUS_M / m.geom_size[i, 0])
                local[:, 2] = np.where(local[:, 2] < center[2], *SWEEP_Z_M)
            parts.append(dict(name=name, vertices=local.round(7).flatten().tolist(), faces=np.asarray(faces).flatten().tolist() if visual else [],
                              solid=collision, color="#"+"".join(f"{round(float(c)*255):02X}" for c in rgb[:3])))
        return dict(parts=parts, name=profile.display_name, mass=float(m.body_subtreemass[root]), modules=len(config.experimental_attachments))
