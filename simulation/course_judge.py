"""Score authored gates and contacts from simulation state."""

import math

import mujoco

from simulation.model.course import gate_opening_half_size


class CourseJudge:
    def __init__(self, sim, objects):
        self.objects = objects
        self.gates = []
        for i, item in enumerate(objects, 1):
            if item["kind"] == "gate":
                angle = math.radians(item.get("yaw_deg", 0))
                self.gates.append((i, item, math.cos(angle), math.sin(angle), gate_opening_half_size(item)))
        self.passed = 0
        self.collisions = 0
        self.finish_s = None
        self.started_s = sim.data.time
        self.position = sim.data.qpos[:3].copy()
        self.contact_last_seen = {}
        self.events = []
        self.geometry = {}
        for geom in range(sim.model.ngeom):
            name = mujoco.mj_id2name(sim.model, mujoco.mjtObj.mjOBJ_GEOM, geom)
            if name and name.startswith("course_"):
                self.geometry[geom] = int(name.split("_")[1])

    def score_contacts(self, touching, now):
        # Rearm each object after 50 ms without contact on the simulation clock.
        for index in self.contact_last_seen.keys() - touching:
            if now - self.contact_last_seen[index] >= .05:
                del self.contact_last_seen[index]
        for index in sorted(touching):
            if index not in self.contact_last_seen:
                self.collisions += 1
                self.events.append({"kind": "collision", "object": index, "time_s": now})
            self.contact_last_seen[index] = now

    def update(self, sim):
        current = sim.data.qpos[:3].copy()
        before = self.position
        self.position = current
        now = sim.data.time
        touching = set()
        for contact in sim.data.contact:
            for drone_geom, course_geom in ((contact.geom1, contact.geom2), (contact.geom2, contact.geom1)):
                if (contact.dist <= 0 and course_geom in self.geometry
                        and sim.model.geom_bodyid[drone_geom] == sim.drone_id):
                    touching.add(self.geometry[course_geom])
        self.score_contacts(touching, now)
        if self.passed == len(self.gates):
            return
        index, gate, nx, ny, (half_width, half_height) = self.gates[self.passed]
        previous_side = nx * (before[0] - gate["x"]) + ny * (before[1] - gate["y"])
        current_side = nx * (current[0] - gate["x"]) + ny * (current[1] - gate["y"])
        if previous_side < 0 <= current_side:
            fraction = -previous_side / (current_side - previous_side)
            x, y, z = before + fraction * (current - before)
            lateral = -ny * (x - gate["x"]) + nx * (y - gate["y"])
            if abs(lateral) <= half_width and abs(z - gate["z"]) <= half_height:
                crossed_at = now - (1 - fraction) * sim.model.opt.timestep
                self.passed += 1
                self.events.append({"kind": "gate", "object": index, "time_s": crossed_at})
                if self.passed == len(self.gates):
                    self.finish_s = crossed_at - self.started_s
                    self.events.append({"kind": "finish", "object": index, "time_s": crossed_at})

    def take_sample(self, time_s):
        sample = {"gates_passed": self.passed, "gate_count": len(self.gates),
                  "collisions": self.collisions, "elapsed_s": time_s - self.started_s,
                  "finish_s": self.finish_s, "events": self.events}
        self.events = []
        return sample
