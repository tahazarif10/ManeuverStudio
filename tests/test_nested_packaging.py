"""Exercise the actual staging paths without publishing or building WPF."""

import json
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

from installer import package_payload, stage_studio_source


ROOT = Path(__file__).resolve().parents[1]


class NestedPackagingTests(unittest.TestCase):
    def setUp(self):
        cache = ROOT / ".cache"
        cache.mkdir(exist_ok=True)
        self.scratch = Path(self.enterContext(TemporaryDirectory(prefix="nested-packaging-", dir=cache)))

    def fixture(self, path, data):
        file = self.scratch / path
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_bytes(data)
        return file

    def test_wpf_staging_preserves_nested_paths_and_line_endings(self):
        for name, content in {
            "ManeuverStudio.csproj": b"project\n",
            "App.xaml": b"app\nafter\n",
            "Workspaces/Robot/View.xaml": b"robot\r\n",
            "Workspaces/World/View.xaml": b"world\n",
            "Workspaces/FlightReview/obj/View.g.cs": b"generated",
            "Themes/Dark.xaml": b"dark\n",
            "Services/Project.cs": b"service\n",
            "Models/Project.cs": b"model\n",
            "Views/MainWindow.xaml": b"shell\n",
            "Controls/Plot.cs": b"plot\n",
            "bin/Release/Generated.cs": b"generated",
            "Unmapped/Private.cs": b"excluded",
        }.items():
            self.fixture(f"studio/{name}", content)
        manifest = self.fixture(
            "line-endings.json",
            json.dumps({"App.xaml": [True, [2]], "Workspaces/Robot/View.xaml": [True, []]}).encode(),
        )
        staged = self.scratch / "staged"
        stage_studio_source.stage_studio_source(self.scratch / "studio", staged, manifest)
        self.assertEqual(
            {p.relative_to(staged).as_posix(): p.read_bytes() for p in staged.rglob("*") if p.is_file()},
            {
                "App.xaml": b"app\r\nafter\n",
                "ManeuverStudio.csproj": b"project\n",
                "Workspaces/Robot/View.xaml": b"robot\r\n",
                "Workspaces/World/View.xaml": b"world\n",
                "Themes/Dark.xaml": b"dark\n",
                "Services/Project.cs": b"service\n",
                "Models/Project.cs": b"model\n",
                "Views/MainWindow.xaml": b"shell\n",
                "Controls/Plot.cs": b"plot\n",
            },
        )

    def test_shared_worker_stager_keeps_nested_modules_and_ignores_non_sources(self):
        for name in (
            "studio_worker.py",
            "missions/landing.py",
            "simulation/__init__.py",
            "simulation/control/rotors.py",
            "simulation/sensors/range.py",
            "simulation/.cache/private.py",
            "simulation/control/__pycache__/rotors.pyc",
            "simulation/notes.txt",
            "tests/private.py",
        ):
            self.fixture(f"source/{name}", b"fixture")
        stage = self.scratch / "offline"
        with (patch.object(package_payload, "ROOT", self.scratch / "source"),
              patch.object(package_payload, "PROJECT_FILES", ("studio_worker.py",))):
            package_payload.copy_project_files(stage)
        self.assertEqual(
            {p.relative_to(stage).as_posix() for p in stage.rglob("*") if p.is_file()},
            {
                "studio_worker.py", "missions/landing.py", "simulation/__init__.py",
                "simulation/control/rotors.py", "simulation/sensors/range.py",
            },
        )

    def test_distribution_entry_points_remain_at_their_existing_paths(self):
        offline = self.scratch / "offline"
        package_payload.copy_project_files(offline)
        self.fixture("external/ManeuverStudio.exe", b"fixture")
        external = self.scratch / "external"
        result = subprocess.run(
            [sys.executable, "-B", str(ROOT / "installer/package_external_worker.py"), str(external)],
            capture_output=True, text=True, timeout=30,
        )
        self.assertEqual(result.returncode, 0, result.stderr)
        offline_files = {p.relative_to(offline).as_posix() for p in offline.rglob("*") if p.is_file()}
        worker = external / "worker"
        self.assertEqual(
            {p.relative_to(worker).as_posix() for p in worker.rglob("*") if p.is_file()},
            offline_files | {"external_python.py"},
        )
        for name in (
            "studio_worker.py", "main.py", "flight_diagnostics.py", "scene.xml", "worlds/laboratory.xml",
            "robots/registry.json", "robots/quadrotor/body.xml", "simulation/model/robot_registry.py",
            "robots/tello/scene.xml", "robots/tello/body.xml", "robots/tello/visual_meshes.xml",
            "robots/tello/robot.json", "missions/tello_validation.py",
            "components/batteries/tattu-taa23003s75x6.json",
            "projects/vision-gates.maneuver.json", "missions/vision_gates.py", "examples/native_sil_hover.cpp",
        ):
            self.assertIn(name, offline_files)
            self.assertEqual((worker / name).read_bytes(), (offline / name).read_bytes())
            self.assertFalse((external / name).exists())
        self.assertTrue((worker / "external_python.py").is_file())
        for name in (
            "simulation/engine.py", "simulation/studio_worker.py",
            "simulation/model/robot_definition.py", "simulation/control/native_sil.py",
            "simulation/recordings/flight_diagnostics.py",
        ):
            self.assertIn(name, offline_files)
            self.assertEqual((worker / name).read_bytes(), (offline / name).read_bytes())
