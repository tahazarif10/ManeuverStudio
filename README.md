# Maneuver Studio

[Telegram channel](https://t.me/ManeuverStudio) · [Message Taha Zarif (@taha_zarif)](https://t.me/taha_zarif)

<p align="center">
  <a href="https://github.com/tahazarif10/ManeuverStudio/releases/download/updates/ManeuverStudio-Setup.exe"><img src="https://img.shields.io/badge/Download_for_Windows-18755D?style=for-the-badge" alt="Download for Windows"></a><br>
  <strong>Windows x64</strong> &middot; Approximately 292 MB initial download<br>
  Setup installs dependencies automatically. No Git or terminal required.<br>
  <small>The beta installer is currently unsigned.</small>
</p>

<img src="media/branding/hero.png" alt="Maneuver Studio: Design. Code. Fly." width="100%">

<p align="center">
  <img src="media/branding/status.svg" alt="Status: Experimental">
  <img src="media/branding/platform.svg" alt="Platform: Windows">
  <img src="media/branding/python.svg" alt="Python: DJITelloPy">
  <img src="media/branding/physics.svg" alt="Physics: MuJoCo">
</p>

Maneuver Studio is a Windows robotics simulator for writing Python flight controllers and testing them on a simulated Ryze Tello. Configure the robot, build a course, and see how your code responds to onboard video and flight telemetry.

> [!IMPORTANT]
> **Maneuver Studio v0.2.3-beta is now available.** The World Editor & Robotics Update adds surface markers, decals, color cards, groups, portable prefabs and finite Tello mirrors. It also improves navigation and fixes elevated-platform relaunch landings. Installations from v0.2.0-beta need the new installer once. The Windows application and simulator source, project assets, setup scripts and tests are published under PolyForm Shield 1.0.0 (Source Available). [View the beta release](https://github.com/tahazarif10/ManeuverStudio/releases/tag/v0.2.3-beta) or follow the quick start below to build from source. Follow Telegram for full-length demos and troubleshooting walkthroughs.

## From code to flight

[![Watch the autonomous flight demo. AprilTag 42 is visible above the gate in the onboard camera.](media/videos/flight-preview.jpg)](media/videos/flight-demo.mp4)

The Python controller detects AprilTag 36h11 ID 42 from onboard frames, aligns with the opening, passes through one gate with zero collisions, and lands. [Watch the 70-second demo](media/videos/flight-demo.mp4).

## Studio workspaces

<table>
<tr>
<td width="50%" valign="top">
<img src="media/screenshots/robot.jpg" alt="Tello robot configurator with the forward camera selected."><br>
<strong>Robot configuration</strong><br>
Inspect the Tello assembly and its onboard sensors.
</td>
<td width="50%" valign="top">
<img src="media/screenshots/world.jpg" alt="World editor showing a laboratory course, an AprilTag gate and a landing pad."><br>
<strong>World editor</strong><br>
Arrange gates, obstacles, landing areas and vision markers.
</td>
</tr>
<tr>
<td width="50%" valign="top">
<img src="media/screenshots/programming.jpg" alt="Python editor showing an AprilTag controller and Tello SDK reference."><br>
<strong>Python programming</strong><br>
Write a controller and run it inside the simulation.
</td>
<td width="50%" valign="top">
<img src="media/screenshots/simulation.jpg" alt="Simulation showing the Tello approaching a gate alongside live video and telemetry."><br>
<strong>Live simulation</strong><br>
Watch flight in 3D with onboard video and telemetry.
</td>
</tr>
</table>

<details>
<summary>Flight Review · temporarily unavailable</summary>

![Earlier Flight Review preview showing camera footage, telemetry and recorded crossing and landing events.](media/screenshots/review.jpg)

This screenshot shows an earlier Flight Review preview. Automatic flight recording is currently disabled.

</details>

## Compatibility

| Area | Validated during v0.2 development and beta preparation |
| --- | --- |
| MuJoCo physics and telemetry | Simulated takeoff, hover, motion, gate crossing and landing with live flight telemetry. |
| Managed CPython 3.13 and DJITelloPy | Standard `Tello()` scripts connected, queried battery and flew without code changes. Two consecutive runs passed for the takeoff/landing example. |
| Native Tello UDP SDK | An unchanged Python `socket` script sent standard commands and received replies over loopback. The takeoff/landing example passed twice. |
| Live 720p video and native HighGUI | `get_frame_read()` delivered 1280×720 frames. `cv2.imshow()`, multiple windows and trackbars were exercised. |
| NumPy and Python math | NumPy supported frame processing. All 57 public `math` functions, five constants and nine exception cases matched standalone CPython 3.13.17. |
| AprilTag | OpenCV and `pupil_apriltags` detected tags in live onboard video. The showcase used onboard vision for autonomous gate traversal. |
| World marker families | AprilTag `tag36h11`, ArUco `DICT_4X4_50` and `DICT_5X5_100` passed pattern and detector checks. |

**Known limitations.** Live onboard ArUco validation remains pending. Managed Python supports `threading`, `queue.Queue`, `asyncio` and executors; concurrent workloads and controller cancellation passed targeted tests. Serialize SDK commands that expect replies. Hardware-only commands and forward-facing EDU pad detection are unsupported.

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

Use Windows x64, Git and PowerShell 5.1 or later with local script execution permitted. First setup requires internet access. To install the published beta:

```powershell
git clone --branch v0.2.3-beta https://github.com/tahazarif10/ManeuverStudio.git
cd ManeuverStudio
.\setup.ps1
```

Setup provisions pinned dependencies and builds the application. When setup succeeds, launch it from the repository directory:

```powershell
& '.\dist\studio\ManeuverStudio.exe'
```

[Release notes and source archives](https://github.com/tahazarif10/ManeuverStudio/releases/tag/v0.2.3-beta).

## Technical documentation

- [Current architecture and roadmap](ARCHITECTURE.md)
- [Tello SDK coverage and reproduction steps](docs/tello-sdk-compatibility.md)
- [Managed Python and dependency pins](installer/managed-python.md)

A 30-minute headless SDK endurance run completed during development. Fifty subsequent start/stop cycles passed, including initialization and airborne cancellation. The independent beta audit passed 162 of 163 regression tests and all seven Tello compatibility suites. The single packaging failure was corrected and all three targeted packaging tests passed afterward. The full suite was not rerun after that fix. Full GUI workflow testing and further performance validation remain pending.

## License and feedback

Maneuver Studio is **Source Available** under [PolyForm Shield 1.0.0](LICENSE.md). See the [copyright and branding notice](NOTICE.md) and [third-party notices](THIRD_PARTY_NOTICES.md).

[Share feedback in GitHub Discussions](https://github.com/tahazarif10/ManeuverStudio/discussions).
