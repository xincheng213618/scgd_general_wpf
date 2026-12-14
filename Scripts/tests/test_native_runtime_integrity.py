import hashlib
import json
import os
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest import mock
from xml.etree import ElementTree

from Scripts.desktop_delivery_paths import DESKTOP_TOOLS, DesktopTool, installer_project_directory
from Scripts.native_runtime_integrity import (
    NATIVE_PREFIX, ensure_desktop_tools, ensure_native_runtime_integrity, resolve_native_sources, validate_native_archive,
)


class DesktopToolTests(unittest.TestCase):
    def setUp(self):
        self.tools = {
            name: DesktopTool(tool.folder, len(name.encode()), hashlib.sha256(name.encode()).hexdigest())
            for name, tool in DESKTOP_TOOLS.items()
        }
        self.enterContext(mock.patch("Scripts.native_runtime_integrity.DESKTOP_TOOLS", self.tools))

    def test_default_directory_is_the_installer_project(self):
        with tempfile.TemporaryDirectory() as home, mock.patch.dict(os.environ, {"USERPROFILE": home, "COLORVISION_DESKTOP_TOOLS": ""}):
            folder = Path(home) / "Documents/Advanced Installer/Projects/ColorVision"
            self.assertEqual(installer_project_directory(), folder)
            with mock.patch("Scripts.native_runtime_integrity._download_desktop_tool", side_effect=OSError("offline")) as restore:
                with self.assertRaisesRegex(ValueError, "offline"):
                    ensure_desktop_tools(Path(home) / "output")
                self.assertEqual(restore.call_args.args[0].parent, folder)

    def test_external_files_match_host_links_and_exclude_download_engine(self):
        project = Path(__file__).resolve().parents[2] / "ColorVision" / "ColorVision.csproj"
        links = {
            item.attrib["Link"].replace("\\", "/"): item.attrib["Include"].replace("\\", "/")
            for item in ElementTree.parse(project).findall("ItemGroup/DesktopTool")
        }
        self.assertEqual(links, {
            path: f"$(COLORVISION_DESKTOP_TOOLS)/{Path(path).name}" for path in DESKTOP_TOOLS
        })
        self.assertNotIn("Assets/Tool/aria2c.exe", links)
        self.assertCountEqual([tool.folder for tool in DESKTOP_TOOLS.values()], ["Tool/Everything", "Tool/Winrar", "Tool/SSCOM"])

    def test_external_sources_are_required_even_with_cached_output(self):
        with tempfile.TemporaryDirectory() as directory, mock.patch.dict(os.environ, {"COLORVISION_DESKTOP_TOOLS": directory}):
            root = Path(directory)
            runtime = root / "output"
            expected = {name: tool.sha256 for name, tool in self.tools.items()}
            for name in expected:
                (root / Path(name).name).write_bytes(name.encode())
            (root / "unrelated.exe").write_bytes(b"extra")
            with mock.patch("Scripts.native_runtime_integrity.create_http_session") as session:
                self.assertEqual(ensure_desktop_tools(runtime), expected)
                self.assertEqual({p.relative_to(runtime).as_posix() for p in runtime.rglob("*.exe")}, set(expected))
                name = next(iter(expected))
                (runtime / name).write_bytes(b"!" * len(name))
                ensure_desktop_tools(runtime)
                self.assertEqual((runtime / name).read_bytes(), name.encode())
                source = root / Path(name).name
                source.write_bytes(b"!" * len(name))
                with self.assertRaisesRegex(ValueError, "SHA-256 mismatch"):
                    ensure_desktop_tools(runtime)
                session.assert_not_called()
                self.assertEqual(source.read_bytes(), b"!" * len(name))

    def test_download_only_missing_tool_and_reuse_it_offline(self):
        name = "Assets/InstallTool/winrar-x64-720sc.exe"
        with tempfile.TemporaryDirectory() as directory, mock.patch.dict(os.environ, {"COLORVISION_DESKTOP_TOOLS": directory}), \
             mock.patch("Scripts.native_runtime_integrity.create_http_session") as session:
            root = Path(directory)
            runtime = root / "output"
            for other in self.tools.keys() - {name}:
                (root / Path(other).name).write_bytes(other.encode())
            get = session.return_value.__enter__.return_value.get
            response = get.return_value.__enter__.return_value
            response.status_code = 200
            response.iter_content.return_value = [name[:10].encode(), name[10:].encode()]
            ensure_desktop_tools(runtime, backend_url="https://backend.example/test/")
            ensure_desktop_tools(runtime)
            get.assert_called_once_with("https://backend.example/test/download/Tool/Winrar/winrar-x64-720sc.exe",
                                        stream=True, allow_redirects=False, timeout=(10, 90))
            for relative in self.tools:
                self.assertEqual((runtime / relative).read_bytes(), relative.encode())
            self.assertFalse(list(root.glob("*.part")))

    def test_bad_download_never_enters_cache_or_package(self):
        first = next(iter(self.tools))
        content = first.encode()
        with tempfile.TemporaryDirectory() as directory, mock.patch.dict(os.environ, {"COLORVISION_DESKTOP_TOOLS": directory}), \
             mock.patch("Scripts.native_runtime_integrity.create_http_session") as session:
            root = Path(directory)
            response = session.return_value.__enter__.return_value.get.return_value.__enter__.return_value
            for status, payload, reason in [(404, b"", "HTTP 404"), (302, b"", "HTTP 302"),
                                            (200, content + b"x", "exceeds"), (200, content[:-1], "size"),
                                            (200, b"x" * len(content), "SHA-256 mismatch")]:
                with self.subTest(status=status, reason=reason):
                    response.status_code = status
                    response.iter_content.return_value = [payload]
                    with self.assertRaisesRegex(ValueError, reason):
                        ensure_desktop_tools(root / "output", backend_url="https://backend.example")
                    self.assertEqual(list(root.iterdir()), [])


class NativeRuntimeIntegrityTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        self.runtime = self.root / "runtime"
        self.package = self.root / "cache/opencvsharp4.runtime.win/4.99.0"
        self.relative = NATIVE_PREFIX + "OpenCvSharpExtern.dll"
        source = self.package / self.relative
        source.parent.mkdir(parents=True)
        source.write_bytes(b"valid-native")
        assets = {
            "packageFolders": {str(self.root / "cache"): {}},
            "libraries": {"OpenCvSharp4.runtime.win/4.99.0": {"path": "opencvsharp4.runtime.win/4.99.0"}},
            "targets": {"net10.0-windows": {"OpenCvSharp4.runtime.win/4.99.0": {
                "runtimeTargets": {self.relative: {"assetType": "native", "rid": "win-x64"}},
            }}},
        }
        self.assets = self.root / "ColorVision/obj/project.assets.json"
        self.assets.parent.mkdir(parents=True)
        self.assets.write_text(json.dumps(assets), encoding="utf-8")
        props = self.root / "packages/OpenCV.Release.x64.props"
        props.parent.mkdir(parents=True)
        props.write_text('''<Project xmlns="http://schemas.microsoft.com/developer/msbuild/2003">
<PropertyGroup><OpenCVRoot>$(MSBuildThisFileDirectory)opencv\\</OpenCVRoot>
<OpenCVBinDir>$(OpenCVRoot)x64\\vc18\\bin\\</OpenCVBinDir><OpenCVVersion>4990</OpenCVVersion></PropertyGroup>
<ItemGroup><OpenCVRuntimeDll Include="$(OpenCVBinDir)opencv_videoio_ffmpeg$(OpenCVVersion)_64.dll" /></ItemGroup>
</Project>''', encoding="utf-8")
        local = self.root / "packages/opencv/x64/vc18/bin/opencv_videoio_ffmpeg4990_64.dll"
        local.parent.mkdir(parents=True)
        local.write_bytes(b"valid-ffmpeg")

    def test_resolves_actual_nuget_version_and_cpp_property_sheet(self):
        for family, version in (("OpenCvSharp4", "4.99.0"), ("OpenCvSharp5", "5.99.0")):
            with self.subTest(family=family):
                package_key = f"{family}.runtime.win/{version}"
                package_path = package_key.lower()
                package = self.root / "cache" / package_path
                source = package / self.relative
                source.parent.mkdir(parents=True, exist_ok=True)
                source.write_bytes(b"valid-native")
                assets = json.loads(self.assets.read_text(encoding="utf-8"))
                contents = next(iter(assets["targets"]["net10.0-windows"].values()))
                assets["libraries"] = {package_key: {"path": package_path}}
                assets["targets"]["net10.0-windows"] = {package_key: contents}
                self.assets.write_text(json.dumps(assets), encoding="utf-8")
                sources = resolve_native_sources(self.root)
                self.assertEqual(sources[self.relative], source)
                self.assertIn(NATIVE_PREFIX + "opencv_videoio_ffmpeg4990_64.dll", sources)

    def test_mixed_opencvsharp_runtime_families_are_rejected(self):
        assets = json.loads(self.assets.read_text(encoding="utf-8"))
        package_key = "OpenCvSharp5.runtime.win/5.99.0"
        package_path = package_key.lower()
        source = self.root / "cache" / package_path / self.relative
        source.parent.mkdir(parents=True)
        source.write_bytes(b"different-native")
        assets["libraries"][package_key] = {"path": package_path}
        assets["targets"]["net10.0-windows"][package_key] = {
            "runtimeTargets": {self.relative: {"assetType": "native", "rid": "win-x64"}},
        }
        self.assets.write_text(json.dumps(assets), encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "Conflicting resolved native dependencies"):
            resolve_native_sources(self.root)

    def test_shared_ffmpeg_requires_identical_contents(self):
        relative = NATIVE_PREFIX + "opencv_videoio_ffmpeg4990_64.dll"
        source = self.package / relative
        assets = json.loads(self.assets.read_text(encoding="utf-8"))
        contents = next(iter(assets["targets"]["net10.0-windows"].values()))
        contents["runtimeTargets"][relative] = {"assetType": "native", "rid": "win-x64"}
        self.assets.write_text(json.dumps(assets), encoding="utf-8")
        source.write_bytes(b"valid-ffmpeg")
        self.assertEqual(resolve_native_sources(self.root)[relative], source)
        source.write_bytes(b"other-ffmpeg")
        with self.assertRaisesRegex(ValueError, "Conflicting native runtime source"):
            resolve_native_sources(self.root)

    def test_same_size_and_timestamp_corruption_is_repaired_by_content(self):
        sources = resolve_native_sources(self.root)
        for relative, source in sources.items():
            target = self.runtime / relative
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(b"!" * source.stat().st_size)
            os.utime(target, ns=(source.stat().st_atime_ns, source.stat().st_mtime_ns))
        with self.assertRaisesRegex(ValueError, "differs"):
            ensure_native_runtime_integrity(self.root, self.runtime)
        expected = ensure_native_runtime_integrity(self.root, self.runtime, repair=True)
        self.assertEqual(ensure_native_runtime_integrity(self.root, self.runtime), expected)
        for relative, source in sources.items():
            self.assertEqual((self.runtime / relative).read_bytes(), source.read_bytes())

    def test_good_files_are_not_rewritten(self):
        ensure_native_runtime_integrity(self.root, self.runtime, repair=True)
        with mock.patch("Scripts.native_runtime_integrity.shutil.copy2") as copy:
            ensure_native_runtime_integrity(self.root, self.runtime, repair=True)
        copy.assert_not_called()

    def test_missing_source_stops_before_any_repair(self):
        sources = resolve_native_sources(self.root)
        list(sources.values())[-1].unlink()
        with mock.patch("Scripts.native_runtime_integrity.shutil.copy2") as copy:
            with self.assertRaises(FileNotFoundError):
                ensure_native_runtime_integrity(self.root, self.runtime, repair=True)
        copy.assert_not_called()

    def test_failed_copy_cannot_replace_existing_destination(self):
        target = self.runtime / self.relative
        target.parent.mkdir(parents=True)
        target.write_bytes(b"old")
        def corrupt_copy(source, destination):
            Path(destination).write_bytes(b"bad-copy")
        with mock.patch("Scripts.native_runtime_integrity.shutil.copy2", side_effect=corrupt_copy):
            with self.assertRaisesRegex(ValueError, "copy verification failed"):
                ensure_native_runtime_integrity(self.root, self.runtime, repair=True)
        self.assertEqual(target.read_bytes(), b"old")
        self.assertEqual(list(target.parent.glob("*.repair-*")), [])

    def test_unresolved_assets_stop_validation(self):
        self.assets.write_text('{"targets": {}, "libraries": {}, "packageFolders": {}}', encoding="utf-8")
        with self.assertRaisesRegex(ValueError, "not resolved"):
            ensure_native_runtime_integrity(self.root, self.runtime, repair=True)

    def test_archive_corruption_and_missing_full_runtime_are_rejected(self):
        archive = self.root / "update.cvx"
        expected = {self.relative: hashlib.sha256(b"valid").hexdigest()}
        with zipfile.ZipFile(archive, "w") as z:
            z.writestr(self.relative, b"wrong")
        with self.assertRaisesRegex(ValueError, "differs"):
            validate_native_archive(archive, expected, require_all=False)
        with zipfile.ZipFile(archive, "w") as z:
            z.writestr("app.dll", b"app")
        validate_native_archive(archive, expected, require_all=False)
        with self.assertRaisesRegex(ValueError, "missing"):
            validate_native_archive(archive, expected, require_all=True)


if __name__ == "__main__":
    unittest.main()
