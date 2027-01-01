"""Compatibility entry point for simulation.studio_worker."""

import sys

from simulation import studio_worker as _implementation


if __name__ == "__main__":
    try:
        _implementation.main(standalone=True)
    except _implementation.GraphicsInitializationError as error:
        print(error, file=sys.stderr)
        sys.exit(10)
else:
    sys.modules[__name__] = _implementation
