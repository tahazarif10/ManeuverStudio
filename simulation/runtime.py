"""One advancement authority per simulation, independent of robot and transport code."""

from contextlib import contextmanager
from threading import Lock
from weakref import ref


class SimulationRuntime:
    def __init__(self, simulation):
        # The session owns this runtime, not the other way around.
        self._sim = ref(simulation)
        self._integrate = simulation.physics.claim_step()
        self._advancing = Lock()

    @contextmanager
    def _exclusive(self):
        # Cover controller and sensor callbacks too. Waiting here could deadlock a nested step.
        if not self._advancing.acquire(blocking=False):
            raise RuntimeError("Simulation advancement already in progress")
        try:
            yield
        finally:
            self._advancing.release()

    def step(self, commands=None):
        """Run one controller tick, including any required pre-step sampling."""
        with self._exclusive():
            robot = self._sim().robot
            if robot.needs_forward:
                self._sim().physics.forward()
            inputs, finish = robot.prepare_step()
            self._live_step(commands, inputs)
            if finish is not None:
                finish()

    def advance_physics(self, commands, *, sensor_inputs=None):
        """Advance with controls already applied, e.g. during idle or a flip."""
        with self._exclusive():
            self._live_step(commands, sensor_inputs)

    def _live_step(self, commands, sensor_inputs):
        sim = self._sim()
        record = sim.robot.record_inputs(commands, sensor_inputs)
        time_s = sim.data.time
        self._integrate()
        sim.robot.after_step(time_s, record)
        if sim.course is not None:
            sim.course.update(sim)

    def replay(self, steps):
        """Apply recorded inputs without running live controller or sensor callbacks."""
        with self._exclusive():
            sim = self._sim()
            for command in steps:
                sim.robot.apply_recorded(command)
                self._integrate()
