"""Opt-in EDU floor pads and a geometric model of their downward sensor."""

from dataclasses import dataclass
import json
import math
import random
import re
import xml.etree.ElementTree as ET

import mujoco
import numpy as np


@dataclass(frozen=True)
class Pad:
    id: int
    position: np.ndarray
    yaw: float

    @property
    def axes(self):
        c, s = math.cos(self.yaw), math.sin(self.yaw)
        return np.array([[c, -s, 0], [s, c, 0], [0, 0, 1]])

    def world(self, point):
        return self.position + self.axes @ (np.array(point) / 100)


def load_pads(path):
    rows = json.loads(path.read_text(encoding="utf-8"))
    if not isinstance(rows, list) or not 1 <= len(rows) <= 8:
        raise ValueError("Provide one to eight EDU pad objects.")
    pads = {}
    for row in rows:
        if not isinstance(row, dict) or set(row) != {"id", "x", "y", "z", "yaw_deg"}:
            raise ValueError("EDU pad fields are id, x, y, z and yaw_deg.")
        mid = row["id"]
        if type(mid) is not int or mid not in range(1, 9) or mid in pads:
            raise ValueError("EDU pad IDs must be unique integers from 1 to 8.")
        values = [row[key] for key in ("x", "y", "z", "yaw_deg")]
        if not all(type(value) in (float, int) and math.isfinite(value) for value in values):
            raise ValueError("EDU pad position and yaw must be finite.")
        if max(map(abs, values[:2])) >= 8 or not 0 <= values[2] <= 5.4:
            raise ValueError("EDU pad is outside the simulated workspace.")
        pads[mid] = Pad(mid, np.array(values[:3], dtype=float), math.radians(values[3] % 360))
    return pads


def add_pad_geometry(scene_xml, pads):
    root = ET.fromstring(scene_xml)
    world = root.find("worldbody")
    for pad in pads.values():
        name = f"edu_pad_{pad.id}"
        origin = " ".join(map(str, pad.position))
        canvas = ET.SubElement(world, "body", name=name, pos=origin,
                               quat=f"{math.cos(pad.yaw / 2)} 0 0 {math.sin(pad.yaw / 2)}")
        # Non-contact, marked tile. Detection is by the virtual pad sensor,
        # independently of the appearance of a real Ryze printed pad.
        ET.SubElement(canvas, "geom", name=name, type="box", pos="0 0 .002",
                      size=".0875 .0875 .002", rgba=".11 .17 .19 1", contype="0", conaffinity="0")
        ET.SubElement(canvas, "geom", type="box", pos=".043 0 .005",
                      size=".022 .011 .001", rgba=".4 1 .75 1", contype="0", conaffinity="0")
        for bit in range(4):
            if pad.id & (1 << bit):
                ET.SubElement(canvas, "geom", type="box", pos=f"-.037 {-.048 + .032 * bit} .005",
                              size=".009 .009 .001", rgba=".95 .95 .95 1", contype="0", conaffinity="0")
    return ET.tostring(root, encoding="unicode")


class MissionPads:
    def __init__(self, flight, pads):
        self.flight = flight
        self.pads = pads
        self.enabled = False
        self.jump = None
        self.observations = []
        self.next_sample = 0.0

    def visible(self):
        if not self.enabled:
            return []
        flight = self.flight
        if flight.time + 1e-9 < self.next_sample:
            return self.observations
        self.next_sample = flight.time + .05
        self.observations = self.measure()
        return self.observations

    def measure(self):
        flight = self.flight
        sim = flight.sim
        if flight.rotation[2, 2] < .85:
            return []
        observations = []
        groups = np.ones(6, dtype=np.uint8)
        geom = np.empty(1, dtype=np.int32)
        for pad in self.pads.values():
            relative = pad.axes.T @ (flight.position - pad.position)
            height = relative[2]
            if not .30 <= height <= 1.20:
                continue
            half_width = .20 + (height - .30) / 3
            downward = flight.rotation.T @ (pad.position - flight.position)
            if max(abs(downward[:2])) > half_width or downward[2] >= 0:
                continue
            ray = pad.position - flight.position
            distance = np.linalg.norm(ray)
            hit = mujoco.mj_ray(sim.model, sim.data, flight.position, ray / distance, groups,
                                True, sim.drone_id, geom)
            if 0 <= hit < distance - .012:
                continue
            observations.append((distance, pad, relative))
        return sorted(observations, key=lambda observation: (observation[0], observation[1].id))

    def fields(self):
        if not self.enabled:
            return {}
        visible = self.visible()
        if not visible:
            return {"mid": -1, "x": -100, "y": -100, "z": -100, "mpry": "0,0,0"}
        _, pad, relative = visible[0]
        rotation = pad.axes.T @ self.flight.rotation
        angles = (math.asin(float(np.clip(-rotation[2, 0], -1, 1))),
                  math.atan2(rotation[2, 1], rotation[2, 2]),
                  math.atan2(rotation[1, 0], rotation[0, 0]))
        return {"mid": pad.id, **dict(zip("xyz", (round(value * 100) for value in relative))),
                "mpry": ",".join(str(round(math.degrees(angle))) for angle in angles)}

    def select(self, token):
        visible = self.visible()
        if visible and token == "m-1":
            return random.choice(visible)[1]
        if visible and token == "m-2":
            return visible[0][1]
        return next((pad for _, pad, _ in visible if token == f"m{pad.id}"), None)

    def handle(self, name, args):
        if name in ("mon", "moff"):
            if args:
                return "error unexpected argument"
            self.enabled = name == "mon"
            self.observations = []
            self.next_sample = 0.0
            return "ok"
        if name == "mdirection":
            if not self.enabled:
                return "error mission pad detection is disabled"
            if args == ["0"]:
                return "ok"
            if args in (["1"], ["2"]):
                return "error forward mission pad detection unavailable"
            return "error invalid mission pad direction"

        coordinates = 6 if name == "curve" else 3
        count = coordinates + (4 if name == "jump" else 2)
        if len(args) != count:
            return "error invalid mission pad route"
        numeric = args[:coordinates + (2 if name == "jump" else 1)]
        selectors = args[len(numeric):]
        if (any(not re.fullmatch(r"[+-]?[0-9]{1,3}", text) for text in numeric)
                or any(not re.fullmatch(r"m([1-8]|-[12])", text) for text in selectors)):
            return "error invalid mission pad route"
        values = list(map(int, numeric))
        speed = values[coordinates]
        points = [values[i:i + 3] for i in range(0, coordinates, 3)]
        if (not 10 <= speed <= (60 if name == "curve" else 100)
                or any(not 20 <= max(map(abs, point)) <= 500 for point in points)
                or (name == "jump" and not -360 <= values[-1] <= 360)):
            return "error mission pad route out of range"
        pad = self.select(selectors[0])
        if pad is None:
            return "error mission pad not detected"
        reply = self.flight.begin_world_route([pad.world(point) for point in points], speed)
        if reply is None and name == "jump":
            self.jump = selectors[1], points[0][2], speed, values[-1]
        return reply

    def complete(self, reply):
        if self.jump is None:
            return reply
        selector, height, speed, yaw = self.jump
        self.jump = None
        if reply != "ok":
            return reply
        pad = self.select(selector)
        if pad is None:
            return "error destination mission pad not detected"
        flight = self.flight
        target = pad.world((0, 0, height))
        heading = flight.yaw + math.remainder(pad.yaw + math.radians(yaw) - flight.yaw, math.tau)
        if np.linalg.norm(flight.position - target) < .02:
            flight.hold_current_pose()
            flight.start("Turning", flight.travel_speed, 8)
        else:
            error = flight.begin_world_route([target], speed)
            if error is not None:
                return error
            flight.deadline += 5
        flight.goal_yaw = heading
        return None
