"""Discover GCC the same way the desktop does, with a test override."""

import os
from pathlib import Path
import shutil


def find_gxx(override):
    if configured := os.environ.get(override):
        return configured
    if compiler := shutil.which("g++"):
        return compiler
    local = Path(Path(__file__).anchor) / "gcc" / "bin" / "g++.exe"
    return str(local) if local.is_file() else None
