# Maneuver Studio architecture

**Candidate scope** · v0.2.4-beta · Windows x64, experimental.

The desktop owns the editable schema-9 document and passes a compiled scene to each session. [Core](ManeuverStudio.Core/) contains portable values and session contracts. Desktop adapters retain WPF conversions, approval prompts and rendering. [SimulationSessionHost](studio/Services/SimulationSessionHost.cs) supervises the worker, which owns controller processes.

[Simulation](simulation/engine.py) delegates advancement to [runtime](simulation/runtime.py). Only the [MuJoCo backend](simulation/physics.py) integrates state. [Robot modules](simulation/robots/) supply assembly and mapping. [Camera production](simulation/studio_cameras.py) and [frame transport](simulation/frame_transport.py) remain separate from advancement. Flight Review remains gated.

The desktop configures **one robot and one controller per run**. Start at the [worker dispatcher](simulation/studio_worker.py) to trace a run, [Simulation](simulation/engine.py) to inspect a physics tick, or the [SDK guide](docs/tello-sdk-compatibility.md) to investigate a script. Sections below describe implemented release code unless marked otherwise.

| Evidence label | Meaning throughout these guides |
| --- | --- |
| Implemented | Present in released source. Execution coverage is a separate question. |
| Validated | Observed under the stated conditions only. |
| Partially validated | A subset of inputs or paths has evidence. |
| Unverified | Insufficient evidence for this release. |
| Disabled | Retained implementation outside the normal user flow. |
| Planned | Proposed work, subject to engineering review. |

## Ownership and lifetime

```mermaid
flowchart LR
    UI["C# desktop and World Editor"] -->|launch and control| W["Python worker"]
    Registry["Robot definition and components"] --> Build["Scene composition"]
    Project["Course and scenario"] --> Build
    Build --> Sim["MuJoCo model and data"]
    W --> Sim
    Sim -->|samples| A["Selected adapter"]
    A -->|controls| Sim
    A <-->|stdio or loopback| C["Controller process"]
    W -->|status and shared views| UI
```

1. [Windows Presentation Foundation (WPF)](studio/Views/MainWindow.xaml.cs) owns the project, editor history, workspace state and Run/Stop commands. [Controller trust](studio/Workspaces/Programming/MainWindow.ControllerTrust.cs) precedes local execution. Review scripts and imported code. Children have user privileges.
2. The desktop stops its idle preview and launches the internal [CPython 3.14.10 worker](installer/SourceRuntime.ps1) with the selected model, scene and execution options. Standard output carries structured messages, diagnostics use standard error, and high-rate display paths use named shared memory. The [internal lock](installer/internal-python.requirements.txt) pins MuJoCo 4.2.0. Keep it separate from [managed CPython 3.13.17](installer/managed-python.requirements.txt). For SDK video, setup creates a dedicated ABI3 PyAV directory. The worker imports only that encoder package from the managed runtime, without loading its general site-packages.
3. The worker dispatches the selected interface. In automatic Python mode the child signals the execution path during startup. The [managed launcher](simulation/control/managed_python.py) and [Tello process wrapper](simulation/studio_tello.py) coordinate readiness. A user script can also exit before a flight session starts.
4. [Desktop Stop](studio/Workspaces/Programming/MainWindow.TelloExecution.cs) requests coordinated SDK shutdown where available. Other runs can end by terminating the worker tree. The SDK server handles cancellation separately from an emergency motor cutoff. The wrapper reaps a surviving child. A forced exit cannot guarantee execution of user cleanup handlers.

## One simulation tick

[Scene composition](simulation/scene_composition.py) combines the selected robot, start pose and environment. The worker compiles the model and owns the mutable integration data. Geometry and actuator indices belong to that model. Resolve them again after recompilation. An offscreen renderer may have separate state for an exposure.

| Execution path | Clock and boundary |
| --- | --- |
| [Physics](robots/tello/scene.xml) | 0.005 s per integration step, 200 ticks per simulated second, gravity (0, 0, −9.81) m/s². Read simulation time from MuJoCo data. |
| [SDK server](simulation/tello_sdk.py) | Four physics steps per paced batch, nominally 20 ms. State packets have a separate 0.10 s simulation-time schedule. Monotonic wall time drives pacing and command inactivity. |
| [Mission loop](simulation/studio_worker.py) | Normally eight steps per guidance batch, hence 25 guidance opportunities per simulated second at 5 ms. Advance and direct control operate at step granularity. |
| [Desktop native configuration](studio/Views/MainWindow.xaml.cs) | 100 Hz inertial measurement unit (IMU), downward range each control tick, optional 25 Hz forward camera. Rates must fit the model timestep. |
| Presentation | The active observer targets 60 frames/s and the default SDK video targets 30 frames/s. Neither rate determines the integration interval. |

In direct control, `Simulation.step` evaluates current sensors with `mj_forward`, builds a timestamped input, sets rotor controls and advances with `mj_step`. A lower-rate IMU sample can remain current on the next tick. Inspect its timestamp. In guided flight the mission advances its targets and [QuadrotorControl](simulation/control/flight_control.py) converts velocity and height errors into thrust and attitude demands, allocates torque and limits individual commands. A disarmed vehicle still integrates contact and gravity. Sensor values produced by a step correspond to the start of integration. Course state updates independently of display delivery.

Synchronous controller exchanges and rendering can increase elapsed wall time without changing simulated step duration.

### Airframe and frames

The [registry](robots/registry.json), [model resolver](simulation/model/robot_registry.py) and [definition validator](simulation/model/robot_definition.py) bind capabilities, root body, cameras, mount slots, feet and actuator sites. [Tello definition v2](robots/tello/robot.json) declares a forward camera. A downward distance ray does not imply a downward video camera. [Component profiles](components/profiles) describe equipment and [mount editing](studio/Workspaces/Robot/SensorMountEditor.cs) handles placement. Keep component identity separate from a sample stream. A mirror is passive.

- World coordinates use metres with +Z up. Body axes are forward, left, up (FLU). The simulator imposes no geographic north. MuJoCo free-joint quaternions are scalar-first. Use the body rotation to transform local vectors into the world. Angles in SDK commands and editor fields often use degrees. Dynamics use radians.
- [Body geometry](robots/tello/body.xml) distributes mass among parts. Inspect the compiled assembly for mass, centre of mass and inertia after configuration. Visual meshes alone do not define the mass properties.
- In the stock XML the four site motors act along local +Z in front-left, front-right, rear-right, rear-left order. The force range is 0–0.36 N per motor with alternating yaw moment coefficients +0.006, −0.006, +0.006, −0.006 m. These are simulation parameters. They do not establish measured motor response, aerodynamics or real-aircraft stability.

## Controller contracts

Check the [registry](robots/registry.json) before selecting an interface. The experimental Tello advertises Python Mission and Tello SDK. The generic quadrotor advertises Python Mission, Python direct rotor and native SIL1/SIL2. Its [actuators](robots/quadrotor/actuators.xml) accept 0–8 N each in the same site order, with ±0.02 m moment coefficients. Never apply those limits to Tello. Python direct rotor uses the step-level rotor input contract, distinct from the guided callback protocol.

### Python Mission

[PythonMission](simulation/control/python_mission.py) proxies a user-defined `Mission` in a managed child. Each standard-input line contains JSON `[method, args]`. Standard output returns `[state, result]` including horizontal velocity target (world XY, m/s), height target (m), landing state, optional heading (rad) and motor state. The startup result advertises forward guidance. A missing response has a default five-second wall-time wait. Timeout, malformed output or child exit is a protocol failure. Close ends the input stream and bounds the wait for exit.

```mermaid
sequenceDiagram
    participant W as Worker
    participant M as Mission child
    participant P as Physics
    M-->>W: Initial state and forward capability
    loop Guidance batch
        loop Active flight step
            W->>M: advance with timestep
            M-->>W: Updated targets
            W->>P: Apply controls and integrate
            W->>M: touchdown with pad condition
            M-->>W: State and decision
        end
        W->>M: guide or guide_forward
        M-->>W: State and guidance result
    end
```

Use forward guidance on Tello. The generic quadrotor also supports the downward camera. The downward callback receives centre-relative image offset (pixels or null), altitude, world linear velocity, simulation seconds and camera axes. The [forward callback](missions/vision_gates.py) receives a BGR image as shape and base64 bytes, the corresponding flight inputs and focal length in pixels. The child reconstructs an unsigned 8-bit array. This adapter can supply derived observations. SDK scripts instead detect visual targets from their own video frames.

### Native software-in-the-loop (SIL)

The [native adapter](simulation/control/native_sil.py) owns an executable child with one bounded request/reply exchange per direct control step. Read [SIL1 fixtures](tests/test_native_sil.py) and [SIL2 fixtures](tests/test_native_camera.py) before writing a client.

```mermaid
sequenceDiagram
    participant W as Worker
    participant N as Native child
    loop Direct control tick
        W->>N: ASCII version, sequence, time and sensor blocks
        opt SIL2 with valid camera sample
            W->>N: Exact binary byte count from header
        end
        N-->>W: Version, sequence and four commands
        W->>W: Validate, apply and step
    end
```

| Wire element | Contract |
| --- | --- |
| SIL1 | Space-separated ASCII line. Version, sequence, simulated seconds, IMU block then range block. Each block starts with status and sample seconds. Status 0 means absent, 1 invalid, 2 valid. Missing scalar fields use `-`. IMU carries XYZ acceleration then XYZ angular rate. Range carries one distance. |
| SIL2 | Extends the same line with camera status, timestamp, width, height, stride, format and byte count. A valid sample matches the tick and follows the newline as packed BGR8, three bytes per pixel, at most 1920 × 1080. Consume precisely the declared length before reading another line. Absence and invalidity carry no pixels. |
| Reply | Echo version and sequence, then four finite decimal rotor controls in binding order. The response limit is 256 bytes. Reserve stdout for protocol traffic. |
| Failure | Default native deadline 0.5 s per exchange, configurable in (0, 10] s. Protocol or transport failure latches a fault and returns zero thrust. The direct driver also zeros the complete vector on invalid limits. Closing the adapter terminates the child and bounds worker-thread cleanup. |

### Tello Software Development Kit (SDK)

```mermaid
sequenceDiagram
    participant C as Controller
    participant S as Loopback SDK
    participant F as Tello flight
    C->>S: command
    S-->>C: ok
    C->>S: takeoff
    loop While motion is pending
        S->>F: Advance flight and check deadlines
        F-->>S: Motion state
        S-->>C: Scheduled state datagrams
    end
    S-->>C: Completion or error
    C->>S: land
    S->>F: Descend and validate contact
    S-->>C: Completion or error
```

The [SDK](simulation/tello_sdk.py) owns one peer, command validation, pending replies, telemetry, watchdogs and streaming. [TelloFlight](simulation/control/tello_flight.py) owns motion profiles, landing and emergency state. Movement uses SDK centimetres and degrees. See [ports, axes, timeouts and restart](docs/tello-sdk-compatibility.md) for exceptions to request/reply semantics. The server and video sender are simulator-side resources. The controller owns its decoder.

## Sampling, optics and display ownership

[Virtual sensors](simulation/control/virtual_sensors.py) install a body-aligned accelerometer and gyro at the origin and a rangefinder looking along body −Z. Ideal IMU values are specific force in m/s² and angular velocity in rad/s. An IMU sample is valid only when all values are finite. Downward range is in metres and must be finite and nonnegative. Preserve missing and invalid samples separately. These optional direct inputs differ from SDK telemetry, add-on readings and the [Tello time-of-flight profile](components/profiles/ryze-tello-downward-tof.json). No general measured noise, drift or hardware latency model is implied.

### Follow one forward exposure

1. The stock [nose camera](robots/tello/body.xml) looks along body +X, image right along −Y and image up along +Z. Its 46.60° vertical field of view (FOV) gives a pinhole focal length of `height / (2 tan(FOV / 2))` in pixels. Recompute intrinsics after resizing. This projection does not reproduce an individual lens's distortion or rolling shutter.
2. [StudioForward](simulation/studio_forward.py) creates its shared mapping at setup. It defers render data, the renderer and single-thread executor until demand. A hidden panel can skip capture only without an active SDK stream or explicit recording. Same-time requests reuse the future. If a render already waits behind another, ordinary capture retries with fresher state instead of expanding a queue. The executor owns the graphics context and releases the renderer before shutdown.
3. [Onboard scene options](simulation/model/tello_camera_module.py) suppress rangefinder visualization. The distance sensor remains active. Direct rendering returns RGB pixels to CPU memory. [Mirror rendering](simulation/mirror.py) caches camera-relative optics and a finite aperture. For unit normal **n**, the virtual eye reflects across the plane and a direction **d** becomes **d** − 2(**d** · **n**)**n**. The OpenGL clip plane limits reflected geometry. Synchronous `mjr_readPixels` returns bottom-up pixels, preserving odd parity. Full coverage uses only the reflected view. Partial coverage obtains direct and reflected images and copies masked reflected pixels into the direct image. Zero coverage keeps the direct view. The extra pass and CPU composition apply only to partial coverage. There is no separate mirror stream.
4. [TelloVideo](simulation/tello_video.py) accepts RGB for the active session, wakes its encoder on demand and paces H.264 delivery separately. [ForwardFeed](studio/Workspaces/Simulation/MainWindow.ForwardFeed.cs) instead reads BGRA from three shared slots with a published index, held index, sequence and simulation timestamp. The writer avoids the held slot. The reader can skip intermediate frames and reuse the WPF bitmap. Treat this as a latest view, never a complete sample history.
5. [Controller display routing](simulation/control/display_router.py) and the [WPF receiver](studio/Workspaces/Simulation/MainWindow.ControllerDisplay.cs) present the user's processed image independently of raw acquisition. Integrated waits use key and stop events where available. Native OpenCV windows still require event pumping. In the Mission path the worker checks the preview mask before presentation work. Hidden presentation cannot suppress a required guidance image.

### Observer and workspace lifetime

The [laboratory observer](studio/Workspaces/Simulation/MainWindow.LaboratoryObserver.cs) can display pose updates in WPF. Distinguish this path from worker-rendered overview images when counting render passes. Keep static scene resources across unchanged poses, apply changed transforms and invalidate for navigation, moving content or a changed surface. Visibility and sequence checks avoid repeatedly presenting hidden or unchanged frames. These optimizations do not imply that all WPF rendering callbacks stop.

[Workspace navigation](studio/Views/MainWindow.WorkspaceNavigation.cs) coordinates the shared shell. [Robot navigation](studio/Workspaces/Robot/MainWindow.RobotNavigation.cs) uses mesh depth for wheel anchoring. Preview startup can be cancelled on early departure from Robot. Trace [idle worker lifetime](studio/Workspaces/Simulation/MainWindow.IdleViewport.cs) separately from project loading, layout and first presentation. A worker exit timer excludes those operations.

**Partially validated.** Historical shared-memory reader and SDK decoder measurements, including resolutions and missing provenance, are in the [measurement ledger](docs/tello-sdk-compatibility.md#performance-and-coverage). No release-wide GUI switching, graphics processing unit (GPU) utilization, readback latency or thermal figures are established. To investigate latency, correlate simulation time and monotonic capture, publication, decode and display timestamps for the same frame. Poll counts cannot substitute for frames.

## World and project data

[StudioProject](studio/Models/StudioProject.cs) uses project schema 9. Its version is independent of robot, prefab and recording versions. Preserve project-relative files when relocating a project.

| Editing boundary | Persistent and runtime behavior |
| --- | --- |
| [World Editor](studio/Workspaces/World/LaboratoryView.xaml.cs) and [equipment](studio/Workspaces/World/Equipment.cs) | The flat object list owns world transforms and physical dimensions. Editor selection and gizmos are transient. [Course generation](simulation/model/course.py) consumes resolved geometry. Physics colliders and visible decoration have different roles. |
| [Equipment geometry](studio/Workspaces/World/EquipmentGeometry.cs) | Surface placement resolves a host and face, local offsets and in-plane angle. A marker's encoded square includes the black border. Total print side equals encoded side plus twice the per-side white quiet zone. Auto uses the family default. Resizing a host must preserve print dimensions. A solid color card has no encoded ID. |
| [Decals](studio/Workspaces/World/WorldDecal.cs) | PNG or JPEG input becomes a managed PNG under `assets/decals/<hash>.png`. SHA-256 identifies reusable content. Copy that directory with the project. Visual overlays contribute no separate actuator, mass or contact response. |
| [Groups](studio/Workspaces/World/LaboratoryGroups.cs) and [motion](studio/Workspaces/World/GroupMotion.cs) | Editor metadata references objects and nested groups by unique IDs. Locks propagate to descendants. Centre, active member and custom pivots affect transformations. Apply a rigid delta from the original snapshot once per descendant. Restore object and group state together on undo. Duplicate internal references with fresh identities while preserving visual marker IDs. |
| [AssemblyPrefab](studio/Workspaces/World/AssemblyPrefab.cs) and [personal library](studio/Workspaces/World/PrefabLibrary.cs) | A version 1 `.maneuverprefab` ZIP includes `prefab.json`, `prefab.sha256` and referenced decal assets. Validate archive bounds, paths, references and digests before insertion. A digest detects corruption but cannot authenticate authorship. Instances use the saved origin and insertion transform, remap IDs and import shared assets. Editing or removing a library entry does not update placed copies. |

The editor owns history and group traversal. The simulation consumes exported poses and geometry without a group traversal per tick. When diagnosing an export difference, compare the resolved host face and local transform first, then print dimensions, asset hash and exported pose.

## Limits and extension points

- **Disabled.** Normal Simulation does not automatically record. Flight Review is unavailable. Explicit internal runs can use [FlightLog](simulation/recordings/flight_log.py) to write schema 1 session metadata, scene XML, telemetry JSON lines, commands and optional PNG references. [Recording fixture](tests/test_tello_component_recording.py). Live graphs do not require recording.
- **Partially validated.** The [release notes](https://github.com/tahazarif10/ManeuverStudio/releases/tag/v0.2.3-beta) describe standalone marker selection, prefab and lower-surface landing fixes. In two separate v0.2.3-beta showcase attempts Studio exited while attaching a color card to a platform. The cause is unverified. Floor placement succeeded. Save before attempting surface attachment. Complete GUI and hardware validation remain open.
- **Implemented constraints.** The engine constructs quadrotor control, the worker selects flight-specific modes and the editor knows Tello capabilities. Tello mounting, SDK signs, EDU pads, battery estimates and optics belong with the Tello adapter. Adding a registry entry alone cannot supply joint control.
- **Planned.** Reuse scene compilation, clocks, sampling and process supervision. A second drone first needs independent bindings in a separate run. Wheels require joint velocity or torque commands and traction tests. Arms need joint limits, frames and per-joint feedback. Simultaneous robots also need namespaced ownership, scheduling and isolated transports. The [PX4 proposal](docs/px4-integration-design.md) is open for review. No external autopilot or ROS 2 bridge ships here.
