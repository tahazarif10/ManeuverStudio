# Maneuver Studio

> [!IMPORTANT]
> **[Join Maneuver Studio on Telegram](https://t.me/ManeuverStudio)** for development updates and the first Windows download. You can also reach me there directly. — Taha Zarif
>
> **Release plan** · I’ll share the Windows installer (`.exe`) on Telegram first, then publish the source code in this repository. After that, I’ll add the installer to [GitHub Releases](https://github.com/tahazarif10/ManeuverStudio/releases).

## What’s working in v0.2-dev

Maneuver Studio is an experimental Windows simulator for robotics. The current build focuses on the Ryze Tello. In a recent test, a Python controller used live camera frames to find AprilTag 42, fly through the gate and land without a collision.

- **Python 3.13** — Run DJITelloPy scripts or send raw Tello SDK commands with Python’s `socket` module. **Run in Simulation** routes both to the simulated drone automatically.
- **Live computer vision** — Process 720p onboard video in OpenCV, display masks in separate windows and adjust thresholds with trackbars. Detect AprilTags with OpenCV or `pupil_apriltags`.
- **Flight control** — Test RC inputs, curves and flips with simulated physics. The optional Tello EDU profile also supports downward mission pad detection and pad-relative navigation.

<img src="media/branding/hero.png" alt="Maneuver Studio — Design. Code. Fly. A robotics simulator for Python. A rendered Ryze Tello floats above a turquoise wireframe projection." width="100%">

<p align="center">
  <img src="media/branding/status.svg" alt="Status: Experimental">
  <img src="media/branding/platform.svg" alt="Platform: Windows">
  <img src="media/branding/python.svg" alt="Python: DJITelloPy">
  <img src="media/branding/physics.svg" alt="Physics: MuJoCo">
</p>

---

## Autonomous flight demo

[![Play the 1 minute 10 second flight demo. The Tello's onboard camera sees AprilTag 42 above a turquoise race gate.](media/videos/flight-preview.jpg)](media/videos/flight-demo.mp4)

A simulated Tello detects an AprilTag, aligns with the gate, flies through and lands. [Open the original MP4](media/videos/flight-demo.mp4) · 1:10

## Inside the workspace

<table>
<tr>
<td width="50%" valign="top">
<img src="media/screenshots/robot.jpg" alt="Ryze Tello in the Robot workspace with its forward camera selected and stock mass shown."><br>
<strong>01 &nbsp;Robot configuration</strong><br>
Inspect the Tello assembly and its onboard sensors.
</td>
<td width="50%" valign="top">
<img src="media/screenshots/world.jpg" alt="World editor showing a laboratory with an AprilTag gate, flight ring, landing pad and blue box."><br>
<strong>02 &nbsp;World editor</strong><br>
Arrange gates, markers and equipment in the laboratory.
</td>
</tr>
<tr>
<td width="50%" valign="top">
<img src="media/screenshots/programming.jpg" alt="Python editor displaying the AprilTag mission with syntax highlighting and the Tello SDK reference."><br>
<strong>03 &nbsp;Python programming</strong><br>
Write and run Python control code with DJITelloPy.
</td>
<td width="50%" valign="top">
<img src="media/screenshots/simulation.jpg" alt="Recorded live Simulation view with the Tello approaching the gate, AprilTag 42 detected in the onboard camera and telemetry graphs updating."><br>
<strong>04 &nbsp;Live simulation</strong><br>
Follow the flight in 3D with onboard video and live telemetry.
</td>
</tr>
</table>

![Flight Review replaying the forward camera at the gate, with a telemetry graph and recorded crossing and landing events.](media/screenshots/review.jpg)

**05 &nbsp;Flight review**<br>
Replay the flight with synchronized camera and telemetry data.

## Flight results

| Metric | Simulated run |
| --- | --- |
| Marker detected | AprilTag 36h11 · ID 42 |
| Gates passed | 1 / 1 |
| Collisions | 0 |
| Landing | Successful |

## Feedback

[Share feedback in GitHub Discussions](https://github.com/tahazarif10/ManeuverStudio/discussions). Tell us what you tried, what you expected and what would make the workflow clearer.
