"""MuJoCo operations for a single simulation. Callers decide when to advance time."""

from dataclasses import dataclass

import mujoco
import numpy as np


INTEGRATION_STATE = mujoco.mjtState.mjSTATE_INTEGRATION


@dataclass(frozen=True)
class PhysicsState:
    """Live bindings and queries for robot modules, with no integration operation."""
    model: mujoco.MjModel
    data: mujoco.MjData

    def geom_id(self, name):
        return mujoco.mj_name2id(self.model, mujoco.mjtObj.mjOBJ_GEOM, name)

    def touching(self, geom_id, other_ids):
        return any(
            contact.dist <= 0 and (
                (contact.geom1 == geom_id and contact.geom2 in other_ids)
                or (contact.geom2 == geom_id and contact.geom1 in other_ids)
            )
            for contact in self.data.contact
        )


class MujocoPhysics:
    def __init__(self, scene, scene_xml=None):
        self.model = (mujoco.MjModel.from_xml_path(str(scene)) if scene_xml is None
                      else mujoco.MjModel.from_xml_string(scene_xml))
        self.data = mujoco.MjData(self.model)
        self.state = PhysicsState(self.model, self.data)
        self._step_claimed = False
        self.forward()

    def reset(self):
        """Reset only physical state, retaining the model and all live data views."""
        mujoco.mj_resetData(self.model, self.data)
        self.forward()

    def forward(self):
        mujoco.mj_forward(self.model, self.data)

    def claim_step(self):
        """Hand the integration operation to exactly one session runtime."""
        if self._step_claimed:
            raise RuntimeError("Physics advancement already claimed")
        self._step_claimed = True
        return self._integrate

    def step(self):
        """Standalone backends may step directly until attached to a session."""
        if self._step_claimed:
            raise RuntimeError("Advance this simulation through its runtime")
        self._integrate()

    def _integrate(self):
        mujoco.mj_step(self.model, self.data)

    def geom_id(self, name):
        return self.state.geom_id(name)

    def touching(self, geom_id, other_ids):
        return self.state.touching(geom_id, other_ids)

    def save_state(self):
        state = np.empty(mujoco.mj_stateSize(self.model, INTEGRATION_STATE))
        mujoco.mj_getState(self.model, self.data, state, INTEGRATION_STATE)
        return state.tolist()

    def restore_state(self, state):
        state = np.asarray(state, dtype=np.float64)
        mujoco.mj_setState(self.model, self.data, state, INTEGRATION_STATE)
        # Refresh derived quantities, then restore integration inputs changed by forward.
        self.forward()
        mujoco.mj_setState(self.model, self.data, state, INTEGRATION_STATE)
