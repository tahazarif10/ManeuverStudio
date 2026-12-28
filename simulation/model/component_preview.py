"""Robot workspace catalog and preview locations for the standard Tello."""

from dataclasses import replace
import xml.etree.ElementTree as ET

from simulation.model.component_mounting import plan_component_configuration
from simulation.model.sensor_mounting import CAMERA_ID, PROFILES
from simulation.model.tello_camera_module import CAMERA_PREFIX, FX, FY, HEIGHT, WIDTH
from simulation.model.tello_mount_preview import experimental_anchors, module_visual
from simulation.model.tello_tof_module import RANGE_MAX_M, RANGE_MIN_M


def tello_component_preview(sim, base_scene, configuration):
    robot = sim.robot_model
    model, data = sim.model, sim.data
    slots = sim.robot_definition.mounting_slots
    profiles = (*robot.stock_components, *robot.accessory_components)
    catalog = []
    anchors = {}

    def add_anchor(key, kind, name):
        binding = getattr(model, kind)(name)
        anchors[key] = getattr(data, f"{kind}_xpos")[binding.id].tolist()

    # These are points on the compiled preview only. They are never used
    # as calibrated attachment transforms.
    add_anchor("ryze-tello-forward-camera", "cam", "tello_forward")
    add_anchor("ryze-tello-downward-tof", "site", "tello_tof")
    installed = dict(configuration.installations)
    for mount in configuration.experimental_attachments:
        if mount.module_id == CAMERA_ID:
            add_anchor(mount.slot_id, "cam", CAMERA_PREFIX + mount.sensor_id)
        else:
            add_anchor(mount.slot_id, "site", "module_optics." + mount.sensor_id)
    for slot in slots:
        if slot.slot_id.startswith("propeller-") and slot.component_type == "propeller":
            add_anchor(slot.slot_id, "site", "rotor_" + slot.slot_id.rsplit("-", 1)[1])
        if slot.stock_geom == "stock_battery":
            selected = ("component_" + slot.slot_id
                        if slot.slot_id in installed else slot.stock_geom)
            add_anchor(slot.slot_id, "geom", selected)
            if selected == slot.stock_geom:
                anchors["ryze-tello-flight-battery"] = anchors[slot.slot_id]

    def specification(value):
        if value is None:
            return "Unknown"
        if isinstance(value, bool):
            return "Yes" if value else "No"
        return str(value)

    for profile in profiles:
        fit = profile.compatibility_for(robot.model_id)
        sdk = profile.sdk_access
        access = ([] if sdk is None else [
            *(("Video", "Forward" if role == "forward" else role) for role in sdk.video_roles),
            *([("Commands", ", ".join(sdk.commands))] if sdk.commands else []),
            *([("State fields", ", ".join(sdk.state_fields))] if sdk.state_fields else []),
            ("SDK access", sdk.reason),
        ])
        mount = fit.mounting
        catalog.append({
            "id": profile.component_id, "name": profile.model, "category": profile.category,
            "status": fit.status, "reason": fit.reason, "type": profile.component_type,
            "details": [
                ("Manufacturer", profile.manufacturer),
                ("Mass", "Unknown" if profile.mass_kg is None else
                 f"{profile.mass_kg * 1000:g}" + (f" ± {profile.mass_tolerance_kg * 1000:g}"
                                                  if profile.mass_tolerance_kg is not None else "") + " g"),
                ("Dimensions", "Unknown" if profile.dimensions_lwh_m is None else
                 " × ".join(f"{n * 1000:g}" for n in profile.dimensions_lwh_m) + " mm"),
                *((name, specification(value)) for name, value in (*profile.electrical, *profile.specifications)),
                *([("Mounting", dict(mount.interfaces).get("mechanical") or "Unknown")] if mount else []),
                *access,
            ]
        })

    clean = ET.fromstring(base_scene)
    choices = []
    for slot in slots:
        candidates = []
        current = installed.get(slot.slot_id)
        for part in robot.accessory_components:
            if part.component_type != slot.component_type:
                continue
            category = "replacement" if slot.stock_geom is not None else "add_on"
            if part.category != category:
                continue
            trial = replace(configuration, installations=(*configuration.installations, (slot.slot_id, part.component_id)))
            try:
                plan_component_configuration(clean, sim.robot_definition, robot.accessory_components, trial)
            except ValueError as error:
                reason = str(error).removeprefix(slot.slot_id + ": ")
            else:
                reason = None
            candidates.append({"id": part.component_id, "name": part.model, "reason": reason})
        stock_profile = next((part.component_id for part in profiles
                              if slot.stock_geom is not None and part.component_type == slot.component_type), None)
        choices.append({"id": slot.slot_id, "occupied": slot.stock_geom is not None, "installed": current,
                        "stock_profile": stock_profile,
                        "calibrated": slot.position_m is not None and slot.orientation_wxyz is not None,
                        "candidates": candidates})
    properties = sim.robot_properties
    return {"catalog": catalog, "slots": choices, "anchors": anchors, "modules": local_module_catalog(),
            "experimental_anchors": experimental_anchors(sim),
            "shell_center_m": model.geom("airframe").pos.tolist(),
            "shell_half_m": model.geom("airframe").size.tolist(),
            "body_origin": data.xpos[sim.drone_id].tolist(),
            "body_axes": data.xmat[sim.drone_id].reshape(3, 3).tolist(),
            "configuration": configuration.to_data(),
            "mass_kg": properties["total_mass_kg"],
            "center_m": properties["center_of_mass_body_m"],
            "inertia": properties["principal_inertia_kg_m2"]}


def local_module_catalog():
    """Local component cards for the preview worker and the offline Hub asset."""
    modules = []
    for module_id, profile in PROFILES.items():
        camera = module_id == CAMERA_ID
        manufacturer = "Raspberry Pi" if camera else "Pololu"
        modules.append({
            "id": module_id,
            "name": "Camera Module 3 Standard" if camera else "VL53L1X Distance Sensor Carrier #3415",
            "manufacturer": manufacturer,
            "type": "rgb" if camera else "tof",
            "depth_m": profile.dimensions_m[2],
            "rates_hz": profile.rates_hz,
            "view_slope": [WIDTH / (2 * FX), HEIGHT / (2 * FY)] if camera else None,
            "details": [
                ("Manufacturer", manufacturer),
                ("Mass", f"{profile.mass_kg * 1000:g} g"),
                ("Dimensions", " × ".join(f"{n * 1000:g}" for n in profile.dimensions_m) + " mm"),
                ("Measurement", f"{WIDTH} × {HEIGHT} RGB" if camera else f"{RANGE_MIN_M:g}–{RANGE_MAX_M:g} m distance"),
                ("Sampling", ", ".join(map(str, profile.rates_hz)) + " Hz"),
                ("Data access", "Maneuver simulator Python API"),
            ],
            "visual": [{"shape": shape, "center_m": center, "half_size_m": size, "color": color}
                       for _, shape, center, size, color in module_visual(profile)],
        })
    return modules


if __name__ == "__main__":
    import json
    print(json.dumps(local_module_catalog(), ensure_ascii=True))
