import tempfile
import unittest
from pathlib import Path

from Scripts.check_licenses import ALGORITHM, LICENSES, ROOT, SPDX_KEY, check_sources, check_texts, read_mapping


class LicenseBoundaryTests(unittest.TestCase):
    def test_repository_assignments_and_distributed_notices(self):
        mapping = read_mapping(ROOT)
        self.assertEqual(set(mapping.values()), LICENSES)
        check_sources(ROOT, mapping)
        check_texts(ROOT)
        self.assertEqual(mapping["SDK/ColorVision.FlowPoi.Client.Net48/FlowPoiClient.cs"], "MIT")
        self.assertEqual(mapping["UI/ColorVision.UI/Controls/CircularProgressIndicator.cs"], "Apache-2.0")
        self.assertNotIn("UI/ColorVision.Themes/Controls/ToggleSwitch.cs", mapping)
        self.assertNotIn("SDK/ColorVision.FlowPoi.Client.Net48/ThirdPartyNotices/Newtonsoft.Json.LICENSE.md", mapping)

    def test_no_implicit_permission_by_folder_or_ambiguous_path(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            (root / "SDK").mkdir()
            for name in ("Old.cs", "New.cs"):
                (root / "SDK" / name).touch()
            for paths in ('"SDK/**"', '"SDK/../SDK/Old.cs"', '"SDK/Old.cs", "SDK/Old.cs"', '"SDK/Gone.cs"'):
                with self.subTest(paths=paths):
                    (root / "REUSE.toml").write_text(
                        f'version=1\n[[annotations]]\npath=[{paths}]\nSPDX-License-Identifier="MIT"\n', encoding="utf-8")
                    with self.assertRaises(ValueError):
                        read_mapping(root)
            (root / "REUSE.toml").write_text(
                'version=1\n[[annotations]]\npath=["SDK/Old.cs"]\nSPDX-License-Identifier="MIT"\n', encoding="utf-8")
            self.assertEqual(read_mapping(root), {"SDK/Old.cs": "MIT"})

    def test_missing_author_new_implementation_and_conflicting_grants_fail(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            name = "Native/opencv_helper/algorithm/ghost/detector.cpp"
            path = root / name
            path.parent.mkdir(parents=True)
            path.write_text(f"// {SPDX_KEY}: {ALGORITHM}\n", encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "core algorithm"):
                check_sources(root, {})
            with self.assertRaisesRegex(ValueError, "author"):
                check_sources(root, {name: ALGORITHM})
            path.write_text(f"// Author: Example\n// {SPDX_KEY}: MIT\n", encoding="utf-8")
            with self.assertRaisesRegex(ValueError, "conflicts"):
                check_sources(root, {name: ALGORITHM})
