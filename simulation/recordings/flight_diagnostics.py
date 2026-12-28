"""Deterministic diagnostics over recorded telemetry and scene declarations."""

import argparse
import json
from pathlib import Path
import sys
import xml.etree.ElementTree as ET


SATURATION_SECONDS = 0.5
LIMIT_TOLERANCE = 1e-6
STALE_PERIODS = 2


def _number(value):
    return type(value) in (int, float) and -sys.float_info.max <= value <= sys.float_info.max


def _object(value):
    return value if isinstance(value, dict) else {}


def _list(value):
    return value if isinstance(value, list) else []


def _finding(rule, severity, classification, start, end, evidence, explanation, *, possible_causes=()):
    return {
        "rule_id": rule, "severity": severity, "classification": classification,
        "start_s": start if _number(start) else None,
        "end_s": end if _number(end) else None,
        "evidence": evidence, "explanation": explanation,
        "possible_causes": list(possible_causes),
    }


def _runs(points, *, max_gap=None):
    """Group consecutive flagged sample times and their evidence."""
    run = []
    for time, evidence in points:
        if run and (evidence is None or not _number(time) or time <= run[-1][0]
                    or max_gap is not None and time - run[-1][0] > max_gap):
            yield run
            run = []
        if _number(time) and evidence is not None:
            run.append((time, evidence))
    if run:
        yield run


def _sensor_findings(rows, steps, session):
    outage = _object(_object(session.get("scenario")).get("camera_dropout"))
    start, end = outage.get("start_s"), outage.get("end_s")
    if not any(type(row.get("camera_available")) is bool for row in rows):
        yield _finding("sensor.camera.coverage", "info", "insufficient_evidence", None, None, {},
                       "Camera availability is absent. Record camera status to evaluate dropouts.")
    for run in _runs((row.get("time_s"), True if row.get("camera_available") is False else None)
                     for row in rows):
        first, last = run[0][0], run[-1][0]
        scheduled = sum(
            _number(start) and _number(end) and start - 1e-9 <= time < end - 1e-9 for time, _ in run
        )
        expected = scheduled == len(run)
        yield _finding("sensor.camera.dropout", "info" if expected else "warning", "observed_symptom",
                       first, last, {"unavailable_samples": len(run), "scheduled_samples": scheduled},
                       "Compare the unavailable samples with the configured dropout and controller recovery.")

    missing = []
    for slot in ("imu", "downward_range"):
        samples = [(step.get("time_s"), _object(_object(step.get("sensor_inputs")).get(slot)))
                   for step in steps]
        if not any(sample for _, sample in samples):
            missing.append(slot)
            continue
        for run in _runs((time, True if sample.get("valid") is False else None) for time, sample in samples):
            yield _finding("sensor.sample.invalid", "warning", "observed_symptom", run[0][0], run[-1][0],
                           {"sensor": slot, "invalid_ticks": len(run)},
                           "Inspect sensor mounting, visibility, and the controller's invalid-sample handling.")

        def stale_age(time, sample):
            timestamp, rate = sample.get("time_s"), sample.get("sample_rate_hz")
            if (sample.get("valid") is not True or not all(map(_number, (time, timestamp, rate))) or rate <= 0):
                return None
            age = time - timestamp
            return age if _number(age) and age > STALE_PERIODS / rate + 1e-9 else None

        missing_timing = sum(sample.get("valid") is True and (
            not _number(sample.get("time_s")) or not _number(sample.get("sample_rate_hz"))
            or sample["sample_rate_hz"] <= 0
        ) for _, sample in samples)
        if missing_timing:
            yield _finding("sensor.stale.coverage", "info", "insufficient_evidence", None, None,
                           {"sensor": slot, "samples_without_timing": missing_timing},
                           "Record the sample timestamp and rate to determine whether updates are stale.")
        for run in _runs((time, stale_age(time, sample)) for time, sample in samples):
            yield _finding("sensor.sample.stale", "warning", "observed_symptom", run[0][0], run[-1][0],
                           {"sensor": slot, "stale_ticks": len(run), "max_age_s": round(max(age for _, age in run), 9),
                            "threshold_periods": STALE_PERIODS},
                           "Compare measurement timestamps with the configured rate and controller tick cadence.")
    if missing:
        yield _finding("sensor.samples.coverage", "info", "insufficient_evidence", None, None,
                       {"unrecorded_sensors": missing},
                       "No samples were recorded for these sensors. They may have been disabled.")


def _native_findings(rows, session):
    actions = {
        "crash": "Inspect the native executable and its exit code before running it again.",
        "timeout": "Check controller runtime, I/O flushing, and the configured exchange deadline.",
        "protocol": "Verify the protocol version, response sequence, framing, and four finite motor values.",
        "exit": "Check why the native process exited before the flight ended.",
        "transport": "Check why the stdio connection closed. The recording does not establish an exit cause.",
    }
    for row in rows:
        event = _object(row.get("controller_fault"))
        kind = event.get("kind")
        if not isinstance(kind, str) or kind not in actions:
            continue
        evidence = {key: event[key] for key in ("sequence", "exit_code", "timeout_s")
                    if _number(event.get(key))}
        if isinstance(event.get("detail"), str):
            evidence["detail"] = event["detail"]
        time = event.get("time_s")
        yield _finding(f"controller.native.{kind}", "error", "confirmed_fault", time, time,
                       evidence, actions[kind])
    controller = _object(session.get("controller"))
    if not any(row.get("controller_fault") for row in rows) and controller.get("fault_events_version") != 1:
        yield _finding("controller.native.coverage", "info", "insufficient_evidence", None, None, {},
                       "Native failure events are absent. This can be a legacy recording or a non-native flight.")


def _scene_limits(path):
    """Read explicit motor limits from MJCF without loading a model or a controller."""
    try:
        root = ET.parse(path).getroot()
        option = root.find("option")
        dt = float(option.get("timestep", "nan")) if option is not None else None
        actuators = root.find("actuator")
        if not _number(dt) or dt <= 0 or actuators is None or not len(actuators) or root.find(".//include") is not None:
            return None
        compiler = root.find("compiler")
        limits = []
        for actuator in actuators:
            mode = actuator.get("ctrllimited", "auto")
            if (actuator.tag != "motor" or mode not in {"true", "auto"}
                    or mode == "auto" and compiler is not None and compiler.get("autolimits") == "false"):
                return None
            low, high = map(float, actuator.get("ctrlrange", "").split())
            if not _number(low) or not _number(high) or low >= high:
                return None
            limits.append((low, high))
        return dt, limits
    except (OSError, ValueError, ET.ParseError):
        return None


def _actuator_findings(steps, scene):
    if scene is None or not any(len(_list(step.get("rotor_ctrl"))) == len(scene[1]) for step in steps):
        yield _finding("actuator.limits.coverage", "info", "insufficient_evidence", None, None, {},
                       "Explicit motor limits, physics cadence, or recorded rotor commands are missing.")
        return
    dt, limits = scene
    for index, (low, high) in enumerate(limits):
        for label, limit in (("lower", low), ("upper", high)):
            def at_limit(step):
                commands = _list(step.get("rotor_ctrl"))
                if len(commands) != len(limits) or not all(map(_number, commands)) or not any(commands):
                    return None
                value = commands[index]
                return value if abs(value - limit) <= LIMIT_TOLERANCE else None

            for run in _runs(((step.get("time_s"), at_limit(step)) for step in steps), max_gap=1.01 * dt):
                duration = run[-1][0] - run[0][0] + dt
                if duration + 1e-9 < SATURATION_SECONDS:
                    continue
                yield _finding("actuator.sustained_saturation", "warning", "observed_symptom",
                               run[0][0], run[-1][0] + dt,
                               {"rotor_index": index, "bound": label, "control_limit": limit,
                                "duration_s": round(duration, 9), "command_ticks": len(run)},
                               "Review the command history and available actuator authority before changing tuning.",
                               possible_causes=("High control demand or limited actuator headroom",))


def _outcome_findings(rows, *, tello=False):
    race_rows = [(row.get("time_s"), _object(row.get("race"))) for row in rows if isinstance(row.get("race"), dict)]
    collision_events = 0
    finish_time = None
    for _, race in race_rows:
        for raw in _list(race.get("events")):
            event = _object(raw)
            time, index = event.get("time_s"), event.get("object")
            evidence = {"course_object": index} if type(index) is int else {}
            if event.get("kind") == "collision":
                collision_events += 1
                yield _finding("course.physical_collision", "warning", "observed_symptom", time, time, evidence,
                               "Inspect the course contact in replay near the recorded time.")
            elif event.get("kind") == "gate":
                yield _finding("course.gate_crossed", "info", "recorded_outcome", time, time, evidence,
                               "Use the crossing timestamp to review gate timing and approach.")
            elif event.get("kind") == "finish" and _number(time):
                finish_time = time
    if race_rows:
        time, race = race_rows[-1]
        count = race.get("collisions")
        if type(count) is int and count > collision_events:
            yield _finding("course.collision_count_only", "warning", "observed_symptom", None, time,
                           {"recorded_collisions": count, "events_with_details": collision_events},
                           "The counter confirms course contacts. Replay can help locate contacts with missing event times.")
        passed, total, finish = (race.get(key) for key in ("gates_passed", "gate_count", "finish_s"))
        if type(passed) is int and type(total) is int and total > 0:
            complete = _number(finish) or finish_time is not None
            evidence = {"gates_passed": passed, "gate_count": total}
            if _number(finish):
                evidence["finish_elapsed_s"] = finish
            yield _finding("course.finished" if complete else "course.finish_unrecorded", "info",
                           "recorded_outcome" if complete else "insufficient_evidence",
                           finish_time if complete else None, finish_time if finish_time is not None else time,
                           evidence, "Review the finish time and gate events." if complete else
                           "The recording ended without a recorded finish. Check the last crossed gate and run duration.")
    else:
        yield _finding("course.collision.coverage", "info", "insufficient_evidence", None, None, {},
                       "Course contact telemetry is absent. The recording cannot establish other kinds of contact.")

    outcome_rows = rows
    if tello:
        # The Tello starts on the ground and reports Landed before the first
        # takeoff. Require recorded flight or descent before using that state
        # as evidence of touchdown.
        first_airborne = next((index for index, row in enumerate(rows)
                               if row.get("landing_state") in ("Hovering", "Descending")), len(rows))
        outcome_rows = rows[first_airborne:]
    landed = next((row for row in outcome_rows if row.get("landing_state") == "Landed"), None)
    if landed is not None:
        time = landed.get("time_s")
        evidence = {key: landed[key] for key in ("landing_attempt", "altitude_m") if _number(landed.get(key))}
        yield _finding("mission.landed", "info", "recorded_outcome", time, time, evidence,
                       "Review the recorded touchdown and approach leading to this attempt.")
    elif any(row.get("landing_state") in ("Descending", "Holding", "Aligning") for row in outcome_rows):
        last = next(row for row in reversed(rows) if isinstance(row.get("landing_state"), str))
        yield _finding("mission.touchdown_unrecorded", "info", "insufficient_evidence", None, last.get("time_s"),
                       {"last_state": last["landing_state"]},
                       "No touchdown was recorded. Review the final approach and the recording duration.")


def diagnose(directory):
    directory = Path(directory)
    rows = []
    unreadable = []
    bad_lines = 0
    try:
        session = _object(json.loads((directory / "session.json").read_text(encoding="utf-8")))
    except (OSError, ValueError):
        unreadable.append("session.json")
        session = {}
    try:
        with (directory / "telemetry.jsonl").open(encoding="utf-8") as stream:
            for line in stream:
                try:
                    row = json.loads(line)
                    if not isinstance(row, dict) or not _number(row.get("time_s")):
                        raise ValueError("missing telemetry timestamp")
                except ValueError:
                    bad_lines += 1
                    row = {}
                rows.append(row)
    except (OSError, UnicodeError):
        unreadable.append("telemetry.jsonl")
    steps = [_object(step) for row in rows for step in _list(row.get("physics_steps"))]
    findings = [
        *_sensor_findings(rows, steps, session),
        *_native_findings(rows, session),
        *_actuator_findings(steps, _scene_limits(directory / "scene.xml")),
        *_outcome_findings(rows, tello=session.get("robot_model_id") == "ryze_tello"),
    ]
    if unreadable or bad_lines or not rows:
        findings.append(_finding("recording.coverage", "warning", "insufficient_evidence", None, None,
                                 {"unreadable_files": unreadable, "invalid_rows": bad_lines,
                                  "readable_rows": len(rows) - bad_lines},
                                 "Check for incomplete recording files. Rules use only the available evidence."))
    findings.sort(key=lambda item: (item["start_s"] is None, item["start_s"] or 0, item["rule_id"]))
    return {"schema_version": 1, "findings": findings}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("recording", type=Path)
    args = parser.parse_args()
    print(json.dumps(diagnose(args.recording), indent=2, sort_keys=True, allow_nan=False))
