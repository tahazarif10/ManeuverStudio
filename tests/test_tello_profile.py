"""Exercise the experimental model with the real MuJoCo compiler and renderer."""

from contextlib import closing
import json
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest
from xml.etree import ElementTree as ET

import mujoco
import numpy as np

from missions.tello_validation import Mission
from simulation.engine import Simulation, observe
from simulation.model.mjcf import load_scene_tree
from simulation.model.robot_registry import get_robot_model
from simulation.recordings.flight_log import read_rows, read_session
from simulation.studio_worker import CoursePreview, PreviewProjection


ROOT = Path(__file__).resolve().parents[1]
TELLO = "ryze_tello"


class TelloProfileTests(unittest.TestCase):
    def test_compiled_layout_mass_and_inertia(self):
        profile = get_robot_model(TELLO)
        model = mujoco.MjModel.from_xml_path(str(profile.scene_path))
        data = mujoco.MjData(model)
        body = model.body("tello")
        self.assertAlmostEqual(body.mass.item(), 0.080)
        self.assertEqual(profile.built_in_battery_mass_kg, 0.025)
        # Remove only the stock battery from a copy to verify its compiled contribution.
        tree = load_scene_tree(profile.scene_path)
        airframe = tree.find("./worldbody/body[@name='tello']")
        airframe.remove(airframe.find("./geom[@name='stock_battery']"))
        dry = mujoco.MjModel.from_xml_string(ET.tostring(tree, encoding="unicode"))
        self.assertAlmostEqual(dry.body("tello").mass.item(), 0.055)
        self.assertTrue(np.all(body.inertia > 0))
        self.assertLess(float(max(body.inertia)), float(sum(body.inertia) - max(body.inertia)))
        np.testing.assert_allclose(body.ipos, [-0.0040625, 0, -0.000979375], atol=1e-10)
        np.testing.assert_allclose(body.inertia, [0.00012572836, 0.00007126550, 0.00006279332], rtol=1e-6)

        hoop_ids = [model.geom(f"motor_hoop_{corner}").id for corner in ("fl", "fr", "rr", "rl")]
        xy = model.geom_pos[hoop_ids, :2]
        diameter = 2 * model.geom_size[hoop_ids[0], 0]
        np.testing.assert_allclose(np.ptp(xy, axis=0) + diameter, [0.0925, 0.098])
        foot = model.geom("foot_fl")
        self.assertGreaterEqual(foot.pos[2] - foot.size[1] + data.qpos[2], 0)
        visual_ids = [i for i in range(model.ngeom) if model.geom(i).name.startswith("visual_")]
        self.assertEqual(len(visual_ids), 11)
        self.assertFalse(np.any(model.geom_contype[visual_ids] | model.geom_conaffinity[visual_ids]))
        self.assertTrue(np.all(model.geom_type[visual_ids] == mujoco.mjtGeom.mjGEOM_MESH))
        self.assertNotEqual(model.geom_contype[foot.id], 0)
        self.assertEqual(model.geom_rgba[foot.id, 3], 0)
        np.testing.assert_allclose(model.actuator_ctrlrange, [[0, 0.36]] * 4)
        np.testing.assert_allclose(model.actuator_gear[:, 5], [0.006, -0.006, 0.006, -0.006])
        self.assertGreater(sum(model.actuator_ctrlrange[:, 1]), 1.8 * body.mass.item() * 9.81)

    def test_actuators_contacts_and_sensors_match_exported_landmarks(self):
        profile = get_robot_model(TELLO)
        model = mujoco.MjModel.from_xml_path(str(profile.scene_path))
        data = mujoco.MjData(model)
        mujoco.mj_forward(model, data)
        source = json.loads((profile.manifest_path.parent / "measurements.json").read_text(encoding="utf-8"))
        self.assertEqual(source["units"], "mm")
        landmarks = {name: np.asarray(coordinates) * 0.001 for name, coordinates in source["landmark_origins"].items()}

        for corner in ("fl", "fr", "rr", "rl"):
            name = f"rotor_{corner}"
            rotor = model.site(name)
            with self.subTest(corner=corner):
                np.testing.assert_allclose(rotor.pos, landmarks[name], atol=1e-8)
                for prefix in ("motor", "motor_hoop", "motor_mount", "foot", "prop_inertia"):
                    np.testing.assert_allclose(model.geom(f"{prefix}_{corner}").pos[:2], rotor.pos[:2])
                np.testing.assert_allclose(model.geom(f"prop_inertia_{corner}").pos, rotor.pos)
                foot = model.geom(f"foot_{corner}")
                self.assertAlmostEqual(foot.pos[2] - foot.size[1], -0.020)
                actuator = model.actuator(f"thrust_{corner}")
                self.assertEqual(int(actuator.trnid[0]), rotor.id)
                np.testing.assert_allclose(actuator.gear[:3], [0, 0, 1])

        sites = np.array([landmarks[f"rotor_{corner}"][:2] for corner in ("fl", "fr", "rr", "rl")])
        np.testing.assert_allclose(np.ptp(sites, axis=0), [0.0825, 0.0880])
        np.testing.assert_allclose(np.ptp(sites, axis=0) + 0.0762, [0.1587, 0.1642])
        camera = model.camera("tello_forward")
        tof = model.site("tello_tof")
        np.testing.assert_allclose(camera.pos, landmarks["tello_forward"])
        np.testing.assert_allclose(tof.pos, landmarks["tello_tof"])
        np.testing.assert_allclose(-data.cam_xmat[camera.id].reshape(3, 3)[:, 2], [1, 0, 0], atol=1e-8)
        np.testing.assert_allclose(data.site_xmat[tof.id].reshape(3, 3)[:, 2], [0, 0, -1], atol=1e-8)
        self.assertEqual(int(model.sensor("virtual_range_downward").objid[0]), tof.id)

    def test_visual_mesh_scale_and_preview_framing(self):
        with closing(Simulation(robot_model_id=TELLO, preview_only=True)) as sim:
            preview = CoursePreview(sim, [])
            points = preview.robot_preview_vertices
            np.testing.assert_allclose(np.ptp(points, axis=0), [0.137292, 0.143898, 0.041], atol=2e-6)
            with closing(preview.camera) as camera:
                for size in ((1080, 560), (360, 640)):
                    with self.subTest(size=size):
                        camera.resize(sim, size)
                        preview.set_view(robot=True)
                        image = camera.frame(sim)
                        self.assertEqual(image.shape, (size[1], size[0], 3))
                        projection = PreviewProjection(camera.renderer)
                        offsets = points + camera.follow_target - projection.eye
                        depth = offsets @ projection.forward
                        projected = np.column_stack((
                            (offsets @ projection.right) / (depth * projection.scale * projection.aspect),
                            (offsets @ projection.up) / (depth * projection.scale),
                        ))
                        self.assertTrue(np.all(depth > 0))
                        self.assertLess(float(np.max(np.abs(projected))), 0.39)
                        self.assertGreater(float(np.max(np.ptp(projected, axis=0))), 0.58)

    def test_live_tello_default_and_follow_frame_the_mesh_at_both_aspect_ratios(self):
        from simulation.studio_worker import OverviewCamera

        with closing(Simulation(robot_model_id=TELLO, preview_only=True)) as sim, closing(
            OverviewCamera(sim, frame_live_robot=True)
        ) as camera:
            preview = CoursePreview(sim, [])
            points = preview.robot_preview_vertices + preview.robot_preview_center + sim.data.xpos[sim.drone_id]
            with closing(preview.camera):
                for size, follow in (((1080, 560), False), ((360, 640), False),
                                     ((1080, 560), True), ((360, 640), True)):
                    with self.subTest(size=size, follow=follow):
                        camera.view = (0, 0, 0, follow, 0, 0, 0)
                        camera.follow_weight = float(follow)
                        camera.follow_target[:] = sim.data.xpos[sim.drone_id] if follow else camera.target
                        camera.resize(sim, size)
                        camera.frame(sim)
                        projection = PreviewProjection(camera.renderer)
                        offsets = points - projection.eye
                        depth = offsets @ projection.forward
                        projected = np.column_stack((
                            (offsets @ projection.right) / (depth * projection.scale * projection.aspect),
                            (offsets @ projection.up) / (depth * projection.scale),
                        ))
                        self.assertTrue(np.all(depth > 0))
                        self.assertLess(float(np.max(np.abs(projected))), 0.39)
                        self.assertGreater(float(np.max(np.ptp(projected, axis=0))), 0.20 if follow else 0.08)

    def test_camera_and_rangefinder(self):
        scene = load_scene_tree(get_robot_model(TELLO).scene_path)
        world = scene.find("worldbody")
        ET.SubElement(world, "geom", name="camera_target", type="box", pos="1 0.0011 0.7967",
                      size="0.015 0.07 0.07", rgba="1 0 0 1")
        ET.SubElement(world, "geom", name="range_target", type="box", pos="-0.0101 0 0.149",
                      size="0.003 0.003 0.001")
        with closing(Simulation(robot_model_id=TELLO, preview_only=True, downward_range=True,
                                scene_xml=ET.tostring(scene, encoding="unicode"))) as sim:
            self.assertEqual(sim.model.nsensor, 1)
            self.assertEqual(set(sim.robot_bindings.camera_ids), {"forward"})
            self.assertEqual(observe(sim), (None, None))
            with self.assertRaisesRegex(ValueError, "no bound downward camera"):
                sim.frame()
            sim.data.qpos[2] = 0.80
            mujoco.mj_forward(sim.model, sim.data)
            before = sim.frame("forward")
            self.assertEqual(before.shape, (480, 640, 3))
            self.assertGreater(float(before.std()), 5)
            blue, green, red = map(int, before[240, 320])
            self.assertGreater(red, max(blue, green) + 40)
            sim.advance_physics(None)
            self.assertEqual(sim.range_sample.sensor_id, "ryze_tello.range.downward")
            self.assertAlmostEqual(sim.range_sample.distance_m, 0.6351, places=5)
            sim.data.qpos[:3] = [0, 0.04, 0.80]
            mujoco.mj_forward(sim.model, sim.data)
            sim.advance_physics(None)
            self.assertAlmostEqual(sim.range_sample.distance_m, 0.7851, places=5)
            sim.data.qpos[3:7] = [0, 1, 0, 0]
            mujoco.mj_forward(sim.model, sim.data)
            sim.advance_physics(None)
            self.assertFalse(sim.range_sample.valid)

    def test_takeoff_hover_and_landing(self):
        with closing(Simulation(robot_model_id=TELLO, mission=Mission())) as sim:
            mission = sim.mission
            states = [sim.landing_state]
            positions = []
            for _ in range(2400):
                sim.step()
                if sim.landing_state != states[-1]:
                    states.append(sim.landing_state)
                if 4.5 <= sim.data.time <= 6.0:
                    positions.append(sim.data.qpos[:3].copy())
            self.assertEqual(states, ["Taking off", "Hovering", "Descending", "Landed"])
            self.assertGreater(len(positions), 200)
            hover = np.asarray(positions)
            self.assertLess(float(np.max(np.abs(hover[:, 2] - 0.60))), 0.01)
            self.assertLess(float(np.max(np.linalg.norm(hover[:, :2], axis=1))), 0.02)
            self.assertLess(sim.altitude, 0.025)
            self.assertLess(float(np.linalg.norm(sim.data.qvel[:3])), 0.01)
            self.assertFalse(np.any(sim.data.ctrl))
            self.assertTrue(any(sim.model.geom(contact.geom1).name == "ground" and contact.geom2 in sim.leg_ids
                                or sim.model.geom(contact.geom2).name == "ground" and contact.geom1 in sim.leg_ids
                                for contact in sim.data.contact))
            self.assertLess(mission.range_m, 0.008)

    def test_propeller_phase_uses_simulation_steps_and_freezes_at_zero_thrust(self):
        from simulation.studio_worker import advance_tello_propellers, create_tello_review_view, tello_review_frame

        with closing(Simulation(robot_model_id=TELLO, preview_only=True)) as sim:
            view = create_tello_review_view(sim)
            self.assertEqual(len(view.finish.tello_rotors), 4)
            held = tello_review_frame(view, sim)
            steps = [{"rotor_ctrl": [0.09, 0.09, 0.36, 0.36]}]
            phase = advance_tello_propellers(sim.propeller_angles, sim.model, steps)
            self.assertLess(phase[0], 0)
            self.assertGreater(phase[1], 0)
            np.testing.assert_allclose(phase, phase[0] * np.array([1, -1, 2, -2]))
            np.testing.assert_array_equal(phase, advance_tello_propellers(phase, sim.model, []))
            np.testing.assert_array_equal(phase, advance_tello_propellers(
                phase, sim.model, [{"rotor_ctrl": [0, 0, 0, 0]}]))
            sim.propeller_angles = phase
            airborne = tello_review_frame(view, sim)
            self.assertFalse(np.array_equal(held, airborne))
            np.testing.assert_array_equal(airborne, tello_review_frame(view, sim))

            forward = sim.frame(sim.forward_camera_id)
            sim.propeller_thrust = np.full(sim.model.nu, 0.20)
            blurred = tello_review_frame(view, sim)
            self.assertFalse(np.array_equal(airborne, blurred))
            disks = [geom for geom in view.renderer.scene.geoms[:view.renderer.scene.ngeom]
                     if geom.type == mujoco.mjtGeom.mjGEOM_CYLINDER and np.isclose(geom.size[0], .0381)]
            self.assertEqual(len(disks), 4)
            self.assertTrue(all(geom.size[2] <= .001 for geom in disks))
            np.testing.assert_array_equal(forward, sim.frame(sim.forward_camera_id))

    def test_worker_records_forward_only_with_tof(self):
        with TemporaryDirectory() as directory:
            recording = Path(directory) / "flight"
            result = subprocess.run(
                [sys.executable, "-B", str(ROOT / "studio_worker.py"), "--robot-model", TELLO,
                 "--mission", str(ROOT / "missions/tello_validation.py"), "--record", str(recording),
                 "--world-preset", "empty", "--steps", "8"],
                capture_output=True, text=True, timeout=30,
            )
            self.assertEqual(result.returncode, 0, result.stderr)
            frame = json.loads(result.stdout.splitlines()[0])
            self.assertIsNone(frame["onboard"])
            self.assertTrue(frame["forward"])
            self.assertEqual(read_session(recording)["robot_model_id"], TELLO)
            row, = read_rows(recording)
            self.assertIsNone(row["image"])
            self.assertTrue((recording / row["forward_camera"]["image"]).is_file())
            self.assertTrue((recording / row["overview_image"]).is_file())
            tof = row["physics_steps"][-1]["sensor_inputs"]["downward_range"]
            self.assertTrue(tof["valid"])
            self.assertLess(tof["distance_m"], 0.01)

    def test_rejects_unsupported_interfaces_and_mass_override(self):
        with self.assertRaisesRegex(ValueError, "modeled battery"):
            Simulation(robot_model_id=TELLO, total_mass_kg=0.1)
        with self.assertRaisesRegex(ValueError, "does not support controller"):
            Simulation(robot_model_id=TELLO, low_level_control=True)
