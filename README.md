# Maneuver Studio

> [!IMPORTANT]
> **[Telegram channel](https://t.me/ManeuverStudio)** · **[Message Taha Zarif directly (@taha_zarif)](https://t.me/taha_zarif)**
>
> Follow the channel for project news and the first Windows download. I’ll also post full-length, professionally produced demos there, from writing the Python code to reviewing the flight.
>
> **Release plan** · I’ll share the Windows installer (`.exe`) on Telegram first, then publish the source code in this repository. After that, I’ll add the installer to [GitHub Releases](https://github.com/tahazarif10/ManeuverStudio/releases).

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

## What we tested in v0.2-dev

Maneuver Studio is an experimental Windows simulator currently focused on the Ryze Tello. We ran the examples below through **Programming → Run in Simulation** using the built-in Python 3.13 environment.

The DJITelloPy and raw UDP takeoff scripts each ran **twice in a row without changes or errors**. Both used the default connection settings. No simulator-specific imports, IP edits or manual SDK setup were needed.

| Python example | What passed in simulation |
| --- | --- |
| DJITelloPy flight | Connect with `Tello()`, read the battery, take off, hover, land and disconnect. Fly a square using forward moves and 90° turns. |
| Raw UDP with `socket` | Send `command`, `takeoff` and `land` to `192.168.10.1:8889` and receive `ok` for each. Studio routed the commands locally. |
| Live video | Read 720p frames with `get_frame_read()`, draw a crosshair and display the feed with `cv2.imshow()`. |
| OpenCV and NumPy | Display five windows at once, adjust a threshold with a trackbar, detect edges and locate a colored gate using HSV masks and contours. |
| AprilTag detection | Detect markers in live video with OpenCV and `pupil_apriltags`. Draw corners and measure the marker’s offset from the image center. |
| Python `math` | All 57 public functions, five constants and nine exception cases matched standalone CPython 3.13.17. |

Additional flight tests passed for RC control, curves and all four flip directions. The optional Tello EDU profile also passed downward mission pad detection and navigation between two pads.

These results cover the tested examples. Forward-facing EDU pad detection and hardware-only commands remain unsupported.

## Autonomous gate test

| Metric | Simulated run |
| --- | --- |
| Marker detected | AprilTag 36h11 · ID 42 |
| Gates passed | 1 / 1 |
| Collisions | 0 |
| Landing | Successful |

## Feedback

[Share feedback in GitHub Discussions](https://github.com/tahazarif10/ManeuverStudio/discussions). Tell us what you tried, what you expected and what would make the workflow clearer.
