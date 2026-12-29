# PX4 integration design

**PROPOSED DESIGN — NOT IMPLEMENTED**

**OPEN FOR ENGINEERING REVIEW**

Baseline · [Maneuver Studio v0.2.3-beta](../ARCHITECTURE.md). All design choices and gates below are proposals. No PX4 binary, airframe, driver, message bridge or flight result is supplied. The external source reference is PX4 v1.16.0 for review only. Choose and pin a supported target before prototyping.

## Decision to make

Can a genuine PX4 software-in-the-loop (SITL) process estimate state and control a vehicle stepped by MuJoCo using only modeled observations? Demonstrate that outside the desktop first. Keep the existing [Tello execution contract](tello-sdk-compatibility.md) unchanged. PX4 should own estimation, arming, control allocation, flight modes and failsafes. MuJoCo should own dynamics, contacts and simulation time. The bridge should convert units and coordinate systems, deliver observations and enforce actuator ownership.

```mermaid
flowchart LR
    UI["Studio desktop"] -->|session configuration| W["Simulation worker"]
    W -->|step and stop| M["MuJoCo physics session"]
    M -->|state at sensor sites| S["Virtual sensors"]
    S -->|timestamped samples| B["PX4 SITL bridge"]
    B -->|sensor transport| P["PX4 process"]
    P -->|actuator outputs| B
    B -->|validated channel vector| A["Airframe force mapping"]
    A -->|rotor forces and moments| M
    G["Ground station"] <-->|MAVLink| P
    C["Optional companion"] <-->|offboard or ROS 2| P
```

At session creation the worker would grant one writer an exclusive actuator lease for the selected vehicle. The internal mixer, Mission, native SIL and Tello paths must be unreachable for that vehicle while PX4 owns it. Reject conflicting configuration before startup. A monitor may read truth to score an experiment. Never inject truth as an estimator observation in the nominal test.

## Interface review

| Boundary | Evidence | Proposed decision |
| --- | --- | --- |
| Simulator link | The [PX4 simulator Micro Air Vehicle Link (MAVLink) implementation at v1.16.0](https://github.com/PX4/PX4-Autopilot/blob/v1.16.0/src/modules/simulation/simulator_mavlink/SimulatorMavlink.cpp) handles `HIL_SENSOR`, `HIL_GPS` and `DISTANCE_SENSOR`, emits `HIL_ACTUATOR_CONTROLS` and contains Transmission Control Protocol (TCP) and conditional lockstep code. HIL denotes hardware-in-the-loop message names used here for simulation. | First candidate for a standalone experiment. Trace the chosen build's startup arguments, endpoint ownership, message rates, field masks, channel conventions and clock behavior. TCP preserves byte order but can delay newer samples behind old data. A socket connection alone proves little. |
| Dedicated PX4 simulator module | A custom module could publish and subscribe directly on PX4's internal message bus (uORB). See [uORB](https://docs.px4.io/main/en/middleware/uorb) and the [simulation overview](https://docs.px4.io/main/en/simulation/). | Consider if the standard simulator link cannot express the required clocks or observations. Budget for PX4 build changes, topic-version coupling and a maintained bridge. Do not select a transport before a trace comparison. |
| Operational MAVLink | [MAVLink common messages](https://mavlink.io/en/messages/common.html) include telemetry, commands and setpoints as well as simulation messages. | Give a ground control station (GCS) a separate endpoint for parameters, health and mode changes. Companion offboard setpoints enter PX4 control, never the rotor array. Prevent forwarding loops and duplicate system identities. |
| Robot Operating System 2 (ROS 2) | The [PX4 ROS 2 guide](https://docs.px4.io/main/en/ros2/user_guide) describes bridging selected topics, including through a Micro XRCE-DDS client and external agent. | Defer companion middleware. Pin message definitions, quality of service and clock synchronization to the selected firmware. Topic delivery by itself cannot advance the physics loop. |
| Existing [native SIL](../simulation/control/native_sil.py) | Studio initiates an ASCII request per step and expects four finite thrust values. SIL2 can carry BGR pixels. | Reuse negative-test ideas, bounded waits and cleanup principles. This wire protocol has neither PX4's simulator startup nor its estimator input set. |

Open the experiment on loopback. Decide whether the Windows host, a Linux virtual environment or a separate host owns each process. Resolve address translation, firewall policy, launch ownership, isolation from physical vehicles and dependency distribution before desktop integration.

## Proposed sensor contract

The [released virtual sensors](../simulation/control/virtual_sensors.py) expose an ideal body IMU and downward range. [Tello state](../simulation/tello_sdk.py) includes synthetic height and attitude. Neither a barometer-like getter nor the existence of an onboard camera supplies the full PX4 sensor set below.

Each observation should have a session ID, sensor ID, sequence, frame, acquisition time, delivery time, units and validity. Attach covariance or quality where the chosen message permits. Only set update bits for fresh fields. Map missing values to the protocol's defined invalid representation or withhold the sample. Never turn dropout into a valid zero.

| Observation | Proposed measurement and boundary checks |
| --- | --- |
| Accelerometer | Specific force at the inertial measurement unit (IMU) in body forward-right-down (FRD), m/s². Include lever-arm effects once. Verify static gravity, free fall and rotation. |
| Gyroscope | FRD right-hand angular rate in rad/s at the sensor. Verify axis signs, clipping and mounting rotation. |
| Magnetometer | Rotate a stated local magnetic field into the sensor frame. Specify declination and inclination. Convert to gauss for HIL_SENSOR. Check heading changes and disturbance rejection. |
| Barometer | Generate absolute pressure from a declared atmosphere and altitude datum. Convert Pa to hPa for HIL_SENSOR. Keep pressure altitude in metres and temperature in °C. Do not substitute takeoff-relative height. |
| Satellite navigation | When enabled, specify geodetic origin, mean sea level reference, fix quality, velocity, errors and latency. HIL_GPS uses degrees × 10⁷, millimetres and cm/s for its coordinate, altitude and velocity fields. Define estimator aiding for indoor tests without GPS. |
| Range | Cast from the actual mounted site along its measurement axis. Define orientation, minimum and maximum, misses and signal quality. Convert metres to centimetres for DISTANCE_SENSOR and check its timestamp convention. |
| Optional vision | Use a real image-derived estimate with camera extrinsics, covariance, delay and reset identity. Review the selected odometry or optical flow receiver. Keep ground truth separate. |

Start with ideal deterministic data. Set independent frequencies from the selected estimator and driver requirements. Record acquisition cadence, delivery delay, quantization and saturation. Add seeded white noise, constant bias and time-varying drift in separate experiments after reviewing calibration data. Avoid modeling the same imperfection in both PX4 and the simulator.

## Frame contract and falsification tests

The released world is Z-up. **Proposed** geographic alignment is X east, Y north, Z up (ENU), subject to an explicit project origin. Define that alignment before using north-east-down (NED). For a different world yaw, first rotate the world into ENU.

| Input | Output | Basis conversion for column vectors |
| --- | --- | --- |
| World ENU | NED | `W(x,y,z) = (y,x,-z)` |
| Body FLU (forward-left-up) | FRD | `B(x,y,z) = (x,-y,-z)` |
| Active body-to-world rotation R | FRD to NED | `R_new = W R Bᵀ` with W and B interpreted as matrices |

Both transforms are proper rotations. For a world-to-body consumer transpose the transformed matrix. Convert MuJoCo scalar-first quaternions (w,x,y,z) through a normalized matrix and serialize in the recipient's documented order. Compare q and −q as the same orientation. Under the proposed alignment yaw zero facing east corresponds to NED heading +90°. Positive FLU yaw turns left and reduces compass heading.

For inertial world acceleration a at the sensor and world gravity g, specific force is `B Rᵀ (a − g)` for a body-aligned sensor. When reading MuJoCo accelerometer output already expressed as specific force, apply the mounting and basis rotations only. An offset r rigidly attached to the body adds `α × r + ω × (ω × r)` to origin acceleration in a common frame. Avoid double application when the site already supplies it.

Verify all six signed basis vectors, ±90° rolls, pitches and yaws, a combined rotation, round trips, gravity and yaw wrap. At level rest with the released gravity, expect (0,0,−9.81) m/s² in FRD. Free fall should approach zero. Specify numerical tolerances for the chosen precision before running.

## Actuator authority

1. Pin an airframe, motor count and output function map. For each channel record PX4 output index, simulator site, arm vector, thrust axis, spin direction viewed from above and reaction torque sign. Compare the [generic actuators](../robots/quadrotor/actuators.xml) with [Tello](../robots/tello/scene.xml). Their gains and limits differ.
2. Trace the actual output range and arming flags, including idle, stopped, unused and reversible channels. Define an explicit conversion to a normalized unidirectional demand only after observing that range. Never treat a generic normalized control as newtons or assume a linear speed-to-thrust law.
3. Choose a measured force curve or a documented ideal model such as `T = kT ω²` and `Q = ±kQ ω²`. Define spin-up dynamics, saturation and idle speed. With site motors use the existing lever arm and gear torque exactly once. Compare per-motor impulses and summed hover thrust against weight.
4. Reject incomplete, nonfinite, stale, out-of-session or unmapped vectors atomically. Apply only valid bounded outputs while armed. PX4 controls normal disarming. A bridge interlock must independently inhibit thrust on lost authority, freeze a lockstep run and record the reason. Require fresh initialization and explicit arming after reconnect.

## Time and shutdown

```mermaid
sequenceDiagram
    participant D as Desktop
    participant W as Worker
    participant M as MuJoCo
    participant S as Sensor layer
    participant B as Bridge
    participant P as PX4 SITL
    D->>W: Request exclusive external control
    W->>B: Start session and negotiate readiness
    B->>P: Bootstrap with initial observations
    loop Agreed synchronization interval
        W->>M: Read state at tick k
        M-->>S: Site state and observations
        S->>B: Due samples with acquisition times
        B->>P: Deliver simulator inputs
        alt Fresh output or agreed valid hold
            P-->>B: Actuator vector and arming state
            B-->>W: Validated forces for interval
            W->>M: Apply and advance fixed steps
        else Fault or expired hold
            B-->>W: Revoke authority and pause
        end
    end
    D->>W: Stop
    W->>B: Inhibit outputs and close session
    B->>P: Request shutdown of owned process
```

- **Lockstep candidate.** Worker owns integer physics ticks. For the existing 5 ms step, one tick equals 5,000 µs. Convert from a session epoch directly, with explicit boot versus absolute time semantics per field. Schedule slower sensors by integer tick or a deterministic phase accumulator. Never fabricate faster independent measurements by repeating samples. If PX4 needs faster IMU input, revisit the standalone model before integration.
- **Synchronization risk.** The inspected PX4 implementation uses primary IMU ID 0 in synchronization and has build-dependent lockstep behavior. Verify startup ordering and progress before requiring output. Disarmed startup or slower actuator publication may not yield one response per IMU sample. Define a finite hold interval, log age and reject time regressions. Use a wall-clock watchdog to break a mutual wait even when simulation time is frozen.
- **Real-time alternative.** Pace with a monotonic wall clock. Bound queues, measure jitter, reject stale samples and report missed deadlines. Do not stretch the physics step to catch up. Choose disconnect and safe-stop policy separately from normal control latency.
- **Shutdown.** Stop new inputs, revoke the writer, inhibit output, wake blocked I/O, close transports, request graceful exit and reap owned children after a bounded grace period. Do not terminate independently managed ground stations. Reset sequence and epoch on a new session.

## Proposed acceptance gates

Each gate depends on the preceding evidence. Exact counts and algebraic invariants below are proposed checks. No target has passed. Review flight tolerances, duration and timing budgets before collecting results.

| Gate | Evidence required to proceed |
| --- | --- |
| 1. Standalone proof | Pinned PX4 and a minimal MuJoCo airframe start without WPF. Capture handshake, valid sensor input, actuator output and clean exit. |
| 2. Sensor and motor contract | Replay valid and invalid samples. Excite every output separately. Zero misrouted channels and zero thrust while disarmed. |
| 3. Frames | Pass all signed-axis, attitude, force and timestamp fixtures. Agree numeric precision and geodetic origin. |
| 4. Hover | Estimator healthy and bounded drift without truth injection. Review altitude, lateral error, saturation fraction and duration. |
| 5. Response | Apply isolated roll, pitch, yaw and position steps. Check signs and agree rise-time, overshoot and settling limits. |
| 6. Takeoff and landing | Demonstrate controlled ascent, stable approach, actual support contact and disarm. Reject false touchdown on side contact. |
| 7. Faults | Inject connection loss, stalled input, stale outputs and process exit. Zero stale actuation after revocation and no orphaned owned processes. |
| 8. Repeatability | Repeat seeded traces with identical firmware and parameters. Record drift, real-time factor, median and P95 exchange time, missed deadlines and host configuration. Agree divergence tolerances. |
| 9. Desktop integration | Verify exclusive routing, cancellation, reload and independent Tello behavior. No bridge process during a Tello run. |
| 10. Companion workflows | Validate separate MAVLink and ROS 2 endpoints, frame conventions, loss handling and authority arbitration. |

## Decisions requested from reviewers

- Which PX4 revision, SITL target, airframe and host topology can we reproduce and support? Which transport can demonstrate clock progression without a custom firmware fork?
- What minimum sensor set, frequency, aiding mode, calibration data and motor curves permit meaningful hover validation?
- Which deadlines, hold limits, disconnect policy and error tolerances distinguish a simulator failure from an estimator or controller failure?
- Who owns optional ground-station processes, firmware parameters, supported versions and distribution review?

Keep generic contracts limited to a clock, observations, actuator ownership and session lifetime. A future ArduPilot or independent Maneuver firmware adapter would require its own transport, timing and failsafe tests. Another drone needs its own airframe mapping. Ground robots and arms would replace motor thrust with wheel or joint contracts. None of these integrations is implemented by this proposal.
