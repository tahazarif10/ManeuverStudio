# Tello SDK compatibility · v0.2.4-beta

## Programming workspace quick reference

Use a connected DJITelloPy object named `drone`. Movement and rotation require flight.

| SDK | Range | Action | DJITelloPy |
| --- | --- | --- | --- |
| command | Before flight | Connect to the simulator | `connect()` |
| takeoff | Grounded | Take off and hover | `takeoff()` |
| land | Airborne | Land | `land()` |
| forward | 20-500 cm | Move forward | `move_forward(x)` |
| back | 20-500 cm | Move backward | `move_back(x)` |
| left | 20-500 cm | Move left | `move_left(x)` |
| right | 20-500 cm | Move right | `move_right(x)` |
| up | 20-500 cm | Ascend within flight limits | `move_up(x)` |
| down | 20-500 cm | Descend within flight limits | `move_down(x)` |
| cw | 1-3600 degrees (EDU 1-360) | Rotate clockwise | `rotate_clockwise(x)` |
| ccw | 1-3600 degrees (EDU 1-360) | Rotate counterclockwise | `rotate_counter_clockwise(x)` |
| battery? | Connected | Query battery percentage | `query_battery()` |
| streamon | SDK video enabled | Start forward video | `streamon()` |
| streamoff | Streaming | Stop video | `streamoff()` |


The simulator runs one Ryze Tello on IPv4 loopback. The managed controller
uses CPython 3.13.17 x64, DJITelloPy 2.5.0, OpenCV contrib 4.12.0.88,
NumPy 2.2.6, pupil-apriltags 1.0.4.post11, PyAV 19.1.0 and Pillow 13.0.0.
Enable SDK forward video in Programming when running a camera script.
`Tello()` uses the simulated endpoint without an address argument.

## Release contract · v0.2.3-beta

**Implemented** refers to [this release](https://github.com/tahazarif10/ManeuverStudio/releases/tag/v0.2.3-beta). The detailed matrices below preserve earlier v0.2 development observations. They are not a new certification of this binary. See the [architecture and evidence definitions](../ARCHITECTURE.md).

The versions above come from [runtime provisioning](../installer/SourceRuntime.ps1) and the [managed package lock](../installer/managed-python.requirements.txt). [Internal simulation packages](../installer/internal-python.requirements.txt) belong to CPython 3.14.10. Do not mix their binary modules with 3.13 or assume a user-selected interpreter matches these results.

### Transport and ownership

The [worker](../simulation/studio_worker.py) starts the [controller child](../simulation/studio_tello.py). The [managed client](../simulation/control/tello_client.py) redirects supported Tello endpoints to IPv4 loopback. The [server](../simulation/tello_sdk.py) owns the command socket. Keep physical drones disconnected when reproducing local tests.

| Logical UDP endpoint | Producer → consumer | Format and timing |
| --- | --- | --- |
| 8889 | Client ↔ SDK server | Enter with `command`. Text command, completion reply, query value or error. The worker may allocate a different local command port and route the client to it. |
| 8890 | Server → client | Semicolon-delimited key/value state, nominally 10 Hz in simulation time. An accepted command does not guarantee arrival of the first state datagram. |
| 11111 | Video sender → decoder | Opt-in H.264 over User Datagram Protocol (UDP). One forward stream per session. Video uses wall-clock pacing and may lag state. |

- Use one active `Tello()`. `connect()` normally waits for state. With `wait_for_state=False`, defer cached getters until telemetry arrives. Call `end()` before replacing a client. Command and state listeners can outlive an individual object within the process.
- The managed wrapper serializes `send_command_with_return` with a lock. A multi-command operation, a raw socket and a no-reply call do not share one transaction. Use one issuing thread or a queue for ordered flight plans. UDP replies have no application sequence number. The server suppresses a duplicate pending request and normally returns busy for another. Emergency and motion interruption have separate handling.
- Managed control waits start at 7 s and can grow with distance, speed, rotation or route length. An explicit timeout overrides that calculation. Client waits and retries are distinct from the simulator's acceleration, braking and settling deadlines. After a lost reply check state before repeating motion.
- Nonzero remote control (RC) input expires after 0.35 s without refresh. With no pending command, 15 s of inactivity stops video and initiates landing from hover or releases an idle grounded session. Both use a monotonic wall clock. SDK `stop` brakes motion. Studio Stop cancels pending work, stops video and requests landing. The server allows 8 s before disarming. The [desktop](../studio/Workspaces/Programming/MainWindow.TelloExecution.cs) allows 16 s for the worker including cleanup. Emergency latches motor cutoff.

### Motion and telemetry

Standard directional moves use 20–500 cm. Speed setting uses 10–100 cm/s. In [TelloFlight](../simulation/control/tello_flight.py), unpadded `go` and `curve` coordinates are forward, left and up from the initial heading. RC channels instead mean right, forward, up and clockwise. The adapter reverses lateral and yaw signs to reach the internal forward-left-up axes. Consult the matrix for profile-specific rotation limits and pad commands.

The [server](../simulation/tello_sdk.py) reports body velocity in cm/s, acceleration components in thousandths of standard gravity and attitude in degrees. Yaw wraps to [−180°, 180°). Height is clamped at zero relative to takeoff. ToF state is in cm with −1 outside the valid 0.30–10 m interval. The managed barometer query converts fractional metres into rounded centimetres. Downward time of flight (ToF) measures a ray to geometry and can disagree with height over platforms. Battery uses an elapsed airborne-time estimate with a 13-minute reference. Do not infer measured voltage, pressure, vibration, temperature or RF link quality.

The [server query handler](../simulation/tello_sdk.py) supports `speed?`, `battery?`, `time?`, `height?`, `attitude?`, `baro?`, `tof?` and `acceleration?`. It explicitly rejects `temp?` and `wifi?`. A recognized token alone does not establish support.

**Elevated relaunch fix.** Takeoff still establishes the movement reference. Landing targets 40 mm below the scene floor and can complete sooner on a higher support. Touchdown requires at least two distinct feet in active contact with static, non-mocap support, upward normal component ≥ 0.8, linear speed ≤ 0.18 m/s and angular speed ≤ 10°/s. A wall scrape or a rotor contact alone cannot satisfy that test. The regression case is ground → platform → relaunch → lower floor. The nominal descent rate is 0.6 m/s. The deadline allows the downward travel time plus 4 s. The showcase's station landing does not establish coverage of every elevated transition.

### Camera and user vision

[Video configuration](../simulation/tello_video.py) defaults to 1280 × 720 at 30 frames/s. The lower resolution is 854 × 480. Rate selections are 5, 15 and 30 frames/s. Configure before streaming. PyAV uses libx264, YUV420p, two encoding threads, zero B-frames and a keyframe interval of `max(1, fps // 2)` frames with the ultrafast/zerolatency settings. The default constant rate factor is 23 unless a bitrate is selected. Annex B framing repeats parameter sets. [Worker validation](../simulation/studio_tello.py) checks the isolated simulator-encoder package and libx264 availability. This is software encoding. A hardware decoder or encoder is not required by this contract.

Enable forward video, connect, call `streamon()`, obtain `get_frame_read()` and copy the RGB frame before editing it. Call `streamoff()` before restarting and obtain a fresh reader. The controller should stop and join its own threads before exit. The loopback decoder bounds its UDP read and waits up to four seconds for reader shutdown. A failure to release the port raises an error. Land normally and call `end()` in cleanup. A bounded queue may discard history and the latest frame may repeat between polls.

The [display router](../simulation/control/display_router.py) can send the first `imshow` view to the onboard panel. Additional views use native OpenCV HighGUI. Interactive operations can require a native window. All-native mode is available. Keep pumping events with `waitKey` or `pollKey`. Drawing in a user-owned image preserves raw SDK input. Automatic scoring and EDU pads are separate from user-side image recognition.

**Example for the centred 45° ground view.** This fragment assumes a live reader and uses only camera pixels. The mirror preserves reflection parity. Vertical reversal corrects this mounting. For partial coverage accept only quadrilaterals fully inside the reflected aperture after transforming its coordinates too. Process the original image independently for a direct gate. An offset or tilted optic changes the aperture and projection.

```python
import cv2

dictionary = cv2.aruco.getPredefinedDictionary(cv2.aruco.DICT_4X4_50)
detector = cv2.aruco.ArucoDetector(dictionary)

def ground_view(reader):
    rgb = cv2.flip(reader.frame.copy(), 0)
    gray = cv2.cvtColor(rgb, cv2.COLOR_RGB2GRAY)
    corners, ids, _ = detector.detectMarkers(gray)
    display = cv2.cvtColor(rgb, cv2.COLOR_RGB2BGR)
    if ids is not None:
        cv2.aruco.drawDetectedMarkers(display, corners, ids)
    return display, corners, ids
```

ArUco `DICT_4X4_50`, `DICT_5X5_100` and AprilTag `tag36h11` are editor choices. Use the encoded edge, excluding the quiet zone, for pose estimation. A reflected pose also needs the virtual pupil and reflected frame. A pixel flip alone does not give a world pose.

| v0.2.3-beta [optical path](../simulation/mirror.py) | Evidence and limits |
| --- | --- |
| Direct or zero coverage | Direct image. No parity correction for unobstructed forward targets. |
| Centred full coverage | Implemented, one reflected render. No direct gate view through the mirror. Independent release-specific pixel accuracy and decoded rate unverified. |
| Centred partial coverage | Partially validated in the [Qualification walkthrough](../media/videos/walkthrough.mp4). One Windows x64 desktop run, 20 mm square, 15 mm distance, 45° pitch and forward video. Ground pairs and the direct gate were used. |
| Tilted and laterally offset | Configurable via [PlanarMirror](../studio/Models/PlanarMirror.cs). For reproduction compare 50° pitch and a separate 3 mm lateral offset against the 45° partial setup. Per-case decoded accuracy, restart and performance remain unverified for the tagged build. |

**Validated workflow, one run.** The released application ran the Qualification Python controller through four stations with status IDs 10, 11, 12 and 10. It landed at station 3, relaunched, traversed the gate and landed at base. The display showed one gate passed and zero contacts. This is a functional observation from a local course, not a bundled benchmark or proof of detection at every angle. The 1080p showcase recording is a desktop capture. It cannot measure SDK latency. No per-frame ground truth, hardware counters or independent decoded sample count accompany it.

## Historical validation scope

The following two matrices and measured results are retained from v0.2 development as published in the [tagged report](https://github.com/tahazarif10/ManeuverStudio/blob/v0.2.3-beta/docs/tello-sdk-compatibility.md). The exact executable revision, CPU, GPU, drivers, repetition count, image dimensions and run lengths are unknown where omitted. Treat numeric command inputs as fixture settings and timings as observations of those runs. PASS maps to validated for the listed case, PARTIAL to partially validated and UNTESTED to unverified. UNSUPPORTED indicates no compatible implementation for that request.

The historical audit compares the installed DJITelloPy 2.5.0 implementation with the
[Ryze SDK 1.3](https://dl-cdn.ryzerobotics.com/downloads/tello/20180910/Tello%20SDK%20Documentation%20EN_1.3.pdf),
[SDK 2.0](https://dl-cdn.ryzerobotics.com/downloads/Tello/Tello%20SDK%202.0%20User%20Guide.pdf),
[Mission Pad guide](https://dl-cdn.ryzerobotics.com/downloads/Tello/Tello%20Mission%20Pad%20User%20Guide.pdf),
and [DJITelloPy API reference](https://djitellopy.readthedocs.io/en/latest/tello/).
PASS refers to the listed tested inputs. PARTIAL indicates a simulation or
protocol limitation. UNSUPPORTED indicates a capability the simulator does
not implement. UNTESTED indicates an available path or input outside these runs.

## DJITelloPy

| API | Status | Tested behavior or limitation |
|---|---|---|
| Standard import, `Tello()`, `connect()`, `end()` | PASS | Real stock library routed to local UDP. One active client. Command and state listeners live for the controller process. |
| `connect(wait_for_state=False)` | PASS | Connect without waiting for initial telemetry, then query battery. Direct listener helpers are internal to the library. |
| `send_keepalive()` | PASS | An airborne hover remained active across a 16.2 s interval with a keepalive in the middle. |
| `get_current_state`, `get_battery`, `query_battery`, `get_flight_time`, `query_flight_time` | PARTIAL | Tested numeric results. Battery is an existing elapsed-flight endurance estimate. Flight time accumulates simulated airborne seconds. |
| `takeoff`, `land`, `emergency` | PASS | Simulated lift, touchdown, motor stop and rejected takeoff after the emergency latch. Restart the simulation after emergency. |
| `move`, six directional helpers | PASS | Six 20 cm moves in flight. A 10 cm command and a grounded movement are rejected. |
| `rotate_clockwise`, `rotate_counter_clockwise` | PASS | 35° changes checked against model yaw. Standard profile caps at 3600° per SDK 1.3. EDU caps at 360° per SDK 2.0. Full rotation ranges were not flown. |
| `send_rc_control` | PASS | All four axes sent together. Body velocity and height response observed. Zero RC releases the command. |
| `set_speed`, `query_speed` | PASS | Round trip at 60 cm/s. |
| `go_xyz_speed`, `curve_xyz_speed` | PASS | Signed coordinates and a valid arc. Out-of-range positions and a collinear arc rejected. Longer modeled movements have a bounded default wait. Explicit timeouts remain available. |
| `flip` and four directional helpers | PASS | Actual rotor forces led to measured inversion and recovery. Rejects low battery, low altitude or clearance, unsettled hover and invalid direction. Contact aborts and disarms. The 50% battery and 0.9 m clearance rules are simulator admission thresholds. |
| `turn_motor_on/off` | PASS | Grounded idle applies rotor forces below lift-off. No thermal simulation. |
| `initiate_throw_takeoff` | UNSUPPORTED | No modeled hand-launch sensor or trigger. |
| EDU mission pad enable/disable, direction and state | PARTIAL | Optional downward sensing with occlusion rays, documented altitude/coverage limits, centimetre coordinates and pad-relative orientation. The virtual sensor samples at 20 Hz and SDK state is sent at 10 Hz. Forward and combined sensing are unavailable. |
| `go_xyz_speed_mid`, `curve_xyz_speed_mid`, `go_xyz_speed_yaw_mid` | PASS | Pad-relative go and arc, nearest-pad selection, and a two-pad handoff with rotation. Rejects unseen pads and invalid arcs. Standard profile rejects EDU commands. |
| SDK `stop` | PARTIAL | Brakes an airborne Tello, including the RC case tested. The managed reply lock covers individual calls. Concurrent unwrapped UDP callers can misassociate replies. |
| `streamon`, `get_frame_read`, `streamoff` | PASS | Real H.264 frames read with the latest-frame and bounded-queue options. Reader threads terminate across repeated stream starts and stops. |
| `set_video_resolution`, `set_video_fps`, `set_video_bitrate` | PARTIAL | 854×480 and 1280×720 with encoder configuration before stream start. The sender paces by wall clock. Exact bitrate and all presets were outside the measurement. |
| `set_video_direction` | PARTIAL | Forward accepted. The downward SDK video feed is unavailable. |
| `get_height`, `query_height`, `get_distance_tof`, `query_distance_tof` | PASS | Reference-relative height and valid simulated downward range in cm. Out-of-range ToF is unavailable. |
| Pitch, roll, yaw, `query_attitude`, velocity and acceleration getters | PARTIAL | Finite simulated attitude, body velocity and acceleration. Yaw sign and simultaneous-axis motion exercised. Physical IMU noise, drift and sensor faults are outside scope. |
| `get_barometer`, `query_barometer` | PARTIAL | Both return simulated reference-relative height in cm with fractional metres preserved on the wire. Atmospheric pressure and absolute altitude are unavailable. |
| Temperature getters and `query_temperature` | UNSUPPORTED | Thermal sensors are not modeled. Direct query rejection exercised. |
| Wi-Fi, AP, port reassignment, reboot, serial, SDK firmware identity, activation and expansion commands | UNSUPPORTED | No device administration or physical firmware. The SDK worker owns its loopback network endpoints. |
| `send_control_command`, `send_read_command`, integer/float parsing | PASS | Exercised through SDK methods and measured-distance traversal. Invalid responses surface as exceptions and valid commands recover. |
| Lost replies, worst-case latency and concurrent commands | UNTESTED | UDP does not provide exactly-once delivery. Simultaneous callers should serialize commands. |
| `send_command_without_return`, emergency and RC reply handling | PASS | No queued ACKs for these calls in DJITelloPy mode. Subsequent read/control commands exercised. |
| Multiple devices and `TelloSwarm` | UNSUPPORTED | One simulated client and camera stream per controller lifecycle. |

## AprilTag

| Capability | Status | Evidence or limitation |
|---|---|---|
| Live OpenCV detections | PASS | One onboard frame contains tag36h11 IDs 17 and 43, tag16h5 ID 5, tag25h9 ID 9 and tag36h10 ID 25. |
| Live pupil-apriltags detections | PASS | Three separate detector instances decode tag36h11, tag16h5 and tag25h9. Corners, centers and calibrated pose exercised. |
| Boundary IDs under rotation and perspective | PASS | Canonical prints tested at ID zero and the highest valid ID per family. Pupil passed 8/8 families and OpenCV 4/4 dictionaries. These are image-level tests separate from onboard video. |
| Mixed families in one pupil detector and tag36h10 | PARTIAL | The installed binding selects one supported family per instance and lacks tag36h10. A mixed scene produced extra tag16h5 candidates. OpenCV decoded the four dictionaries separately. |
| Dimensions, distances and orientations | PASS | Fixture tag edges are 22–28 cm, gate distances 2.55–4.20 m and yaw angles −17° to 19°. Detection comes from simulated camera imagery. |
| Partial occlusion and loss | PASS | Half-masked tag rejected in an image captured during the live run. A yaw turn removed the tag from view and the return turn reacquired it. |
| Metric gate traversal and resolution scaling | PASS | Configured 46.60° vertical FOV. Pupil and OpenCV pose agree within 8 cm. At 720p and 480p both measured ranges agree within 8 cm of the independent fixture distance. Onboard tracking continued into the approach, then the target left view. Simulator scoring was read after landing. |
| AprilTag families in the World editor | PARTIAL | Existing World editor stays on tag36h11. Course JSON accepts the four OpenCV families without changing the existing default. |
| Other AprilTag bindings | UNTESTED | No additional distributions installed. |

The managed runtime uses the GUI contrib wheel as DJITelloPy's `cv2` provider.
The stock DJITelloPy wheel metadata asks for `opencv-python`. Installing it
alongside the contrib wheel would overwrite the shared namespace. Keep the
verified managed dependency lock.

## EDU profile

The standard Tello profile is used unless the worker receives
`--tello-edu-pads <absolute JSON path>` or the Studio launch environment
contains `MANEUVER_STUDIO_TELLO_EDU_PADS` with that path. Use the independent
[fixture](../tests/tello_compatibility_pads.json) as the schema. IDs are 1–8.
Position is in scene metres and yaw is in degrees about the scene up axis.
The profile adds non-contact tile geometry. Pad observations use a geometric,
downward sensor model with ray occlusion. The controller receives only the
standard SDK state through this interface. The profile file is not sent as an SDK observation. Process isolation does not restrict local file access.

## Performance and coverage

Historical totals across 37 API and detection groups are **22 PASS, 9 PARTIAL,
4 UNSUPPORTED, 2 UNTESTED**. These are grouped capabilities, rather than a
count of individual Python methods. The detector boundary audit tested
24 family/ID combinations. Live video verified all four OpenCV dictionaries
and the three pupil families available in the shared fixture.

The historical observer measurement counts frame publications from shared memory.
The SDK camera measurement consumes distinct frames from the DJITelloPy decode
queue after startup buffering. Poll rates are reported separately. Neither
measurement is a WPF presentation or display-scanout count.

| Transport | Target | Measured |
|---|---:|---|
| 1920×1080 observer | 60 fps | 59.42 published fps, 59.02 observed by the reader |
| 1280×720 SDK camera | 30 fps | 29.17 decoded fps, 150.87 consumer polls per second |
| 854×480 SDK camera | 15 fps | 14.79 decoded fps, 156.50 consumer polls per second |

The historical vision run measured 2.481 m at 720p and 2.502 m at 480p against a
2.464 m independent fixture reference. The controller detected the tag in
40 of 195 sampled frames as it approached and flew
past the tag. The estimated opening range before traversal was 2.467 m.
The scorer recorded one crossed target gate, zero collisions and a landed
state. The four background gates carry verification markers.

**Release performance limits.** The observer figures describe the instrumented shared-buffer transport, not every WPF observer path. No attributable matched measurements establish capture-to-publication median or P95, CPU time, GPU utilization or full versus partial mirror latency on this release. Full reflection needs a single view. Partial reflection requires two views, two readbacks and masked composition. Render counts do not predict frame rate. A comparison should hold scene, trajectory, GPU, driver, runtime, warm-up, sample count and output resolution constant and correlate exposure IDs across stages.

## Reproduce

From the repository root on Windows x64, provision with [setup.ps1](../setup.ps1) first. Use the same release tag for source and locks. Run the [compatibility suites](../tests/Run-TelloCompatibility.ps1) sequentially because they share loopback ports. The runner starts the simulation worker, uses explicit recording and writes per-run artifacts under `.cache/tello-compatibility`. The [family check](../tests/tello_compatibility_tag_families.py) uses the managed interpreter. These are reproduction instructions, not new results.

```powershell
& .\tests\Run-TelloCompatibility.ps1 -Suite API
& .\tests\Run-TelloCompatibility.ps1 -Suite Extended
& .\tests\Run-TelloCompatibility.ps1 -Suite Collision
& .\tests\Run-TelloCompatibility.ps1 -Suite EDU
& .\tests\Run-TelloCompatibility.ps1 -Suite EDUCurve
& .\tests\Run-TelloCompatibility.ps1 -Suite Vision
& .\tests\Run-TelloCompatibility.ps1 -Suite Metrics
& '.\.runtime\Python313\python.exe' -I -B .\tests\tello_compatibility_tag_families.py
```
