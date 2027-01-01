import hashlib
import json
import sys
import tarfile
import tempfile
import unittest
import zipfile
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

from installer import package_payload


class InstallerNoticeTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root = Path(temp.name)
        self.stage = root / "stage"
        self.nuget = root / "nuget"
        self.stage.mkdir()
        self.packs = {package_payload.DOTNET_PACK: "10.0.10", package_payload.WPF_PACK: "10.0.10"}
        self.write_deps()
        for package, version in self.packs.items():
            folder = self.nuget / package.lower() / version
            folder.mkdir(parents=True)
            (folder / "LICENSE.TXT").write_bytes(b"Original license")
        self.dotnet = self.nuget / package_payload.DOTNET_PACK.lower() / "10.0.10"
        (self.dotnet / "THIRD-PARTY-NOTICES.TXT").write_bytes(b"Original .NET third-party notice")
        patcher = patch.object(package_payload, "distribution", return_value=SimpleNamespace(version="2.11.1"))
        self.distribution = patcher.start()
        self.addCleanup(patcher.stop)

    def write_deps(self):
        libraries = {f"runtimepack.{package}/{version}": {} for package, version in self.packs.items()}
        (self.stage / "ManeuverStudio.deps.json").write_text(json.dumps({"libraries": libraries}))

    def test_copies_exact_runtime_and_all_supplemental_notices(self):
        unrelated = self.dotnet.parent / "9.0.0"
        unrelated.mkdir()
        (unrelated / "LICENSE.TXT").write_bytes(b"Unrelated")
        original = self.stage / "python" / "LICENSE.txt"
        original.parent.mkdir()
        original.write_bytes(b"Original CPython archive license")
        package_payload.copy_notices(self.stage, self.nuget)

        licenses = self.stage / "licenses"
        self.assertFalse((licenses / self.dotnet.parent.name / "9.0.0").exists())
        self.assertEqual((licenses / self.dotnet.parent.name / "10.0.10" / "THIRD-PARTY-NOTICES.TXT").read_bytes(),
                         b"Original .NET third-party notice")
        self.assertEqual(original.read_bytes(), b"Original CPython archive license")
        supplemental = licenses / "supplemental"
        self.assertEqual(
            {file.relative_to(supplemental).as_posix() for file in supplemental.rglob("*") if file.is_file()},
            set(package_payload.SUPPLEMENTAL_NOTICES),
        )
        for name in package_payload.SUPPLEMENTAL_NOTICES:
            with self.subTest(notice=name):
                self.assertEqual((supplemental / name).read_bytes(), (package_payload.NOTICE_SOURCE / name).read_bytes())

    def test_archive_excludes_ffmpeg_and_preserves_verified_notices(self):
        root = self.stage.parent
        embedded = root / "python.zip"
        wheel = root / "opencv.whl"
        payload = root / "payload.tar.xz"
        with zipfile.ZipFile(embedded, "w") as archive:
            archive.writestr(f"python{sys.version_info.major}{sys.version_info.minor}.dll", b"python")
        with zipfile.ZipFile(wheel, "w") as archive:
            archive.writestr("cv2/cv2.pyd", b"opencv")
            archive.writestr("cv2/opencv_videoio_ffmpeg510_64.dll", b"plugin")
            archive.writestr("cv2/bin/OpenCV_VideoIO_FFmpeg_64.DLL", b"plugin")

        argv = ["package_payload", "--publish", str(self.stage), "--stage", str(root / "output"),
                "--nuget", str(self.nuget), "--archive", str(payload),
                "--embedded", str(embedded), "--opencv", str(wheel)]
        with (patch.object(sys, "argv", argv),
              patch.object(package_payload, "verify_notice_input"),
              patch.object(package_payload, "RUNTIME_DISTRIBUTIONS", ())):
            package_payload.main()

        ipp = "opencv-5.1.0.95/ipp-2026.1.0/"
        expected = {
            ipp + "EULA.rtf": "37f11c79f36fb5e1b00aca31c1234a7435c2929d83e181ee802a349ca8571749",
            ipp + "third-party-programs.txt": "2ea8ba96b484e473c3d93ef17a549a2a1e2be3bac363d08f47f46b17e78a349f",
            "python-3.14.10/libtommath-UNLICENSE.txt":
                "2fa64b163659f41965c9815882a8296d3d03ff546b76153e11445f9bdecf955a",
        }
        with tarfile.open(payload, "r:xz") as archive:
            names = archive.getnames()
            self.assertIn("python/Lib/site-packages/cv2/cv2.pyd", names)
            self.assertEqual([name for name in names if "opencv_videoio_ffmpeg" in name.lower()], [])
            for name, digest in expected.items():
                with self.subTest(notice=name), archive.extractfile("licenses/supplemental/" + name) as file:
                    self.assertEqual(hashlib.file_digest(file, "sha256").hexdigest(), digest)

    def test_update_requires_the_same_notices_as_offline(self):
        from installer import package_online

        root = package_payload.ROOT
        tracked = {"installer/notices/" + name for name in package_payload.SUPPLEMENTAL_NOTICES}
        notices = dict(package_online.supplemental_notices(root, tracked))
        self.assertEqual(set(notices), {"licenses/" + name for name in package_payload.SUPPLEMENTAL_NOTICES})
        for name in ("AvalonEdit-LICENSE.txt", "GCC-exception-3.1.txt", "LGPL-3.0.txt", "x264-COPYING.txt"):
            self.assertIn("licenses/runtime/" + name, notices)
        tracked.remove("installer/notices/runtime/AvalonEdit-LICENSE.txt")
        with self.assertRaisesRegex(ValueError, "untracked supplemental notice"):
            dict(package_online.supplemental_notices(root, tracked))

    def test_rejects_missing_notices(self):
        with patch.object(package_payload, "SUPPLEMENTAL_NOTICES", ("missing.txt",)):
            with self.assertRaisesRegex(ValueError, "Missing or empty supplemental notice"):
                package_payload.copy_notices(self.stage, self.nuget)
        (self.dotnet / "THIRD-PARTY-NOTICES.TXT").unlink()
        with self.assertRaisesRegex(ValueError, "Missing third-party notices"):
            package_payload.copy_notices(self.stage, self.nuget)

    def test_rejects_runtime_version_mismatch(self):
        self.packs[package_payload.WPF_PACK] = "10.0.11"
        self.write_deps()
        with self.assertRaisesRegex(ValueError, "Review the supplemental WPF or GLFW"):
            package_payload.copy_notices(self.stage, self.nuget)
        self.packs[package_payload.WPF_PACK] = "10.0.10"
        self.write_deps()
        self.distribution.return_value = SimpleNamespace(version="2.12.0")
        with self.assertRaisesRegex(ValueError, "Review the supplemental WPF or GLFW"):
            package_payload.copy_notices(self.stage, self.nuget)

    def test_rejects_changed_archive_bytes(self):
        archive = self.stage / "candidate.zip"
        archive.write_bytes(b"expected")
        with patch.dict(package_payload.NOTICE_INPUTS, {"fixture": hashlib.sha256(b"expected").hexdigest()}):
            package_payload.verify_notice_input(archive, "fixture")
            archive.write_bytes(b"changed")
            with self.assertRaisesRegex(ValueError, "differs from the verified notice input"):
                package_payload.verify_notice_input(archive, "fixture")
