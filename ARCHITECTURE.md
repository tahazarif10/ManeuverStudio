# Maneuver Studio architecture

This document describes the implemented `v0.2-dev` architecture and the approved next steps. Maneuver Studio is a Windows WPF application with a MuJoCo simulation worker and a separate managed CPython 3.13 environment for user code. The current execution path runs one robot and one controller per simulation.

## Implemented ownership

```mermaid
flowchart LR
    UI["WPF desktop"] -->|launch options and control messages| Worker["Python worker"]
    UI <-->|status messages and shared frame buffers| Worker
    Robot["Robot registry and model"] --> Scene["Scene composition"]
    World["World and scenario"] --> Scene
    Scene --> Sim["MuJoCo simulation"]
    Worker --> Sim
    Sim <-->|observations and commands| Adapter["Mission, SIL, or Tello SDK"]
    Adapter <--> Controller["Controller process"]
    Sim --> Log["Recording and telemetry"]
```

| Boundary | Ownership and current constraints |
| --- | --- |
| Robot | [Registry](simulation/model/robot_registry.py) and [definition](simulation/model/robot_definition.py) resolve model IDs, capabilities, roots, camera roles, rotor sites, landing geometry and mounting slots. Bindings validate named assets against MuJoCo. Robot definitions own physical properties and robot-specific adaptations. |
| World | [Course model](simulation/model/course.py) owns course objects, markers, gates and scoring. [Scene composition](simulation/scene_composition.py) combines world geometry with the selected robot, pose and sensor requirements. World editing belongs to WPF and its worker commands. |
| Mission | [Project schema 9](studio/Models/StudioProject.cs) stores the mission reference, execution settings, robot selection and world/scenario inputs. The desktop resolves the source and requests local trust before execution. User code owns control decisions and consumes the observations provided by its adapter. |
| Simulation | [Simulation](simulation/engine.py) owns MuJoCo model/data, simulation time, physics stepping, sensor reads and actuator application. It currently constructs quadrotor-specific control and holds a single set of robot and camera bindings. |
| Presentation and recording | WPF owns editing, Run/Stop and presentation. The [worker](simulation/studio_worker.py) dispatches modes, renders frames, emits status and coordinates recording. [FlightLog](simulation/recordings/flight_log.py) owns the on-disk session and telemetry format. |

## Sensors and actuators

- [Virtual sensors](simulation/control/virtual_sensors.py) provide ideal IMU and downward range samples with simulation timestamps and validity. The body frame is +X forward, +Y left and +Z up. IMU values are in m/s² and rad/s. Range is in metres along body −Z. Scheduled sample periods align with whole physics ticks.
- Cameras bind by robot role. The current flight paths use forward and downward cameras. Camera availability is separate from sensor scheduling. Camera pixels and dimensions travel through the selected adapter.
- [Flight control](simulation/control/flight_control.py) applies quadrotor position/attitude control or bounded direct rotor commands. Native SIL and Python Mission are four-rotor contracts. Shared simulation still assumes rotor actuators, so wheel and joint commands require new bindings.

## Controller and process contracts

| Interface | Implemented contract |
| --- | --- |
| [Python Mission](simulation/control/python_mission.py) | A source file defines `Mission`. The managed child exchanges JSON lines over stdio. Requests carry a callback name and arguments; replies carry mission state and a result. Callbacks include `guide`, optional `guide_forward`, `advance` and `touchdown`. Targets include horizontal velocity and height, with flight-specific landing state. Forward image data in this protocol is base64 encoded with its shape. |
| [Native SIL](simulation/control/native_sil.py) | A child process receives an ASCII line with `SIL1` or `SIL2`, sequence, simulation time and sensor blocks. Status values `0`, `1` and `2` distinguish absent, invalid and valid samples. SIL2 can append a bounded BGR8 binary frame after its header. A reply echoes version and sequence and supplies four finite rotor values. Faults and deadline expiry yield a zero command and a controller fault event. |
| [Tello SDK](simulation/tello_sdk.py) | Standard DJITelloPy and raw UDP clients use logical command port 8889, state port 8890 and H.264 video port 11111 when enabled. [Managed routing](simulation/control/tello_client.py) keeps Tello traffic on loopback. The server owns peer/session state and a pending command. SDK errors, watchdog behavior and EDU capabilities belong to this adapter. |

[Desktop launch and shutdown](studio/Views/MainWindow.xaml.cs) are separate from the controller protocol. WPF starts the internal Python worker with run configuration and consumes JSON output and diagnostics. Shared-memory buffers carry high-rate views. The worker starts managed Python or native controller children as needed. Controller/user diagnostics are kept apart from protocol messages. Stop requests coordinated SDK shutdown where applicable and stops the worker process tree for other runs. Controller subprocesses run with the user's permissions; process separation is a lifecycle boundary.

Representative fixtures for these contracts are [Mission callbacks](missions/vision_gates.py), [SIL1 request and reply validation](tests/test_native_sil.py), [SIL2 camera framing](tests/test_native_camera.py) and [SDK replies and peer ownership](tests/test_tello_sdk.py).

## Recording and telemetry

| Artifact | Implemented content |
| --- | --- |
| `scene.xml` and `session.json` | Scene snapshot and recording schema version 1. Session metadata includes robot model ID, initial MuJoCo integration state and scenario. Optional sections record course, Tello assembly and mass/sensor metadata, or the native controller fault schema. |
| `telemetry.jsonl` | Time-stamped rows with measurements, targets, landing state, applied physics-step commands and frame references. Race, forward camera, observer image and controller fault fields are conditional. |
| `frames/` | PNG samples referenced by relative paths. Worker JSON and Tello state datagrams are live interfaces with separate payloads. |

Recording captures inputs and state for analysis and replay. Replay fidelity depends on the scene, bindings and timing. Flight Review navigation is temporarily unavailable; recording remains active. See the [recording provenance fixture](tests/test_tello_component_recording.py).

## Tello-specific dependencies in shared paths

The simulation constructor configures Tello component assemblies and camera-dependent sensors. The course builder recognizes the Tello laboratory preset. The worker selects Tello execution, and recording and diagnostics contain Tello assembly and outcome branches. WPF still knows selected Tello execution capabilities. These are current dependencies.

Tello command parsing and units, raw UDP routing, the SDK session/watchdog, video configuration, EDU pad semantics, component mounting rules and camera calibration stay with Tello. Physics stepping, scene assembly mechanics, sensor scheduling, frame transport, process supervision and recording envelopes can be shared.

## Proposed architecture and rollout

```mermaid
flowchart LR
    Registry["Registry + world"] --> Composition["Scene composition"]
    Composition --> Core["MuJoCo session"]
    Core <-->|per-robot observations and commands| IO["Robot bindings"]
    IO <--> Adapters["Controller adapters"]
    Adapters <--> Transport["Python / SIL / SDK / future ROS 2"]
    Core --> Outputs["WPF views and recording"]
```

Keep MuJoCo, WPF, managed Python and the current Tello behavior. Add capabilities when a concrete model needs them. A second model exercises selection and binding in separate runs. Simultaneous robots also require per-instance identity, isolated commands and deterministic tick ordering.

| Task | Change and primary modules | Acceptance gate |
| --- | --- | --- |
| **16.2 — Separate single-robot execution** | After 16.1, isolate stepping, flight policy and robot metadata in `engine.py`, `flight_control.py`, `virtual_sensors.py`, `flight_log.py` and `flight_diagnostics.py`. | Tello hover, gate traversal and recording retain their behavior. |
| **16.3 — Add a second drone** | After 16.2, extend the registry, robot definition, `scene_composition.py` and WPF model selection. Use an existing controller adapter first. | Both drones fly in separate sessions with their own bindings. SDK stays Tello-specific. |
| **16.4 — Add wheeled and joint control** | After 16.3, extend robot bindings, `engine.py`, `virtual_sensors.py`, `python_mission.py` and worker dispatch. Add wheeled control first, then an arm. Defer humanoids until joint and contact behavior are established. | Drive and stop without flight semantics. Verify joint commands and limits when the arm is added. |
| **16.5 — Run multiple robots together** | After 16.3 and typed I/O, add per-instance bindings, controller scheduling and telemetry IDs in scene composition, engine, worker and recording. Keep stock Tello ports single-session until routing isolation is demonstrated. | Two controllers run without command crossover. The recording identifies and replays both instances. |
| **16.6 — Add external adapters** | After 16.4, use worker dispatch, the SIL process boundary and WPF execution dispatch for an out-of-process ROS 2 bridge. Define a general plugin contract once another adapter requires it. | Exchange observations and commands across the process boundary and verify disconnect and tick handling. |

Complete the contract documentation before source publication. The remaining work can ship incrementally. Publish source and assets after license review. Keep local environments, caches and recordings outside Git.
