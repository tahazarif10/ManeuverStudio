"""Verify the provisioned runtimes without starting the app or simulation."""

import importlib.metadata
from pathlib import Path
import platform
import sys
import sysconfig


def verify(role, version, lock, encoder, source_root=None):
    if not (
        platform.python_implementation() == "CPython"
        and platform.python_version() == version
        and platform.machine().lower() == "amd64"
        and not sysconfig.get_config_var("Py_GIL_DISABLED")
    ):
        raise RuntimeError(f"Expected CPython {version} x64 with the GIL, got {sys.version}")

    for requirement in Path(lock).read_text(encoding="ascii").splitlines():
        name, expected = requirement.split()[0].split("==")
        installed = importlib.metadata.version(name)
        if installed != expected:
            raise RuntimeError(f"{name} must be {expected}, found {installed}")

    import cv2
    import numpy

    cv2.cvtColor(numpy.zeros((2, 2, 3), dtype=numpy.uint8), cv2.COLOR_BGR2GRAY)
    if role == "managed":
        import av
        from djitellopy import Tello
        from PIL import Image
        from pupil_apriltags import Detector

        if importlib.metadata.packages_distributions().get("cv2") != ["opencv-contrib-python"]:
            raise RuntimeError("Managed Python requires exactly one cv2 distribution")
        if not (cv2.currentUIFramework() and hasattr(cv2, "ximgproc") and callable(exit) and sys.flags.no_user_site):
            raise RuntimeError("Managed Python GUI, contrib or isolation checks failed")
        Detector()
        encoder_versions = {
            dist.version for dist in importlib.metadata.distributions(path=[encoder])
            if dist.metadata["Name"] == "av"
        }
        if encoder_versions != {av.__version__} or not (Path(encoder) / "av" / "__init__.py").is_file():
            raise RuntimeError(f"Pinned PyAV simulator encoder is missing from {encoder}")
    else:
        if source_root and Path(source_root).resolve() not in {Path(entry).resolve() for entry in sys.path}:
            raise RuntimeError(f"Simulator Python cannot import from its checkout at {source_root}")
        import glfw
        import mujoco
        import OpenGL
        import websockets

        # The internal simulator loads only the separate ABI3 encoder.
        sys.path.insert(0, encoder)
        import av

        if not Path(av.__file__).resolve().is_relative_to(Path(encoder).resolve()):
            raise RuntimeError(f"PyAV simulator encoder is missing from {encoder}")
    av.CodecContext.create("libx264", "w")


if __name__ == "__main__":
    try:
        verify(*(sys.argv[1:-1] if sys.argv[-1] == "--probe" else sys.argv[1:]))
    except Exception:
        if sys.argv[-1] == "--probe":
            sys.exit(1)
        raise
