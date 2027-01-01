"""Test-only catalog entries exercise the same registry, session and MuJoCo backend as flight."""

from contextlib import closing
from dataclasses import replace
import json
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

import mujoco
import numpy as np

from simulation.engine import Simulation, apply_recorded_steps
from simulation.model import robot_registry
from simulation.robots import MODULES
from simulation.robots.joints import Actuator, BodyWrench, JointRobot, PhysicalInputs
from simulation.runtime import SimulationRuntime


class Drive(JointRobot):
    actuators = (Actuator("left", "left_axle", "velocity"), Actuator("right", "right_axle", "velocity"))
    bodies = ("chassis",)


class Arm(JointRobot):
    actuators = (Actuator("shoulder", "base", "position"), Actuator("elbow", "hinge", "effort"))
    bodies = ("forearm",)


DRIVE = """
<mujoco>
  <worldbody>
    <geom type="plane" size="2 2 .1"/>
    <body name="chassis" pos="0 0 .1">
      <freejoint/>
      <geom type="box" size=".16 .1 .03"/>
      <geom type="sphere" size=".025" pos="-.13 0 -.075" friction=".01"/>
      <body name="l" pos="0 .13 0">
        <joint name="left_axle" axis="0 1 0"/>
        <geom type="cylinder" size=".1 .02" euler="90 0 0"/>
      </body>
      <body name="r" pos="0 -.13 0">
        <joint name="right_axle" axis="0 1 0"/>
        <geom type="cylinder" size=".1 .02" euler="90 0 0"/>
      </body>
    </body>
  </worldbody>
  <actuator>
    <velocity name="right" joint="right_axle" kv="2" ctrlrange="-8 8"/>
    <velocity name="left" joint="left_axle" kv="2" ctrlrange="-8 8"/>
  </actuator>
</mujoco>
"""

ARM = """
<mujoco>
  <worldbody>
    <body name="link">
      <joint name="base" axis="0 0 1" damping=".5"/>
      <geom type="capsule" fromto="0 0 0 .3 0 0" size=".03"/>
      <body name="forearm" pos=".3 0 0">
        <joint name="hinge" axis="0 0 1" damping=".3"/>
        <geom type="capsule" fromto="0 0 0 .25 0 0" size=".03"/>
      </body>
    </body>
  </worldbody>
  <actuator>
    <motor name="elbow" joint="hinge" ctrlrange="-1 1"/>
    <position name="shoulder" joint="base" kp="10" ctrlrange="-1 1"/>
  </actuator>
</mujoco>
"""


class RobotModuleTests(unittest.TestCase):
    def setUp(self):
        root = Path(self.enterContext(TemporaryDirectory()))
        (root / "robots").mkdir()
        # The catalog loader also requires the default entry, which is never started here.
        entries = []
        for name, xml in (("quadrotor", "<mujoco/>"), ("drive", DRIVE), ("arm", ARM)):
            (root / f"{name}.xml").write_text(xml)
            (root / f"{name}.json").write_text(json.dumps({"robot_id": name}))
            entries.append(dict(model_id=name, display_name=name, scene=f"{name}.xml",
                                manifest=f"{name}.json", camera_roles=[], sensors=[],
                                controller_interfaces=["joint_control"]))
        (root / "robots/registry.json").write_text(json.dumps({"default_model_id": "quadrotor", "models": entries}))
        with patch.object(robot_registry, "ASSET_ROOT", root):
            catalog = robot_registry._catalog.__wrapped__()
        self.enterContext(patch.object(robot_registry, "_catalog", return_value=catalog))
        self.enterContext(patch.dict(MODULES, drive=Drive, arm=Arm))

    def session(self, name, controller):
        sim = self.enterContext(closing(Simulation(robot_model_id=name, controller_interface="joint_control",
                                                   mission=controller, render=False)))
        self.assertIsInstance(sim.runtime, SimulationRuntime)
        self.assertEqual(sim.model.ncam, 0)
        for field in ("flight_control", "height_target", "landing_state", "takeoff", "altitude"):
            self.assertFalse(hasattr(sim, field))
        for field in ("step", "advance_physics", "runtime", "physics", "claim_step"):
            self.assertFalse(hasattr(sim.robot, field))
            self.assertFalse(hasattr(sim.robot.state, field))
        return sim

    def test_only_runtime_integrates_module_inputs(self):
        for name, channels in (("drive", {"left": 1., "right": 1.}),
                               ("arm", {"shoulder": .2, "elbow": .1})):
            with self.subTest(name=name):
                sim = self.session(name, lambda *_: PhysicalInputs(channels))
                with patch.object(mujoco, "mj_step", wraps=mujoco.mj_step) as integrate:
                    inputs, finish = sim.robot.prepare_step()
                    self.assertIsNone(finish)
                    commands = []
                    sim.robot.record_inputs(commands, inputs)
                    sim.robot.apply_recorded(commands[0])
                    integrate.assert_not_called()
                    self.assertEqual(sim.data.time, 0)
                    sim.step()
                    integrate.assert_called_once_with(sim.model, sim.data)

    def test_wheel_velocity_and_free_base(self):
        sim = self.session("drive", lambda t, joints: PhysicalInputs({"left": 3., "right": 4.}))
        with self.assertRaises(RuntimeError):
            sim.physics.step()
        for _ in range(200):
            sim.step()
        self.assertAlmostEqual(sim.data.time, 200 * sim.model.opt.timestep)
        np.testing.assert_array_equal(sim.data.ctrl, [4, 3])
        self.assertGreater(sim.robot.joint_state["left_axle"].position, 0)
        self.assertGreater(sim.robot.joint_state["right_axle"].velocity, 0)
        self.assertGreater(sim.data.qpos[0], .01)

    def test_arm_position_effort_and_body_wrench_replay(self):
        def control(t, joints):
            self.assertEqual(set(joints), {"base", "hinge"})
            return PhysicalInputs({"shoulder": .5, "elbow": .12},
                                  {"forearm": BodyWrench((1., 2., 0.), (0., 0., .1))} if t == 0 else {})

        sim = self.session("arm", control)
        commands = []
        sim.step(commands)
        index = sim.model.body("forearm").id
        np.testing.assert_array_equal(sim.data.xfrc_applied[index], [1, 2, 0, 0, 0, .1])
        np.testing.assert_array_equal(sim.data.ctrl, [.12, .5])
        for _ in range(100):
            sim.step(commands)
        np.testing.assert_array_equal(sim.data.xfrc_applied[index], np.zeros(6))
        self.assertGreater(sim.robot.joint_state["base"].position, 0)
        self.assertNotEqual(sim.robot.joint_state["hinge"].velocity, 0)
        replay = self.session("arm", lambda *_: self.fail("Replay invoked a controller"))
        apply_recorded_steps(replay, {"physics_steps": commands})
        np.testing.assert_array_equal(replay.physics.save_state(), sim.physics.save_state())

    def test_reject_bad_inputs_before_mutation(self):
        good = {"left": 1., "right": 2.}
        for inputs in (PhysicalInputs({"left": 1.}), PhysicalInputs(dict(good, right=9.)),
                       PhysicalInputs(dict(good, left=float("nan"))), PhysicalInputs(dict(good, other=0.)),
                       PhysicalInputs(good, {"unknown": BodyWrench((0, 0, 0), (0, 0, 0))}),
                       PhysicalInputs(good, {"chassis": BodyWrench((0, 0, 0), (0, 0, float("inf")))})):
            sim = self.session("drive", lambda *_: inputs)
            before = sim.physics.save_state()
            with self.assertRaises(ValueError):
                sim.step()
            self.assertEqual(before, sim.physics.save_state())

    def test_registry_and_binding_rejections(self):
        with self.assertRaisesRegex(ValueError, "controller interface"):
            Simulation(robot_model_id="drive", controller_interface="native_sil1", render=False)
        for change in (dict(mode="effort"), dict(joint="right_axle")):
            invalid = (replace(Drive.actuators[0], **change), Drive.actuators[1])
            with patch.object(Drive, "actuators", invalid), self.assertRaises(ValueError):
                self.session("drive", lambda *_: None)
