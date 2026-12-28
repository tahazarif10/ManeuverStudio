"""Use the production-managed client runtime from a separate test process."""

from simulation.control.managed_python import PYTHON


def managed_client(script, *args):
    if not PYTHON.is_file():
        raise FileNotFoundError(f"Managed CPython 3.13 is missing at {PYTHON}. Run setup.ps1.")
    # Isolated mode ignores PYTHONPATH and the user site. The checked-in client
    # fixtures can still import one another from their own directory.
    bootstrap = ("import runpy, sys; from pathlib import Path; script = sys.argv.pop(1); "
                 "sys.argv[0] = script; sys.path.insert(0, str(Path(script).parent)); "
                 "runpy.run_path(script, run_name='__main__')")
    return [str(PYTHON), "-I", "-B", "-c", bootstrap, str(script), *map(str, args)]
