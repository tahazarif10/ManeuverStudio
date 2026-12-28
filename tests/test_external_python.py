import os
from pathlib import Path
import unittest
import sys
from contextlib import redirect_stderr
from io import StringIO
from unittest.mock import patch

from installer import external_python


class ExternalPythonTests(unittest.TestCase):
    def test_reports_packages_and_rejects_duplicate_opencv_distributions(self):
        versions = {name: version for names, version, _ in external_python.PACKAGES for name in names}
        versions["numpy"] = "1.0"
        with (patch.object(external_python, "interpreter_errors", return_value=[]),
              patch.object(external_python.metadata, "version", side_effect=versions.__getitem__),
              patch.object(external_python, "import_module") as load):
            errors = external_python.validate()
        self.assertEqual(len(errors), 2)
        self.assertIn("numpy 1.0", errors[0])
        self.assertIn("opencv-python-headless", errors[1])
        load.assert_not_called()

    def test_setup_targets_only_isolated_environment_and_official_pinned_wheels(self):
        environment = Path("new-isolated-environment")
        with (patch.object(Path, "exists", return_value=False),
              patch.dict(os.environ, {"PIP_EXTRA_INDEX_URL": "https://example.invalid"}),
              patch.object(external_python.subprocess, "run") as run):
            external_python.setup(environment)
        create, install, check, validate = [call.args[0] for call in run.call_args_list]
        self.assertTrue(set(external_python.SETUP_DEPENDENCIES).issubset(install))
        self.assertEqual(check, [install[0], "-I", "-m", "pip", "check"])
        self.assertEqual(create[-3:], ["-m", "venv", str(environment)])
        self.assertEqual(install[0], str(environment / "Scripts" / "python.exe"))
        self.assertIn("https://pypi.org/simple", install)
        self.assertIn("--only-binary=:all:", install)
        self.assertIn("--no-deps", install)
        self.assertEqual(install[-len(external_python.PACKAGES):],
                         [f"{names[-1]}=={version}" for names, version, _ in external_python.PACKAGES])
        env = run.call_args_list[1].kwargs["env"]
        self.assertNotIn("PIP_EXTRA_INDEX_URL", env)
        self.assertEqual(env["PIP_CONFIG_FILE"], os.devnull)
        self.assertEqual(validate[-1], "--check")

    def test_missing_vc_runtime_blocks_validation_and_setup(self):
        for arguments in (["--check"], ["--setup", "unused"]):
            with (self.subTest(arguments=arguments),
                  patch.object(sys, "argv", ["external_python.py", *arguments]),
                  patch.object(external_python, "interpreter_errors", return_value=[]),
                  patch.object(external_python.ctypes, "WinDLL", create=True,
                               side_effect=OSError("DLL missing")) as load,
                  patch.object(external_python, "validate") as validate,
                  patch.object(external_python, "setup") as setup,
                  redirect_stderr(StringIO()) as stderr):
                self.assertEqual(external_python.main(), external_python.VC_RUNTIME_EXIT)
                load.assert_called_once_with("msvcp140.dll", winmode=0x800)
                validate.assert_not_called()
                setup.assert_not_called()
                self.assertIn(external_python.VC_RUNTIME_URL, stderr.getvalue())

    def test_vc_runtime_probe_checks_atomic_wait_dll(self):
        with patch.object(external_python.ctypes, "WinDLL", create=True,
                          side_effect=[object(), OSError("DLL missing")]):
            errors = external_python.windows_runtime_errors()
        self.assertIn("msvcp140_atomic_wait.dll", errors[0])

    def test_setup_rejects_existing_destination(self):
        with (patch.object(Path, "exists", return_value=True),
              patch.object(external_python.subprocess, "run") as run):
            with self.assertRaisesRegex(ValueError, "already exists"):
                external_python.setup(Path("existing-environment"))
        run.assert_not_called()
