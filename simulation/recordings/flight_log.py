"""Store timestamped camera frames and the simulation inputs that produced them."""

from dataclasses import asdict
import json
import xml.etree.ElementTree as ET
from pathlib import Path

import cv2
import mujoco
import numpy as np

from simulation.model.mjcf import load_scene_tree
from simulation.model.component_mounting import ComponentConfiguration
from simulation.model.robot_registry import LEGACY_MODEL_ID
from simulation.model.tello_camera_module import camera_sensor


STATE = mujoco.mjtState.mjSTATE_INTEGRATION


def save_state(sim):
    state = np.empty(mujoco.mj_stateSize(sim.model, STATE))
    mujoco.mj_getState(sim.model, sim.data, state, STATE)
    return state.tolist()


def restore_state(sim, state):
    state = np.asarray(state, dtype=np.float64)
    mujoco.mj_setState(sim.model, sim.data, state, STATE)
    mujoco.mj_forward(sim.model, sim.data)
    mujoco.mj_setState(sim.model, sim.data, state, STATE)


def simulated_mass_properties(sim):
    properties = sim.robot_properties
    return {key: properties[key] for key in ("total_mass_kg", "center_of_mass_body_m",
                                             "principal_inertia_kg_m2", "principal_axes_in_body_quat_wxyz")}


class FlightLog:
    def __init__(self, path, sim, scene, *, native_sil=False):
        self.path = path
        self.count = 0
        self.attempt = 0
        self.previous_state = None
        self.controller_fault_logged = False
        path.mkdir(parents=True, exist_ok=False)
        (path / "frames").mkdir()
        snapshot = path / "scene.xml"
        if sim.scene_xml is None:
            ET.ElementTree(load_scene_tree(scene)).write(snapshot, encoding="utf-8")
        else:
            snapshot.write_text(sim.scene_xml, encoding="utf-8", newline="")
        metadata = {"version": 1, "robot_model_id": sim.robot_model_id,
                    "initial_state": save_state(sim), "scenario": sim.scenario}
        if sim.robot_model_id == "ryze_tello":
            configuration = sim.component_configuration or ComponentConfiguration(sim.robot_model_id)
            metadata["component_configuration"] = configuration.to_data()
            metadata["robot_mass_properties"] = simulated_mass_properties(sim)
            sensors = list(sim.module_sensors)
            camera = camera_sensor(sim.model)
            if camera is not None:
                sensors.append(camera[1])
            if sensors:
                metadata["module_sensors"] = [asdict(sensor) for sensor in sensors]
        if native_sil:
            metadata["controller"] = {"kind": "native_sil", "fault_events_version": 1}
        if sim.course is not None:
            metadata["course"] = sim.course.objects
        (path / "session.json").write_text(json.dumps(metadata), encoding="utf-8")
        self.rows = (path / "telemetry.jsonl").open("x", encoding="utf-8")

    def write_image(self, name, frame):
        relative_image = f"frames/{self.count:06d}{name}.png"
        # imencode keeps Windows paths with non-ASCII characters usable.
        ok, image = cv2.imencode(".png", frame, [cv2.IMWRITE_PNG_COMPRESSION, 1])
        if not ok:
            raise OSError("Could not encode the recorded camera frame")
        (self.path / relative_image).write_bytes(image.tobytes())
        return relative_image

    def record(self, sim, frame, offset, commands, *, forward=None, gate=None, controller_fault=None, overview=None):
        relative_image = self.write_image("", frame) if frame is not None else None
        dx, dy = offset if offset is not None else (None, None)
        if sim.landing_state == "Descending" and self.previous_state != "Descending":
            self.attempt += 1
        self.previous_state = sim.landing_state
        row = {
            "time_s": sim.data.time,
            "image": relative_image,
            "camera_available": sim.camera_available,
            "dx_px": dx,
            "dy_px": dy,
            "altitude_m": sim.altitude,
            "landing_state": sim.landing_state,
            "landing_attempt": self.attempt or None,
            "target_altitude_m": sim.height_target,
            "target_horizontal_velocity_m_s": sim.horizontal_velocity_target.tolist(),
            "physics_steps": commands,
        }
        if controller_fault is not None and not self.controller_fault_logged:
            row["controller_fault"] = controller_fault
            self.controller_fault_logged = True
        if sim.course is not None:
            row["race"] = sim.course.take_sample(sim.data.time)
        if forward is not None:
            row["forward_camera"] = {"image": self.write_image("-forward", forward), "gate": gate}
        if overview is not None:
            row["overview_image"] = self.write_image("-overview", overview)
        self.rows.write(json.dumps(row) + "\n")
        self.rows.flush()
        self.count += 1
        return row

    def close(self):
        self.rows.close()


def read_session(path):
    metadata = json.loads((path / "session.json").read_text(encoding="utf-8"))
    if metadata["version"] != 1:
        raise ValueError("Unsupported recording version")
    metadata.setdefault("robot_model_id", LEGACY_MODEL_ID)
    if not isinstance(metadata["robot_model_id"], str) or not metadata["robot_model_id"].strip():
        raise ValueError("Invalid recorded robot model ID")
    if "component_configuration" in metadata:
        configuration = ComponentConfiguration.from_data(metadata["component_configuration"])
        if configuration.robot_id != metadata["robot_model_id"]:
            raise ValueError("Recorded component configuration belongs to a different robot model")
    return metadata


def read_rows(path):
    with (path / "telemetry.jsonl").open(encoding="utf-8") as rows:
        for line in rows:
            yield json.loads(line)


def read_frame(path, row):
    if row["image"] is None:
        return None
    encoded = (path / "frames" / Path(row["image"]).name).read_bytes()
    image = cv2.imdecode(np.frombuffer(encoded, np.uint8), cv2.IMREAD_COLOR)
    if image is None:
        raise OSError(f"Could not decode {row['image']}")
    return image
