import unittest
from types import SimpleNamespace

import mujoco

from simulation.model.course import build_scene
from main import SCENE, Simulation


class EmptyWorldTests(unittest.TestCase):
    def test_empty_world_snapshot_has_only_ground_at_world_root(self):
        snapshot = build_scene(SCENE, [], world_preset="empty")
        model = mujoco.MjModel.from_xml_string(snapshot)
        world_geoms = [
            model.geom(i).name for i in range(model.ngeom) if model.geom_bodyid[i] == 0
        ]
        self.assertEqual(world_geoms, ["ground"])
        for name in ("overview", "downward", "forward"):
            self.assertGreaterEqual(model.camera(name).id, 0)
        self.assertGreaterEqual(model.nlight, 1)
        self.assertEqual(model.nu, 4)

    def test_missing_pad_and_disarmed_starter(self):
        mission = SimpleNamespace(
            landing_state="Starter", motors_armed=False, advance=lambda dt: None,
        )
        sim = Simulation(scene_xml=build_scene(SCENE, [], world_preset="empty"), mission=mission)
        try:
            self.assertFalse(sim.on_pad())
            commands = []
            sim.step(commands)
            self.assertEqual(commands[0]["rotor_ctrl"], [0] * 4)
            self.assertGreater(sim.data.time, 0)
        finally:
            sim.renderer.close()

    def test_empty_world_accepts_added_objects_and_legacy_has_pad(self):
        course = [{"kind": "obstacle", "x": 2, "y": 0, "z": 0.25}]
        model = mujoco.MjModel.from_xml_string(build_scene(SCENE, course, editable=True, world_preset="empty"))
        self.assertGreaterEqual(model.body("course_1").id, 0)
        self.assertGreaterEqual(mujoco.MjModel.from_xml_path(str(SCENE)).geom("landing_pad").id, 0)
