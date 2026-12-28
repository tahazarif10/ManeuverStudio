"""Compatibility entry point for simulation.recordings.flight_diagnostics."""

import sys

from simulation.recordings import flight_diagnostics as _implementation


if __name__ == "__main__":
    _implementation.main()
else:
    sys.modules[__name__] = _implementation
