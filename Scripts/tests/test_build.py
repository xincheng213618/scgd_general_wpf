import hashlib
import json
import subprocess
import tempfile
import unittest
from pathlib import Path
from unittest import mock

from Scripts import build
from Scripts.build import (
    RemoteUploadSettings,
    ensure_runtime_copy_integrity,
    get_installer_for_version,
    publish_primary_release,
    rebuild_project,
    validate_installer_runtime_dlls,
    validate_installer_shortcut_icons,
    validate_runtime_copy_integrity,
)
from Scripts.service_host_runtime import REQUIRED_SERVICE_HOST_RUNTIME_PATHS
from Scripts.operations_watchdog_runtime import REQUIRED_OPERATIONS_WATCHDOG_RUNTIME_PATHS
from Scripts.optional_camera_runtimes import OptionalCameraRuntime
from Scripts.verify_release import ReleaseVerificationError


class InstallerRuntimeValidationTests(unittest.TestCase):
    def test_launcher_shortcuts_follow_executable_icon_after_incremental_update(self) -> None:
        aip = self.root / "ColorVision.aip"
        for shortcut_directory in ("SHORTCUTDIR", "DesktopFolder"):
            with self.subTest(directory=shortcut_directory):
                rows = f'''<DOCUMENT>
<ROW Shortcut="ColorVision" Directory_="{shortcut_directory}" Target="[#ColorVision.exe]" />
<ROW Shortcut="OtherTool" Directory_="{shortcut_directory}" Target="[#Tool.exe]" Icon_="Tool.ico" />
<ROW Property="ARPPRODUCTICON" Value="ColorVision_1.exe" />
</DOCUMENT>'''
                aip.write_text(rows, encoding="utf-8")
                validate_installer_shortcut_icons(aip)
                aip.write_text(rows.replace('Shortcut="ColorVision"', 'Shortcut="ColorVision" Icon_="ColorVision_1.exe"'), encoding="utf-8")
                with self.assertRaisesRegex(ValueError, "default icon"):
                    validate_installer_shortcut_icons(aip)

    def test_help_sync_failure_stops_release_before_msbuild(self) -> None:
        with mock.patch("Scripts.build.subprocess.run", side_effect=subprocess.CalledProcessError(1, "node")) as run:
            self.assertFalse(rebuild_project(Path("msbuild"), self.root / "build.sln", Path("installer"), Path("app.aip")))
        run.assert_called_once_with(["node", "docs/.vitepress/scripts/algorithm-help.mjs", "generate"], cwd=self.root, check=True)

    def test_native_integrity_failure_prevents_installer_build(self) -> None:
        with mock.patch("Scripts.build.subprocess.run") as run, \
             mock.patch("Scripts.build.ensure_runtime_copy_integrity", return_value=True), \
             mock.patch("Scripts.build.ensure_native_runtime_integrity", side_effect=ValueError("damaged native")), \
             mock.patch("Scripts.build.validate_installer_runtime_dlls") as installer_check:
            self.assertFalse(rebuild_project(Path("msbuild"), Path("repo/build.sln"), Path("installer"), Path("app.aip")))
        self.assertEqual([call.args[0][0] for call in run.call_args_list], ["node", "msbuild"])
        installer_check.assert_not_called()

    def test_missing_help_directory_prevents_installer_build(self) -> None:
        help_path = "Assets/Help/algorithms/example.html"
        source = self.root / "UI" / "ColorVision.UI.Desktop" / help_path
        source.parent.mkdir(parents=True)
        source.write_text("help", encoding="utf-8")
        aip = self._write_aip(REQUIRED_SERVICE_HOST_RUNTIME_PATHS)
        runtime = self.root / "ColorVision" / "bin" / "x64" / "Release" / "net10.0-windows"
        runtime.mkdir(parents=True)

        with mock.patch("Scripts.build.subprocess.run") as run, \
             mock.patch("Scripts.build.ensure_runtime_copy_integrity", return_value=True), \
             mock.patch("Scripts.build.ensure_native_runtime_integrity"), \
             mock.patch("Scripts.build.validate_installer_runtime_dlls", return_value=True), \
             mock.patch("Scripts.build.ensure_desktop_tools", return_value={}), \
             mock.patch("Scripts.build.validate_basic_template_runtime"), \
             mock.patch("builtins.print") as report:
            self.assertFalse(rebuild_project(Path("msbuild"), self.root / "build.sln", Path("installer"), aip))

        self.assertEqual([call.args[0][0] for call in run.call_args_list], ["node", "msbuild"])
        report.assert_any_call(f"Installer delivery check failed: Advanced Installer does not include desktop help assets: {help_path}")

    def test_missing_external_tool_mapping_stops_before_installer(self):
        with mock.patch("Scripts.build.subprocess.run") as run, \
             mock.patch("Scripts.build.ensure_runtime_copy_integrity", return_value=True), \
             mock.patch("Scripts.build.ensure_native_runtime_integrity"), \
             mock.patch("Scripts.build.validate_installer_runtime_dlls", return_value=True), \
             mock.patch("Scripts.build.ensure_desktop_tools", return_value={"Assets/Tool/tool.exe": "hash"}), \
             mock.patch("Scripts.build.collect_installer_shared_files", return_value=set()), \
             mock.patch("builtins.print") as report:
            aip = self._write_aip(REQUIRED_SERVICE_HOST_RUNTIME_PATHS)
            self.assertFalse(rebuild_project(Path("msbuild"), self.root / "build.sln", Path("installer"), aip))
        self.assertEqual([call.args[0][0] for call in run.call_args_list], ["node", "msbuild"])
        report.assert_any_call("Installer delivery check failed: Advanced Installer does not include desktop tools: Assets/Tool/tool.exe")

    def test_installer_repairs_stale_help_even_when_file_is_mapped_and_same_size(self) -> None:
        relative = "Assets/Help/algorithms.example.md"
        source = self.root / "UI" / "ColorVision.UI.Desktop" / relative
        runtime = self.runtime_directory / relative
        source.parent.mkdir(parents=True)
        runtime.parent.mkdir(parents=True)
        source.write_bytes(b"new")
        runtime.write_bytes(b"old")
        build.ensure_installer_help_assets(self.root, self.runtime_directory, {relative})
        self.assertEqual(runtime.read_bytes(), b"new")

    def setUp(self) -> None:
        self._temp_directory = tempfile.TemporaryDirectory(prefix="build-installer-tests-")
        self.root = Path(self._temp_directory.name)
        self.runtime_directory = self.root / "runtime"
        self.runtime_directory.mkdir()
        (self.runtime_directory / "ColorVision.UI.dll").write_bytes(b"runtime")
        for relative_path in (*REQUIRED_SERVICE_HOST_RUNTIME_PATHS, *REQUIRED_OPERATIONS_WATCHDOG_RUNTIME_PATHS):
            path = self.runtime_directory / relative_path
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(b"service-host")

    def tearDown(self) -> None:
        self._temp_directory.cleanup()

    def test_accepts_complete_runtime_and_installer_mapping(self) -> None:
        aip_path = self._write_aip(REQUIRED_SERVICE_HOST_RUNTIME_PATHS)

        self.assertTrue(validate_installer_runtime_dlls(self.runtime_directory, aip_path, report=lambda _: None))

    def test_rejects_service_host_file_missing_from_installer_mapping(self) -> None:
        aip_path = self._write_aip(REQUIRED_SERVICE_HOST_RUNTIME_PATHS[:-1])

        self.assertFalse(validate_installer_runtime_dlls(self.runtime_directory, aip_path, report=lambda _: None))

    def test_rejects_service_host_management_dependency_missing_from_installer_mapping(self) -> None:
        missing_path = "ServiceHost/System.Management.dll"
        aip_path = self._write_aip(tuple(
            path for path in REQUIRED_SERVICE_HOST_RUNTIME_PATHS if path != missing_path
        ))

        self.assertFalse(validate_installer_runtime_dlls(self.runtime_directory, aip_path, report=lambda _: None))

    def test_rejects_incomplete_service_host_build_output(self) -> None:
        (self.runtime_directory / REQUIRED_SERVICE_HOST_RUNTIME_PATHS[0]).unlink()
        aip_path = self._write_aip(REQUIRED_SERVICE_HOST_RUNTIME_PATHS)

        self.assertFalse(validate_installer_runtime_dlls(self.runtime_directory, aip_path, report=lambda _: None))

    def test_rejects_incomplete_watchdog_build_output(self) -> None:
        (self.runtime_directory / REQUIRED_OPERATIONS_WATCHDOG_RUNTIME_PATHS[0]).unlink()
        aip_path = self._write_aip(REQUIRED_SERVICE_HOST_RUNTIME_PATHS)
        self.assertFalse(validate_installer_runtime_dlls(self.runtime_directory, aip_path, report=lambda _: None))

    def test_rejects_native_runtime_dll_missing_from_installer_mapping(self) -> None:
        native_relative_path = "runtimes/win-x64/native/opencv_core4140.dll"
        native_path = self.runtime_directory / native_relative_path
        native_path.parent.mkdir(parents=True)
        native_path.write_bytes(b"opencv")
        aip_path = self._write_aip(REQUIRED_SERVICE_HOST_RUNTIME_PATHS)

        self.assertFalse(validate_installer_runtime_dlls(self.runtime_directory, aip_path, report=lambda _: None))

    def test_accepts_native_runtime_dll_in_installer_mapping(self) -> None:
        native_relative_path = "runtimes/win-x64/native/opencv_core4140.dll"
        native_path = self.runtime_directory / native_relative_path
        native_path.parent.mkdir(parents=True)
        native_path.write_bytes(b"opencv")
        aip_path = self._write_aip(REQUIRED_SERVICE_HOST_RUNTIME_PATHS, (native_relative_path,))

        self.assertTrue(validate_installer_runtime_dlls(self.runtime_directory, aip_path, report=lambda _: None))

    def test_optional_camera_dll_can_exist_in_build_output_but_not_in_installer(self) -> None:
        native_relative_path = "runtimes/win-x64/native/toupcam.dll"
        native_path = self.runtime_directory / native_relative_path
        native_path.parent.mkdir(parents=True)
        native_path.write_bytes(b"optional camera")

        aip_path = self._write_aip(REQUIRED_SERVICE_HOST_RUNTIME_PATHS)
        self.assertTrue(validate_installer_runtime_dlls(self.runtime_directory, aip_path, report=lambda _: None))

        aip_path = self._write_aip(REQUIRED_SERVICE_HOST_RUNTIME_PATHS, (native_relative_path,))
        report = mock.Mock()
        self.assertFalse(validate_installer_runtime_dlls(self.runtime_directory, aip_path, report=report))
        report.assert_called_with("Advanced Installer includes on-demand camera DLLs: toupcam.dll")

    def test_installer_excludes_retired_desktop_files(self) -> None:
        retired_runtime = "runtimes/win-x64/native/pthreadVC2.dll"
        stale_copy = self.runtime_directory / retired_runtime
        stale_copy.parent.mkdir(parents=True)
        stale_copy.write_bytes(b"retired runtime")
        aip_path = self._write_aip(REQUIRED_SERVICE_HOST_RUNTIME_PATHS)
        self.assertTrue(validate_installer_runtime_dlls(self.runtime_directory, aip_path, report=lambda _: None))

        aip_path = self._write_aip(REQUIRED_SERVICE_HOST_RUNTIME_PATHS, (
            retired_runtime,
            "Tools/Spectrum/zadig-2.4.exe",
            "Tools/Spectrum/Zadig-NOTICE.txt",
        ))
        report = mock.Mock()

        self.assertFalse(validate_installer_runtime_dlls(self.runtime_directory, aip_path, report=report))
        report.assert_called_with(
            "Advanced Installer includes retired desktop files: "
            "runtimes/win-x64/native/pthreadvc2.dll, "
            "tools/spectrum/zadig-2.4.exe, tools/spectrum/zadig-notice.txt"
        )

    def test_runtime_copy_integrity_rejects_a_mismatched_dll(self) -> None:
        solution_root = self.root / "source"
        project_output = solution_root / "Module" / "bin" / "Module.dll"
        project_output.parent.mkdir(parents=True)
        project_output.write_bytes(b"valid module")
        runtime_output = self.runtime_directory / "Module.dll"
        runtime_output.write_bytes(b"corrupt module")

        self.assertFalse(validate_runtime_copy_integrity(
            solution_root,
            self.runtime_directory,
            project_outputs=(("Module/bin/Module.dll", "Module.dll"),),
            report=lambda _: None,
        ))

    def test_runtime_copy_integrity_accepts_an_exact_copy(self) -> None:
        solution_root = self.root / "source"
        project_output = solution_root / "Module" / "bin" / "Module.dll"
        project_output.parent.mkdir(parents=True)
        project_output.write_bytes(b"valid module")
        runtime_output = self.runtime_directory / "Module.dll"
        runtime_output.write_bytes(project_output.read_bytes())

        self.assertTrue(validate_runtime_copy_integrity(
            solution_root,
            self.runtime_directory,
            project_outputs=(("Module/bin/Module.dll", "Module.dll"),),
            report=lambda _: None,
        ))

    def test_runtime_copy_integrity_repairs_a_mismatched_dll(self) -> None:
        solution_root = self.root / "source"
        project_output = solution_root / "Module" / "bin" / "Module.dll"
        project_output.parent.mkdir(parents=True)
        project_output.write_bytes(b"valid module")
        runtime_output = self.runtime_directory / "Module.dll"
        runtime_output.write_bytes(b"corrupt module")

        self.assertTrue(ensure_runtime_copy_integrity(
            solution_root,
            self.runtime_directory,
            project_outputs=(("Module/bin/Module.dll", "Module.dll"),),
            report=lambda _: None,
        ))
        self.assertEqual(runtime_output.read_bytes(), project_output.read_bytes())

    def test_runtime_copy_integrity_repairs_a_missing_dll(self) -> None:
        solution_root = self.root / "source"
        project_output = solution_root / "Module" / "bin" / "Module.dll"
        project_output.parent.mkdir(parents=True)
        project_output.write_bytes(b"valid module")
        runtime_output = self.runtime_directory / "Module.dll"

        self.assertTrue(ensure_runtime_copy_integrity(
            solution_root,
            self.runtime_directory,
            project_outputs=(("Module/bin/Module.dll", "Module.dll"),),
            report=lambda _: None,
        ))
        self.assertEqual(runtime_output.read_bytes(), project_output.read_bytes())

    def _write_aip(self, service_host_paths: tuple[str, ...], additional_paths: tuple[str, ...] = ()) -> Path:
        source_paths = [
            "C:\\build\\ColorVision.UI.dll",
            *[f"C:\\build\\{path}" for path in service_host_paths],
            *[f"C:\\build\\{path}" for path in REQUIRED_OPERATIONS_WATCHDOG_RUNTIME_PATHS],
            *[f"C:\\build\\{path}" for path in additional_paths],
        ]
        rows = "".join(f'<ROW SourcePath="{path}" />' for path in source_paths)
        aip_path = self.root / "ColorVision.aip"
        aip_path.write_text(f"<DOCUMENT>{rows}</DOCUMENT>", encoding="utf-8")
        return aip_path


class PrimaryReleasePublishTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp_directory = tempfile.TemporaryDirectory(prefix="build-publish-tests-")
        self.root = Path(self._temp_directory.name)
        self.installer = self.root / "ColorVision-1.2.3.4.exe"
        self.installer.write_bytes(b"installer")
        self.changelog = self.root / "CHANGELOG.md"
        self.changelog.write_text("## 1.2.3.4\n- release", encoding="utf-8")
        self.runtime = self.root / "runtime"
        self.runtime.mkdir()
        (self.runtime / "ColorVision.UI.dll").write_bytes(b"host")
        self.aip = self.root / "ColorVision.aip"
        self.aip.write_text('''<DOCUMENT>
<COMPONENT cid="caphyon.advinst.msicomp.MsiDirsComponent">
  <ROW Directory="APPDIR" Directory_Parent="TARGETDIR" DefaultDir="APPDIR:." />
</COMPONENT>
<COMPONENT cid="caphyon.advinst.msicomp.MsiCompsComponent">
  <ROW Component="Host" Directory_="APPDIR" />
</COMPONENT>
<COMPONENT cid="caphyon.advinst.msicomp.MsiFilesComponent">
  <ROW File="Host" Component_="Host" FileName="ColorVision.UI.dll" SourcePath="runtime/ColorVision.UI.dll" />
</COMPONENT>
</DOCUMENT>''', encoding="utf-8")
        self.settings = RemoteUploadSettings(
            base_url="http://example.test:9998",
            folder_name="ColorVision",
            username="user",
            password="password",
        )
        runtime_source = self.root / "toupcam.dll"
        runtime_payload = b"optional camera"
        runtime_source.write_bytes(runtime_payload)
        digest = hashlib.sha256(runtime_payload).hexdigest()
        self.camera_runtime = OptionalCameraRuntime(runtime_source, f"Tool/CameraRuntime/TOUP_USB/{digest}", digest, len(runtime_payload))
        self.incremental_zip = self.root / "ColorVision-Update-[1.2.3.4].cvx"
        self.incremental_zip.write_bytes(b"incremental update")
        download_verification = mock.patch("Scripts.build.verify_remote_size", return_value="123 bytes")
        self.verify_download = download_verification.start()
        self.addCleanup(download_verification.stop)

    def tearDown(self) -> None:
        self._temp_directory.cleanup()

    def test_verifies_both_packages_before_publishing_release_metadata(self) -> None:
        events: list[tuple[str, str]] = []

        def upload_file(path, _settings):
            events.append(("file", Path(path).name))
            if Path(path) == self.camera_runtime.source_path:
                self.assertEqual(self.camera_runtime.remote_folder, _settings.folder_name)
            if Path(path) == self.incremental_zip:
                self.assertEqual("ColorVision/Update", _settings.folder_name)
                self.assertEqual(self.settings.base_url, _settings.base_url)
                self.assertEqual(self.settings.username, _settings.username)
                self.assertEqual(self.settings.password, _settings.password)
            return True

        def verify_download(base_url, endpoint, path):
            self.assertEqual(self.settings.base_url, base_url)
            folder = "releases" if path == self.installer else "updates"
            self.assertEqual(f"/api/app/{folder}/1.2.3.4/download", endpoint)
            events.append(("verify", path.name))
            return "123 bytes"

        self.verify_download.side_effect = verify_download

        def upload_content(content, remote_filename, _settings):
            if remote_filename.endswith(".json"):
                manifest = json.loads(content)
                self.assertEqual("1.2.3.4", manifest["host_version"])
                self.assertEqual(["ColorVision.UI.dll"], manifest["shared_files"])
                self.assertEqual("Tool/PluginKit/shared-files/1.2.3.4", _settings.folder_name)
                events.append(("manifest", remote_filename))
                return True
            events.append(("content", f"{remote_filename}:{content}"))
            return True

        with mock.patch("Scripts.build.backend_fetch_latest_version", return_value="1.2.3.3"):
            result = publish_primary_release(
                "1.2.3.4",
                self.installer,
                self.changelog,
                self.settings,
                runtime_directory=self.runtime,
                aip_path=self.aip,
                camera_runtimes=(self.camera_runtime,),
                incremental_zip=self.incremental_zip,
                upload_func=upload_file,
                upload_content_func=upload_content,
            )

        self.assertTrue(result)
        self.assertEqual(
            [
                ("file", "toupcam.dll"),
                ("file", "ColorVision-1.2.3.4.exe"),
                ("file", "ColorVision-Update-[1.2.3.4].cvx"),
                ("verify", "ColorVision-1.2.3.4.exe"),
                ("verify", "ColorVision-Update-[1.2.3.4].cvx"),
                ("file", "CHANGELOG.md"),
                ("manifest", "net10.0-windows-x64.json"),
                ("content", "LATEST_RELEASE:1.2.3.4"),
            ],
            events,
        )

    def test_incremental_upload_failure_does_not_publish_release_metadata(self) -> None:
        upload = mock.Mock(side_effect=[True, False])
        upload_content = mock.Mock()
        with mock.patch("Scripts.build.backend_fetch_latest_version", return_value="1.2.3.3"):
            published = publish_primary_release(
                "1.2.3.4", self.installer, self.changelog, self.settings,
                runtime_directory=self.runtime, aip_path=self.aip, incremental_zip=self.incremental_zip,
                upload_func=upload, upload_content_func=upload_content,
            )

        self.assertFalse(published)
        self.assertEqual([self.installer, self.incremental_zip], [call.args[0] for call in upload.call_args_list])
        self.verify_download.assert_not_called()
        upload_content.assert_not_called()

    def test_unreachable_incremental_package_does_not_publish_release_metadata(self) -> None:
        upload = mock.Mock(return_value=True)
        upload_content = mock.Mock()
        self.verify_download.side_effect = ["123 bytes", ReleaseVerificationError("update returned HTTP 404")]
        with mock.patch("Scripts.build.backend_fetch_latest_version", return_value="1.2.3.3"):
            published = publish_primary_release(
                "1.2.3.4", self.installer, self.changelog, self.settings,
                runtime_directory=self.runtime, aip_path=self.aip, incremental_zip=self.incremental_zip,
                upload_func=upload, upload_content_func=upload_content,
            )

        self.assertFalse(published)
        self.assertEqual([self.installer, self.incremental_zip], [call.args[0] for call in upload.call_args_list])
        self.assertEqual(2, self.verify_download.call_count)
        upload_content.assert_not_called()

    def test_optional_camera_upload_failure_blocks_primary_release(self) -> None:
        upload = mock.Mock(return_value=False)
        upload_content = mock.Mock()
        with mock.patch("Scripts.build.backend_fetch_latest_version", return_value="1.2.3.3"):
            result = publish_primary_release(
                "1.2.3.4", self.installer, self.changelog, self.settings,
                runtime_directory=self.runtime, aip_path=self.aip,
                camera_runtimes=(self.camera_runtime,), upload_func=upload, upload_content_func=upload_content,
            )
        self.assertFalse(result)
        self.assertEqual([self.camera_runtime.source_path], [call.args[0] for call in upload.call_args_list])
        upload_content.assert_not_called()

    def test_optional_camera_checksum_mismatch_blocks_all_uploads(self) -> None:
        self.camera_runtime.source_path.write_bytes(b"corrupt camera!")
        upload = mock.Mock()
        upload_content = mock.Mock()
        with mock.patch("Scripts.build.backend_fetch_latest_version", return_value="1.2.3.3"):
            result = publish_primary_release(
                "1.2.3.4", self.installer, self.changelog, self.settings,
                runtime_directory=self.runtime, aip_path=self.aip,
                camera_runtimes=(self.camera_runtime,), upload_func=upload, upload_content_func=upload_content,
            )
        self.assertFalse(result)
        upload.assert_not_called()
        upload_content.assert_not_called()

    def test_changelog_failure_does_not_publish_latest_release(self) -> None:
        uploaded_content = mock.Mock(return_value=True)

        def upload_file(path, _settings):
            return Path(path).name != "CHANGELOG.md"

        with mock.patch("Scripts.build.backend_fetch_latest_version", return_value="1.2.3.3"):
            result = publish_primary_release(
                "1.2.3.4",
                self.installer,
                self.changelog,
                self.settings,
                runtime_directory=self.runtime,
                aip_path=self.aip,
                upload_func=upload_file,
                upload_content_func=uploaded_content,
            )

        self.assertFalse(result)
        uploaded_content.assert_not_called()

    def test_manifest_failure_does_not_publish_latest_release(self) -> None:
        uploaded_content = mock.Mock(return_value=False)
        with mock.patch("Scripts.build.backend_fetch_latest_version", return_value="1.2.3.3"):
            result = publish_primary_release(
                "1.2.3.4", self.installer, self.changelog, self.settings,
                runtime_directory=self.runtime, aip_path=self.aip,
                upload_func=mock.Mock(return_value=True), upload_content_func=uploaded_content,
            )
        self.assertFalse(result)
        self.assertEqual(["net10.0-windows-x64.json"], [call.args[1] for call in uploaded_content.call_args_list])

    def test_manifest_excludes_files_not_proven_in_both_installer_and_zip(self) -> None:
        (self.runtime / "NotInstalled.dll").write_bytes(b"host output only")
        (self.runtime / "ColorVisionServiceHost.exe").write_bytes(b"not shipped at root in zip")
        aip_text = self.aip.read_text(encoding="utf-8")
        aip_text = aip_text.replace(
            '<ROW File="Host" Component_="Host" FileName="ColorVision.UI.dll" SourcePath="runtime/ColorVision.UI.dll" />',
            '<ROW File="Host" Component_="Host" FileName="ColorVision.UI.dll" SourcePath="runtime/ColorVision.UI.dll" />'
            '<ROW File="Service" Component_="Host" FileName="ColorVisionServiceHost.exe" SourcePath="runtime/ColorVisionServiceHost.exe" />',
        )
        self.aip.write_text(aip_text, encoding="utf-8")
        uploaded_content = mock.Mock(return_value=True)
        with mock.patch("Scripts.build.backend_fetch_latest_version", return_value="1.2.3.3"):
            result = publish_primary_release(
                "1.2.3.4", self.installer, self.changelog, self.settings,
                runtime_directory=self.runtime, aip_path=self.aip,
                upload_func=mock.Mock(return_value=True), upload_content_func=uploaded_content,
            )
        self.assertTrue(result)
        manifest = json.loads(uploaded_content.call_args_list[0].args[0])
        self.assertEqual(["ColorVision.UI.dll"], manifest["shared_files"])


class InstallerSelectionTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp_directory = tempfile.TemporaryDirectory(prefix="build-selection-tests-")
        self.root = Path(self._temp_directory.name)

    def tearDown(self) -> None:
        self._temp_directory.cleanup()

    def test_selects_installer_matching_built_file_version_instead_of_highest_version(self) -> None:
        expected_installer = self.root / "ColorVision-1.2.3.4.exe"
        expected_installer.write_bytes(b"current build")
        (self.root / "ColorVision-9.9.9.9.exe").write_bytes(b"stale higher version")

        selected = get_installer_for_version(self.root, "1.2.3.4")

        self.assertEqual(expected_installer, selected)

    def test_rejects_directory_without_installer_matching_built_file_version(self) -> None:
        (self.root / "ColorVision-9.9.9.9.exe").write_bytes(b"stale higher version")

        selected = get_installer_for_version(self.root, "1.2.3.4")

        self.assertIsNone(selected)

    def test_rejects_ambiguous_installers_for_built_file_version(self) -> None:
        (self.root / "ColorVision-1.2.3.4.exe").write_bytes(b"exe")
        (self.root / "ColorVision-1.2.3.4.msi").write_bytes(b"msi")

        selected = get_installer_for_version(self.root, "1.2.3.4")

        self.assertIsNone(selected)


class LocalReleaseCleanupTests(unittest.TestCase):
    def setUp(self) -> None:
        temp_directory = tempfile.TemporaryDirectory(prefix="build-cleanup-tests-")
        self.addCleanup(temp_directory.cleanup)
        self.root = Path(temp_directory.name)
        self.history = self.root / "History"
        self.updates = self.history / "update"
        self.updates.mkdir(parents=True)
        self.setup_files = self.root / "Setup Files"
        self.setup_files.mkdir()
        self.version = "1.4.18.10"
        self.installer = self.setup_files / f"ColorVision-{self.version}.exe"
        self.full_zip = self.history / f"ColorVision-[{self.version}].zip"
        self.incremental = self.updates / f"ColorVision-Update-[{self.version}].cvx"
        for artifact in (self.installer, self.full_zip, self.incremental):
            artifact.touch()

    def test_cleanup_keeps_earliest_baseline_of_each_series(self) -> None:
        retained = (
            self.history / "ColorVision-[1.3.99.1].zip",
            self.history / "ColorVision-[1.4.17.1].zip",
            self.history / "ColorVision-[1.4.18.2].zip",
            self.history / "ColorVision-[1.4.18.11].zip",
            self.history / "notes.zip",
            self.updates / "ColorVision-Update-[1.4.18.11].cvx",
            self.updates / "other.cvx",
            self.setup_files / "ColorVision-1.4.18.9.exe",
        )
        redundant = (
            self.history / "ColorVision-[1.4.17.8].zip",
            self.history / "ColorVision-[1.4.18.9].zip",
            self.updates / "ColorVision-Update-[1.4.17.8].cvx",
        )
        for artifact in (*retained, *redundant):
            artifact.touch()
        nested_update = self.updates / "backup" / self.incremental.name
        nested_update.parent.mkdir()
        nested_update.touch()

        build.cleanup_local_release_artifacts(self.installer, self.full_zip, self.version)

        for artifact in (*retained, nested_update):
            self.assertTrue(artifact.is_file(), artifact.name)
        for artifact in (*redundant, self.installer, self.full_zip, self.incremental):
            self.assertFalse(artifact.exists(), artifact.name)

    def test_cleanup_keeps_first_zip_even_when_release_created_an_incremental(self) -> None:
        previous_baseline = self.history / "ColorVision-[1.4.17.1].zip"
        previous_baseline.touch()

        build.cleanup_local_release_artifacts(self.installer, self.full_zip, self.version)

        self.assertTrue(self.full_zip.is_file())
        self.assertTrue(previous_baseline.is_file())
        self.assertFalse(self.incremental.exists())

    def test_cleanup_warns_and_continues_when_an_artifact_is_locked(self) -> None:
        original_unlink = Path.unlink

        def unlink(path: Path, *, missing_ok: bool = False) -> None:
            if path == self.installer:
                raise PermissionError("installer is locked")
            original_unlink(path, missing_ok=missing_ok)

        with mock.patch.object(Path, "unlink", autospec=True, side_effect=unlink), \
             mock.patch("builtins.print") as report:
            build.cleanup_local_release_artifacts(self.installer, self.full_zip, self.version)

        report.assert_any_call(f"[cleanup] Warning: could not remove {self.installer}: installer is locked")
        self.assertTrue(self.installer.is_file())
        self.assertFalse(self.incremental.exists())

    def test_main_cleans_after_successful_verification_unless_retention_requested(self) -> None:
        for published, verified, keep_artifacts in (
            (False, 0, False),
            (True, 1, False),
            (True, 0, True),
            (True, 0, False),
        ):
            with self.subTest(published=published, verified=verified, keep_artifacts=keep_artifacts):
                args = ["build.py"]
                if keep_artifacts:
                    args.append("--keep-local-artifacts")
                project = build.ProjectConfig(
                    name="ColorVision",
                    msbuild_path=self.root / "msbuild.exe",
                    solution_path=self.root / "build.sln",
                    advanced_installer_path=self.root / "AdvancedInstaller.com",
                    aip_path=self.root / "ColorVision.aip",
                    setup_files_dir=self.setup_files,
                    changelog_src=self.root / "CHANGELOG.md",
                )
                events = mock.Mock()
                events.publish.return_value = published
                events.verify.return_value = verified
                with mock.patch("sys.argv", args), mock.patch.multiple(
                    build,
                    build_projects=mock.Mock(return_value={project.name: project}),
                    resolve_upload_base_url=mock.Mock(return_value="https://release.example"),
                    resolve_upload_credentials=mock.Mock(return_value=("user", "password")),
                    preflight_remote_upload=mock.Mock(return_value=True),
                    rebuild_project=mock.Mock(return_value=True),
                    get_file_version=mock.Mock(return_value=self.version),
                    read_version=mock.Mock(return_value=self.version),
                    verify_signature=mock.Mock(return_value="Valid"),
                    load_optional_camera_runtimes=mock.Mock(return_value=()),
                    build_update_packages=mock.Mock(return_value=(self.full_zip, self.incremental)),
                    publish_primary_release=events.publish,
                    verify_release=events.verify,
                    cleanup_local_release_artifacts=events.cleanup,
                ):
                    status = build.main()

                self.assertEqual(verified if published else 1, status)
                expected_calls = ["publish"]
                if published:
                    expected_calls.append("verify")
                    if verified == 0 and not keep_artifacts:
                        expected_calls.append("cleanup")
                        events.cleanup.assert_called_once_with(self.installer, self.full_zip, self.version)
                self.assertEqual(expected_calls, [call[0] for call in events.mock_calls])


if __name__ == "__main__":
    unittest.main()
