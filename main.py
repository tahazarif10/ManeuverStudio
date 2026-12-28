"""Compatibility entry point for simulation.engine."""

import sys

from simulation import engine as _implementation


if __name__ == "__main__":
    _implementation.main()
else:
    sys.modules[__name__] = _implementation
