"""Focused checks for inputs, package contents and the generated Jellyfin manifest."""
import hashlib
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch
from zipfile import ZipFile

from tools import package_plugin as pack


class PackagingTests(unittest.TestCase):
    def test_tag_numbers(self):
        self.assertEqual(pack.version_number("1.12.3.0"), (1, 12, 3, 0))
        for invalid in ("1", "1.2.3", "0.0.0.0", "01.0.0.0", "1.65535.0.0", "v1.2.3.0",
                        "1.2.3.0-rc", "1.0.0.0/extra", "1.0.0.0\n"):
            with self.subTest(invalid=invalid), self.assertRaises(ValueError):
                pack.version_number(invalid)

    def test_rejects_local_markers_and_removed_providers(self):
        for marker in ("PeabeeessKids.Local", "REEF rangers", "127.0.0.1:8088", "tvmaze.com", "thetvdb.com"):
            for encoding in ("utf-8", "utf-16-le"):
                with self.subTest(marker=marker, encoding=encoding), self.assertRaises(ValueError):
                    pack.check_contents("assembly", marker.encode(encoding))

    def test_never_reuses_an_artifact_directory(self):
        with tempfile.TemporaryDirectory() as folder:
            output = Path(folder)
            (output / "stale.zip").touch()
            with self.assertRaisesRegex(ValueError, "empty output"):
                pack.build("1.0.0.0", output)

    def test_manifest_points_to_exact_archive(self):
        def publish(command, check):
            self.assertTrue(check)
            self.assertIn("-p:AssemblyVersion=1.2.3.4", command)
            folder = Path(command[command.index("-o") + 1])
            (folder / "PeabeeessKids.dll").write_bytes(b"assembly")
            (folder / "dependency.dll").write_bytes(b"unused")
            (folder / "video.mp4").write_bytes(b"unused")

        with tempfile.TemporaryDirectory() as folder, patch("subprocess.run", side_effect=publish):
            output = Path(folder)
            pack.build("1.2.3.4", output)
            archive = output / "PeabeeessKids_1.2.3.4.zip"
            self.assertEqual(set(output.iterdir()), {archive, output / "manifest.json"})
            with ZipFile(archive) as package:
                self.assertEqual(package.namelist(), ["PeabeeessKids.dll"])
                self.assertEqual(package.read("PeabeeessKids.dll"), b"assembly")
            entry, = json.loads((output / "manifest.json").read_text())
            self.assertEqual(entry["guid"], "c10c8181-0f53-41c4-b3c6-1e6dc1edb760")
            version, = entry["versions"]
            self.assertEqual(version["version"], "1.2.3.4")
            self.assertEqual(version["targetAbi"], "12.4.0")
            self.assertEqual(version["sourceUrl"], "https://github.com/darvilp/jellyfin-plugin-peabeeess-kids/"
                             "releases/download/v1.2.3.4/PeabeeessKids_1.2.3.4.zip")
            self.assertEqual(version["checksum"], hashlib.md5(archive.read_bytes(), usedforsecurity=False).hexdigest())
