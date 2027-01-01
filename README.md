<img src="media/branding/hero.png" alt="Maneuver Studio — Design. Code. Fly." width="100%">

<p align="center">
  <a href="https://github.com/tahazarif10/ManeuverStudio/releases/download/updates/ManeuverStudio-Setup.exe"><img src="media/branding/windows.png" width="270" alt="Download for Windows"></a><br>
  <strong>Windows x64</strong> · <a href="https://github.com/tahazarif10/ManeuverStudio/releases/tag/v0.2.3-beta">v0.2.3-beta</a> · Source Available<br>
  <a href="https://t.me/ManeuverStudio">Telegram channel</a> · <a href="https://t.me/taha_zarif">Message Taha Zarif</a> · <a href="#installation">Installation</a> · <a href="#technical-documentation">Documentation</a>
</p>

# Write a Python controller. Watch a Tello fly.

Build a course, point a camera at it and run your own code against a simulated Ryze Tello. Maneuver Studio pairs **MuJoCo physics** with **DJITelloPy** and a live **720p camera**. Your OpenCV code works from the pixels the drone sees.

![Qualification flight approaching the gate with onboard video, altitude, speed and range readings](media/screenshots/flight.webp)

## See it in flight

<table>
<tr>
<td width="50%" valign="top"><a href="https://raw.githubusercontent.com/tahazarif10/ManeuverStudio/main/media/videos/trailer.mp4"><img src="media/videos/trailer.webp" alt="Play the Maneuver Studio trailer"></a><br>
<strong>Product trailer</strong> · 0:44<br>From the Tello assembly to a gate crossing.</td>
<td width="50%" valign="top"><a href="https://raw.githubusercontent.com/tahazarif10/ManeuverStudio/main/media/videos/walkthrough.mp4"><img src="media/videos/walkthrough.webp" alt="Play the Qualification walkthrough"></a><br>
<strong>Guided walkthrough</strong> · 2:02<br>Inspect the course, read the code and follow the flight.</td>
</tr>
</table>

The walkthrough follows a single autonomous run in the **Qualification** course. The controller reads four ArUco station pairs, lands and takes off again at station 3, then finds the gate and returns to base. The simulator recorded **one gate passed and zero contacts**. Flight excerpts play at real speed with cuts between steps. The color card example uses a separate copy of the course.

## Inside the studio

### Configure the camera

Inspect the Tello and its sensors. A finite mirror redirects part of the forward camera toward the floor. In this setup, the exposed part of the image still shows the gate ahead.

<p><img width="49%" src="media/screenshots/robot.webp" alt="Tello model with the forward camera selected"> <img width="49%" src="media/screenshots/mirror.webp" alt="Planar mirror position, angle, coverage and reflected field of view"></p>

### Build a reusable course

Group platforms, gates and targets. Save a whole assembly as a portable prefab and reuse it across projects. Set the marker size and white margin independently, import a decal or place a solid color card.

![World Editor with the Qualification course and My Prefabs library](media/screenshots/world.webp)

<p><img width="49%" src="media/screenshots/markers.webp" alt="Two surface-mounted ArUco markers with a custom quiet zone"> <img width="49%" src="media/screenshots/color.webp" alt="Red color card placed on the floor beside two raised stations"></p>

### Connect code to camera pixels

The controller flips the reflected view vertically for ground targets and checks which detections fall inside the mirror. It draws its own outlines with OpenCV. Compare the processed view with live telemetry as the aircraft moves.

<p><img width="49%" src="media/screenshots/python.webp" alt="Python code for reflection correction and ArUco detection"> <img width="49%" src="media/screenshots/vision.webp" alt="Processed onboard station markers beside live flight telemetry"></p>

## Installation

**v0.2.4-beta is a source-only prerelease.** The Windows installer and public update channel remain on v0.2.3-beta. See the [source release](https://github.com/tahazarif10/ManeuverStudio/releases/tag/v0.2.4-beta) for details.

1. [Download the Windows x64 installer](https://github.com/tahazarif10/ManeuverStudio/releases/download/updates/ManeuverStudio-Setup.exe). The beta installer is currently **unsigned**.
2. Run setup with an internet connection. It installs dependencies automatically, with approximately 292 MB to download on a fresh machine. No Git or terminal required.
3. For subsequent releases, open **Settings → Updates → Check for updates**. Review the release notes and choose **Download and install**. If you have v0.2.0-beta, run the current installer once to enable updates.

**Beta status** · Flight Review is temporarily unavailable and automatic recording is disabled. See the [World Editor & Robotics Update](https://github.com/tahazarif10/ManeuverStudio/releases/tag/v0.2.3-beta) for release notes.

## Compatibility

| Area | Validated during v0.2 development and beta preparation |
| --- | --- |
| MuJoCo physics and telemetry | Simulated takeoff, hover, motion, gate crossing and landing with live flight telemetry. |
| Managed CPython 3.13 and DJITelloPy | Standard `Tello()` scripts connected, queried battery and flew without code changes. Two consecutive runs passed for the takeoff/landing example. |
| Native Tello UDP SDK | An unchanged Python `socket` script sent standard commands and received replies over loopback. The takeoff/landing example passed twice. |
| Live 720p video and native HighGUI | `get_frame_read()` delivered 1280×720 frames. `cv2.imshow()`, multiple windows and trackbars were exercised. |
| NumPy and Python math | NumPy supported frame processing. All 57 public `math` functions, five constants and nine exception cases matched standalone CPython 3.13.17. |
| AprilTag | OpenCV and `pupil_apriltags` detected tags in live onboard video. An earlier flight demo used AprilTag 42 for gate traversal. |
| World marker families | AprilTag `tag36h11`, ArUco `DICT_4X4_50` and `DICT_5X5_100` passed pattern and detector checks. |

**Known limitations.** The walkthrough exercises DICT_4X4_50 in live video. Managed Python supports `threading`, `queue.Queue`, `asyncio` and executors. Concurrent workloads and controller cancellation passed targeted tests. Serialize SDK commands that expect replies. Hardware-only commands and forward-facing EDU pad detection are unsupported.

## Advanced flight control

Develop and test flight-control algorithms using standard DJITelloPy commands or direct Tello SDK communication. Maneuvers run against the simulated vehicle, with motion and telemetry generated by MuJoCo.

| Capability | Validated behavior |
| --- | --- |
| Real-time RC control | Simultaneous lateral, longitudinal, vertical and yaw inputs through `send_rc_control()`. |
| Coordinate and curve navigation | Signed coordinate moves and curved trajectories through `go_xyz_speed()` and `curve_xyz_speed()`, including rejection of invalid geometry and out-of-range commands. |
| Four-direction flips | Physics-driven forward, backward, left and right flips, with collision cutoff tested. |
| Tello EDU mission pads | Optional EDU profile with downward pad detection, pad-relative coordinates, orientation, navigation and two-pad handoff. |
| Emergency stop | Motor cutoff and takeoff lockout after an emergency. Restart the simulation to resume flight. |

These capabilities passed focused simulator tests during development and the Tello compatibility suites passed in the independent beta audit. Full GUI workflow coverage remains incomplete. Forward-facing EDU pad detection and downward SDK video are unavailable. Simulation results do not establish real-world flight safety.

## Quick start — build from source

Use Windows x64, Git and PowerShell 5.1 or later with local script execution permitted. First setup requires internet access. Build the tagged beta with these commands.

```powershell
git clone --branch v0.2.3-beta https://github.com/tahazarif10/ManeuverStudio.git
cd ManeuverStudio
.\setup.ps1
```

Setup provisions pinned dependencies and builds the application. When setup succeeds, launch it from the repository directory.

```powershell
& '.\dist\studio\ManeuverStudio.exe'
```

[Release notes and source archives](https://github.com/tahazarif10/ManeuverStudio/releases/tag/v0.2.3-beta).

## Technical documentation

- [Architecture, execution contracts and data ownership](ARCHITECTURE.md)
- [Tello SDK coverage and reproduction steps](docs/tello-sdk-compatibility.md)
- [PX4 SITL integration design — proposed, open for review](docs/px4-integration-design.md)
- [Managed Python and dependency pins](installer/managed-python.md)

**Historical beta evidence.** A 30-minute headless SDK endurance run completed during development. Fifty subsequent start/stop cycles passed, including initialization and airborne cancellation. The independent beta audit passed 162 of 163 regression tests and all seven Tello compatibility suites. The single packaging failure was corrected and all three targeted packaging tests passed afterward. The full suite was not rerun after that fix. Full GUI workflow testing and further performance validation remain pending.

## License and feedback

Maneuver Studio is **Source Available** under [PolyForm Shield 1.0.0](LICENSE.md). See the [copyright and branding notice](NOTICE.md) and [third-party notices](THIRD_PARTY_NOTICES.md).

[Share feedback in GitHub Discussions](https://github.com/tahazarif10/ManeuverStudio/discussions). If you use Maneuver Studio, consider starring the repository to help other robotics developers find it.
