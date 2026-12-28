# Managed Python for Maneuver Studio

The source build uses `.runtime\Python313\python.exe` in the checkout for
Python Mission callbacks, standalone scripts and Tello SDK scripts.
The simulator uses a separate Python 3.14 environment. The previous
interpreter selection remains saved while its controls are hidden.

Run `.\setup.ps1` from the checkout, or run `.\installer\Install-ManagedPython.ps1`
to provision the managed runtime alone. For offline provisioning, retain the official
`python-3.13.17-embed-amd64.zip` and the Windows wheels listed in
`managed-python.requirements.txt` under
`.runtime\downloads` and keep the setup version of `uv.exe` available, then pass
`-Offline` to `Install-ManagedPython.ps1`.
Setup verifies the official CPython 3.13.17 archive and the pinned wheel hashes.

The wheel installation supplies DJITelloPy's `cv2` dependency with the GUI
contrib distribution. The lock explicitly lists the other dependencies.
Keep this runtime provisioned from the lock because ordinary dependency
resolution would pull a competing `opencv-python` wheel. The simulator gets
only the separate ABI3 PyAV encoder directory on its import path.

Run standard `Tello()` scripts through Programming → Run in Simulation. Studio routes SDK traffic to IPv4 loopback. Enable SDK forward video to read frames.
Native OpenCV Windows keeps HighGUI active. Turn it off to integrate a
simple preview while retaining native windows for specialized controls.
