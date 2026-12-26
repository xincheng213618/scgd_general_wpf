import hashlib
import json
import tempfile
import unittest
import zipfile
from pathlib import Path
from unittest import mock

from requests.exceptions import ConnectionError, Timeout

from Scripts.package_cvxp import (
    DEFAULT_RETRY_COUNT,
    REPO_ROOT,
    ensure_default_shared_files_are_current,
    is_repository_package_project,
    load_shared_files_manifest,
    package_plugin,
    preflight_remote_upload,
    resolve_primary_dll_path,
    synchronize_manifest_version,
    upload_file,
    validate_plugin_manifest,
    verify_plugin_publication,
)


class PackageCvxManifestValidationTests(unittest.TestCase):
    def setUp(self) -> None:
        self._temp_directory = tempfile.TemporaryDirectory(prefix="package-cvxp-tests-")
        self.manifest_path = Path(self._temp_directory.name) / "manifest.json"

    def tearDown(self) -> None:
        self._temp_directory.cleanup()

    def test_valid_manifest_reports_identity(self) -> None:
        self._write_manifest({"id": "legacy.plugin", "name": "Legacy Plugin"})

        summary = validate_plugin_manifest(self.manifest_path)

        self.assertTrue(summary.manifest_present)
        self.assertEqual("legacy.plugin", summary.plugin_id)
        self.assertEqual("", summary.dll_path)

    def test_top_level_manifest_fields_match_runtime_case_insensitively(self) -> None:
        self._write_manifest({"Id": "LegacyPlugin", "DllPath": "LegacyPlugin.dll"})

        summary = validate_plugin_manifest(self.manifest_path)

        self.assertEqual("LegacyPlugin", summary.plugin_id)
        self.assertEqual("LegacyPlugin.dll", summary.dll_path)

    def test_manifest_version_is_updated_to_match_primary_dll(self) -> None:
        self._write_manifest({"id": "sample.plugin", "version": "1.1.7.53"})

        updated, previous_version = synchronize_manifest_version(self.manifest_path, "1.1.7.54")

        self.assertTrue(updated)
        self.assertEqual("1.1.7.53", previous_version)
        self.assertEqual("1.1.7.54", json.loads(self.manifest_path.read_text(encoding="utf-8"))["version"])

    def test_matching_manifest_version_is_not_rewritten(self) -> None:
        self._write_manifest({"id": "sample.plugin", "version": "1.1.7.54"})
        original_contents = self.manifest_path.read_bytes()

        updated, previous_version = synchronize_manifest_version(self.manifest_path, "1.1.7.54")

        self.assertFalse(updated)
        self.assertEqual("1.1.7.54", previous_version)
        self.assertEqual(original_contents, self.manifest_path.read_bytes())

    def test_manifest_identity_can_differ_from_project_and_dll_names(self) -> None:
        self._write_manifest({
            "id": "company.plugin",
            "name": "Company Plugin",
            "dllpath": "DifferentAssembly.dll",
        })

        summary = validate_plugin_manifest(self.manifest_path)

        self.assertEqual("company.plugin", summary.plugin_id)
        self.assertEqual("DifferentAssembly.dll", summary.dll_path)

    def test_manifest_id_cannot_be_a_path(self) -> None:
        self._write_manifest({"id": "../Other", "dllpath": "Plugin.dll"})

        with self.assertRaisesRegex(ValueError, "single 1-64 character directory name"):
            validate_plugin_manifest(self.manifest_path)

    def test_manifest_dll_path_cannot_escape_plugin_output(self) -> None:
        self._write_manifest({"id": "company.plugin", "dllpath": "../Host.dll"})

        with self.assertRaisesRegex(ValueError, "must stay inside the plugin directory"):
            validate_plugin_manifest(self.manifest_path)

    def test_package_root_uses_manifest_id_and_manifest_dll_resolves_independently(self) -> None:
        plugin_root = Path(self._temp_directory.name) / "plugin"
        output_dir = Path(self._temp_directory.name) / "output"
        plugin_root.mkdir()
        output_dir.mkdir()
        manifest_path = plugin_root / "manifest.json"
        manifest_path.write_text(json.dumps({
            "id": "company.plugin",
            "name": "Company Plugin",
            "dllpath": "DifferentAssembly.dll",
        }), encoding="utf-8")
        (output_dir / "DifferentAssembly.dll").write_bytes(b"plugin")

        summary = validate_plugin_manifest(manifest_path)
        primary_dll = resolve_primary_dll_path(output_dir, "ProjectName", summary)
        package_path = Path(self._temp_directory.name) / "company.plugin-1.0.cvxp"
        package_plugin(output_dir, plugin_root, set(), package_path, summary.plugin_id)

        self.assertEqual((output_dir / "DifferentAssembly.dll").resolve(), primary_dll)
        with zipfile.ZipFile(package_path) as archive:
            self.assertIn("company.plugin/manifest.json", archive.namelist())
            self.assertIn("company.plugin/DifferentAssembly.dll", archive.namelist())
            self.assertFalse(any(name.startswith("ProjectName/") for name in archive.namelist()))

    def test_project_owned_npoi_runtime_is_packaged_and_not_reported_as_stripped(self) -> None:
        plugin_root = Path(self._temp_directory.name) / "plugin"
        output_dir = Path(self._temp_directory.name) / "output"
        plugin_root.mkdir()
        output_dir.mkdir()
        (plugin_root / "manifest.json").write_text(json.dumps({
            "id": "ProjectARVRPro",
            "dllpath": "ProjectARVRPro.dll",
        }), encoding="utf-8")

        npoi_runtime_files = {
            "NPOI.Core.dll",
            "NPOI.OOXML.dll",
            "NPOI.OpenXml4Net.dll",
            "NPOI.OpenXmlFormats.dll",
        }
        for file_name in npoi_runtime_files | {"ProjectARVRPro.dll", "Host.Shared.dll"}:
            (output_dir / file_name).write_bytes(file_name.encode("ascii"))

        package_path = Path(self._temp_directory.name) / "ProjectARVRPro.cvxp"
        package_plugin(output_dir, plugin_root, {"Host.Shared.dll"}, package_path, "ProjectARVRPro")

        with zipfile.ZipFile(package_path) as archive:
            entries = set(archive.namelist())
            stripped_files = set(json.loads(archive.read("ProjectARVRPro/stripped_files.json")))

        self.assertEqual({"Host.Shared.dll"}, stripped_files)
        for file_name in npoi_runtime_files:
            self.assertIn(f"ProjectARVRPro/{file_name}", entries)
            self.assertNotIn(file_name, stripped_files)

    def test_optional_camera_sdks_are_neither_packaged_nor_restored_from_host(self) -> None:
        root = Path(self._temp_directory.name)
        output = root / "output"
        optional = {"NNcam.DLL", "runtimes/win-x64/native/toupcam.dll", "runtimes/win-x64/native/IKapC.dll"}
        private = {"Plugin.dll", "runtimes/win-x64/native/qhyccd.dll", "Tools/nncam.dll"}
        for name in optional | private | {"Host.dll"}:
            path = output / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(name.encode("ascii"))

        package = root / "Plugin.cvxp"
        package_plugin(output, output, {"Host.dll", "NNcam.DLL"}, package, "Plugin")

        with zipfile.ZipFile(package) as archive:
            self.assertEqual(["Host.dll"], json.loads(archive.read("Plugin/stripped_files.json")))
            for name in optional:
                self.assertNotIn(f"Plugin/{name}", archive.namelist())
                self.assertEqual(name.encode("ascii"), (output / name).read_bytes())
            for name in private:
                self.assertEqual(name.encode("ascii"), archive.read(f"Plugin/{name}"))

    def test_invalid_json_is_rejected_before_packaging(self) -> None:
        self.manifest_path.write_text('{"id": "broken",}', encoding="utf-8")

        with self.assertRaisesRegex(ValueError, "invalid UTF-8 JSON"):
            validate_plugin_manifest(self.manifest_path)

    def test_repository_plugin_and_project_paths_enable_live_shared_file_gate(self) -> None:
        self.assertTrue(is_repository_package_project(REPO_ROOT / "Plugins" / "Sample" / "Sample.csproj"))
        self.assertTrue(is_repository_package_project(REPO_ROOT / "Projects" / "Sample" / "Sample.csproj"))
        self.assertFalse(is_repository_package_project(Path(self._temp_directory.name) / "Sample.csproj"))
        self.assertFalse(is_repository_package_project(None))

    def test_default_shared_file_gate_refreshes_runtime_drift(self) -> None:
        host_root = Path(self._temp_directory.name) / "host"
        host_root.mkdir()
        (host_root / "Current.dll").write_bytes(b"runtime")
        shared_files_path = Path(self._temp_directory.name) / "shared_files.json"
        mirror_path = Path(self._temp_directory.name) / "mirror" / "shared_files.json"
        shared_files_path.write_text(json.dumps({"shared_files": ["Old.dll"]}), encoding="utf-8")

        self.assertTrue(ensure_default_shared_files_are_current(
            shared_files_path,
            host_root,
            output_files=(shared_files_path, mirror_path),
        ))
        self.assertEqual({"Current.dll"}, load_shared_files_manifest(shared_files_path))
        self.assertEqual({"Current.dll"}, load_shared_files_manifest(mirror_path))
        self.assertFalse(ensure_default_shared_files_are_current(
            shared_files_path,
            host_root,
            output_files=(shared_files_path, mirror_path),
        ))

    def _write_manifest(self, manifest: dict) -> None:
        self.manifest_path.write_text(json.dumps(manifest), encoding="utf-8")


class PackageUploadPreflightTests(unittest.TestCase):
    origin = "http://fixture.example"
    auth = ("fixture", "test-password")

    @staticmethod
    def _response(status):
        return mock.Mock(status_code=status, text="")

    def test_retries_only_the_failed_endpoint_after_temporary_errors(self):
        session = mock.Mock()
        session.get.side_effect = [
            ConnectionError("remote end closed connection"),
            self._response(408),
            self._response(200),
            Timeout("read timed out"),
            self._response(503),
            self._response(200),
        ]
        with (
            mock.patch("Scripts.package_cvxp.time.sleep") as sleep,
            mock.patch("builtins.print") as output,
        ):
            self.assertTrue(preflight_remote_upload(session, self.origin, self.auth))

        self.assertEqual(
            [call.args[0] for call in session.get.call_args_list],
            [f"{self.origin}/api/health"] * 3 + [f"{self.origin}/api/ready"] * 3,
        )
        for call in session.get.call_args_list:
            self.assertEqual(call.kwargs["auth"], self.auth)
        self.assertEqual(sleep.call_args_list, [mock.call(1), mock.call(2)] * 2)
        messages = "\n".join(call.args[0] for call in output.call_args_list)
        self.assertIn("/api/health", messages)
        self.assertIn("/api/ready", messages)

    def test_exhausted_readiness_preflight_stops_before_upload(self):
        session = mock.Mock()
        session.get.side_effect = [self._response(200)] + [self._response(429)] * DEFAULT_RETRY_COUNT
        with (
            mock.patch("Scripts.package_cvxp.create_http_session", return_value=session),
            mock.patch("Scripts.package_cvxp.time.sleep") as sleep,
            mock.patch("builtins.print"),
        ):
            self.assertFalse(upload_file(Path("Fixture.cvxp"), "Plugins/Fixture", self.origin, *self.auth))

        self.assertEqual(
            [call.args[0] for call in session.get.call_args_list],
            [f"{self.origin}/api/health"] + [f"{self.origin}/api/ready"] * DEFAULT_RETRY_COUNT,
        )
        self.assertEqual(sleep.call_args_list, [mock.call(1), mock.call(2)])
        session.put.assert_not_called()

    def test_legacy_and_auth_responses_keep_the_existing_preflight_behavior(self):
        for status, expected in [(404, True), (401, False)]:
            for preceding_statuses in [[], [200]]:
                with self.subTest(status=status, preceded_by_health_check=bool(preceding_statuses)):
                    session = mock.Mock()
                    statuses = [*preceding_statuses, status]
                    session.get.side_effect = [self._response(code) for code in statuses]
                    with (
                        mock.patch("Scripts.package_cvxp.time.sleep") as sleep,
                        mock.patch("builtins.print"),
                    ):
                        self.assertEqual(preflight_remote_upload(session, self.origin, self.auth), expected)
                    self.assertEqual(session.get.call_count, len(statuses))
                    sleep.assert_not_called()


class PackagePublicationVerificationTests(unittest.TestCase):
    version = "1.4.18.1"
    origin = "http://fixture.example"

    def setUp(self) -> None:
        temporary = tempfile.TemporaryDirectory(prefix="package-readback-tests-")
        self.addCleanup(temporary.cleanup)
        self.package = Path(temporary.name) / "Fixture.cvxp"
        self.package.write_bytes(b"local package bytes")
        self.sha256 = hashlib.sha256(b"local package bytes").hexdigest()
        self.session = mock.Mock()
        context = mock.MagicMock()
        context.__enter__.return_value = self.session
        session_factory = mock.patch("Scripts.package_cvxp.create_http_session", return_value=context)
        self.addCleanup(session_factory.stop)
        session_factory.start()
        delays = mock.patch("Scripts.package_cvxp.time.sleep")
        self.addCleanup(delays.stop)
        self.sleep = delays.start()

    @staticmethod
    def _response(status=200, *, text="", payload=None):
        response = mock.Mock(status_code=status, text=text)
        response.json.return_value = payload
        return response

    def _metadata(self, current, archived=()):
        return self._response(payload={"latestVersion": self.version, "versions": current, "archivedVersions": list(archived)})

    def test_verifies_both_public_views_without_authentication(self):
        self.session.get.side_effect = [
            self._response(text=self.version + "\r\n"),
            self._metadata([{"version": self.version, "fileHash": self.sha256}]),
        ]
        verify_plugin_publication(self.package, "Fixture", self.version, self.origin)
        requests = self.session.get.call_args_list
        self.assertEqual([call.args[0] for call in requests], [
            f"{self.origin}/api/plugins/Fixture/latest-version",
            f"{self.origin}/api/plugins/Fixture?view=update",
        ])
        for call in requests:
            self.assertNotIn("auth", call.kwargs)
            self.assertEqual(call.kwargs["headers"]["Cache-Control"], "no-cache")
            self.assertFalse(call.kwargs["allow_redirects"])
        self.sleep.assert_not_called()

    def test_retries_stale_readback_and_accepts_matching_history_version(self):
        latest = self._response(text=self.version)
        stale = self._metadata([], [{"version": self.version, "fileHash": "0" * 64}])
        ready = self._metadata([], [{"version": self.version, "fileHash": self.sha256}])
        self.session.get.side_effect = [self._response(text="1.4.18.0"), latest, stale, latest, ready]
        verify_plugin_publication(self.package, "Fixture", self.version, self.origin)
        self.assertEqual(self.sleep.call_args_list, [mock.call(1), mock.call(2)])

    def test_never_accepts_an_old_hash_for_a_hash_capable_server(self):
        latest = self._response(text=self.version)
        stale = self._metadata(
            [{"version": self.version, "fileHash": None, "hashPending": True}],
            [{"version": self.version, "fileHash": self.sha256}],
        )
        self.session.get.side_effect = [latest, stale] * 3
        with self.assertRaisesRegex(RuntimeError, "SHA-256 is pending or differs"):
            verify_plugin_publication(self.package, "Fixture", self.version, self.origin)
        self.assertEqual(self.session.get.call_count, 6)

    def test_legacy_version_metadata_without_hash_fields_still_checks_version(self):
        self.session.get.side_effect = [
            self._response(text=self.version),
            self._metadata([{"version": self.version}]),
        ]
        with mock.patch("builtins.print") as output:
            verify_plugin_publication(self.package, "Fixture", self.version, self.origin)
        self.assertIn("does not report package hashes", output.call_args.args[0])

    def test_terminal_http_error_does_not_retry_or_expose_response_body(self):
        self.session.get.return_value = self._response(403, text="private synthetic response body")
        with self.assertRaisesRegex(RuntimeError, r"^Plugin latest-version returned HTTP 403\.$"):
            verify_plugin_publication(self.package, "Fixture", self.version, self.origin)
        self.session.get.assert_called_once()
        self.sleep.assert_not_called()


if __name__ == "__main__":
    unittest.main()
