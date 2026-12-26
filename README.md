# Maneuver Studio

[Telegram channel](https://t.me/ManeuverStudio) · [Message Taha Zarif (@taha_zarif)](https://t.me/taha_zarif)

<img src="media/branding/hero.png" alt="Maneuver Studio: Design. Code. Fly." width="100%">

<p align="center">
  <img src="media/branding/status.svg" alt="Status: Experimental">
  <img src="media/branding/platform.svg" alt="Platform: Windows">
  <img src="media/branding/python.svg" alt="Python: DJITelloPy">
  <img src="media/branding/physics.svg" alt="Physics: MuJoCo">
</p>

Maneuver Studio is a Windows robotics simulator for writing Python flight controllers and testing them on a simulated Ryze Tello. Configure the robot, build a course, and see how your code responds to onboard video and flight telemetry.

> [!IMPORTANT]
> **Source publication is planned for December 28–29, 2026.** This repository currently contains the showcase, documentation, and setup scaffolding. The application and simulator source will be published separately when ready. Follow Telegram for full-length demos and troubleshooting walkthroughs.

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

This screenshot shows an earlier Flight Review preview. Flight recording remains available.

</details>

## Compatibility

| Area | Verified in v0.2-dev |
| --- | --- |
| MuJoCo physics and telemetry | Simulated takeoff, hover, motion, gate crossing and landing with live flight telemetry. |
| Managed CPython 3.13 and DJITelloPy | Standard `Tello()` scripts connected, queried battery and flew without code changes. Two consecutive runs passed for the takeoff/landing example. |
| Native Tello UDP SDK | An unchanged Python `socket` script sent standard commands and received replies over loopback. The takeoff/landing example passed twice. |
| Live 720p video and native HighGUI | `get_frame_read()` delivered 1280×720 frames. `cv2.imshow()`, multiple windows and trackbars were exercised. |
| NumPy and Python math | NumPy supported frame processing. All 57 public `math` functions, five constants and nine exception cases matched standalone CPython 3.13.17. |
| AprilTag | OpenCV and `pupil_apriltags` detected tags in live onboard video. The showcase used onboard vision for autonomous gate traversal. |
| World marker families | AprilTag `tag36h11`, ArUco `DICT_4X4_50` and `DICT_5X5_100` passed pattern and detector checks. |

**Pending QA.** Live onboard ArUco validation and final concurrency QA are pending. Python’s `threading`, `queue.Queue`, `asyncio` and executors are available in the managed runtime. End-to-end responsiveness and cancellation under mixed workloads remain to be verified. Serialize SDK commands that expect replies. Hardware-only commands and forward-facing EDU pad detection are unsupported.

## Quick start after source release

These commands become usable once the application and simulator source are released. Use Windows x64, Git and PowerShell 5.1 or later with local script execution permitted. First setup requires internet access.

```powershell
git clone https://github.com/tahazarif10/ManeuverStudio.git
cd ManeuverStudio
.\setup.ps1
```

Setup checks the pinned dependencies and prints the launch command for `dist\studio\ManeuverStudio.exe`.

## License and feedback

Maneuver Studio is **Source Available** under [PolyForm Shield 1.0.0](LICENSE.md). See the [copyright and branding notice](NOTICE.md) and [third-party notices](THIRD_PARTY_NOTICES.md).

[Share feedback in GitHub Discussions](https://github.com/tahazarif10/ManeuverStudio/discussions).
