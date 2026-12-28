# Tello compatibility on v0.2-dev

The simulator runs one Ryze Tello on IPv4 loopback. The managed controller
uses CPython 3.13.17 x64, DJITelloPy 2.5.0, OpenCV contrib 4.12.0.88,
NumPy 2.2.6, pupil-apriltags 1.0.4.post11, PyAV 19.1.0 and Pillow 13.0.0.
Enable SDK forward video in Programming when running a camera script.
`Tello()` uses the simulated endpoint without an address argument.

The audit compares the installed DJITelloPy 2.5.0 implementation with the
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
| SDK `stop` | PARTIAL | Brakes an airborne Tello, including the RC case tested. Blocking UDP calls from concurrent stock-library callers are not guaranteed to match the right reply. |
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
| Metric gate traversal and resolution scaling | PASS | Calibrated 46.60° vertical FOV. Pupil and OpenCV pose agree within 8 cm. At 720p and 480p both measured ranges agree within 8 cm of the independent fixture distance. Onboard tracking continued into the approach, then the target left view. Simulator scoring was read after landing. |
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
standard SDK state and has no access to the profile geometry.

## Performance and coverage

The matrix covers 37 API and detection groups: **22 PASS, 9 PARTIAL,
4 UNSUPPORTED, 2 UNTESTED**. These are grouped capabilities, rather than a
count of individual Python methods. The detector boundary audit tested
24 family/ID combinations. Live video verified all four OpenCV dictionaries
and the three pupil families available in the shared fixture.

The observer measurement counts real frame publications from shared memory.
The SDK camera measurement consumes distinct frames from the DJITelloPy decode
queue after startup buffering. Poll rates are reported separately. Neither
measurement is a WPF presentation or display-scanout count.

| Transport | Target | Measured |
|---|---:|---|
| 1920×1080 observer | 60 fps | 59.42 published fps, 59.02 observed by the reader |
| 1280×720 SDK camera | 30 fps | 29.17 decoded fps, 150.87 consumer polls per second |
| 854×480 SDK camera | 15 fps | 14.79 decoded fps, 156.50 consumer polls per second |

## Reproduce

Run the suites sequentially because they use the same local Tello ports.
Each uses `studio_worker.py` with the managed controller and the shared forward
camera path used by Studio. Run `setup.ps1` first. The runner writes command
logs and recordings to a separate directory for each run under
`.cache/tello-compatibility` in the checkout.

The final vision run measured 2.481 m at 720p and 2.502 m at 480p against a
2.464 m independent fixture reference. The controller detected the tag in
40 of 195 sampled frames as it approached and flew
past the tag. The estimated opening range before traversal was 2.467 m.
The scorer recorded one crossed target gate, zero collisions and a landed
state. The four background gates carry verification markers.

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
