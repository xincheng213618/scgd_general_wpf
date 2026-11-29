import hashlib
import io
import json
import tempfile
import unittest
from contextlib import redirect_stderr, redirect_stdout
from http.client import IncompleteRead
from pathlib import Path
from unittest import mock
from urllib.error import HTTPError

from Scripts import export_offline_updates


class OfflineUpdateExportTests(unittest.TestCase):
    latest_endpoint = "api/app/latest-version"
    bridge_endpoint = "api/app/updates/1.4.18.1/download"
    latest_update_endpoint = "api/app/updates/1.4.18.2/download"
    installer_endpoint = "api/app/releases/1.4.18.2/download"
    bridge_path = "app/updates/ColorVision-Update-[1.4.18.1].cvx"
    latest_update_path = "app/updates/ColorVision-Update-[1.4.18.2].cvx"
    installer_path = "app/releases/ColorVision-1.4.18.2.exe"

    def setUp(self):
        temp_dir = tempfile.TemporaryDirectory()
        self.addCleanup(temp_dir.cleanup)
        self.out = Path(temp_dir.name) / "offline-updates"

    def export(self, responses, *args):
        def open_response(path, timeout):
            payload = responses[path]
            if callable(payload):
                payload = payload()
            if isinstance(payload, int):
                raise HTTPError(path, payload, "Test response", None, None)
            if isinstance(payload, io.BytesIO):
                return payload
            response = io.BytesIO(payload)
            response.headers = {"Content-Length": str(len(payload))}
            return response

        responses = {self.latest_endpoint: b'{"version":"1.4.18.2"}', **responses}
        with mock.patch.object(export_offline_updates.Exporter, "_open", side_effect=open_response) as opened, \
             redirect_stdout(io.StringIO()), redirect_stderr(io.StringIO()) as errors:
            status = export_offline_updates.main(["--out", str(self.out), *args])
        return status, [call.args[0] for call in opened.call_args_list], errors.getvalue()

    def assert_index_packages(self, packages):
        index = json.loads((self.out / export_offline_updates.INDEX_FILE_NAME).read_text(encoding="utf-8"))
        self.assertEqual("1.4.18.2", index["appLatestVersion"])
        indexed_packages = dict(index["files"])
        indexed_packages.pop("app/latest-version.json")
        self.assertEqual({path: hashlib.sha256(data).hexdigest() for path, data in packages.items()}, indexed_packages)
        for path, data in packages.items():
            self.assertEqual(data, (self.out / path).read_bytes())

    def test_missing_bridge_exports_remaining_update_and_default_installer(self):
        status, requests, _ = self.export(
            {self.bridge_endpoint: 404, self.latest_update_endpoint: b"latest update", self.installer_endpoint: b"installer"},
            "--from-version", "1.4.17.100",
        )

        self.assertEqual(0, status)
        self.assertEqual([self.latest_endpoint, self.bridge_endpoint, self.latest_update_endpoint, self.installer_endpoint], requests)
        self.assertFalse((self.out / self.bridge_path).exists())
        self.assert_index_packages({self.latest_update_path: b"latest update", self.installer_path: b"installer"})

    def test_missing_update_fails_without_installer(self):
        status, requests, error = self.export(
            {self.bridge_endpoint: 404}, "--from-version", "1.4.17.100", "--no-installer",
        )

        self.assertEqual(1, status)
        self.assertEqual([self.latest_endpoint, self.bridge_endpoint], requests)
        self.assertIn("HTTP Error 404", error)
        self.assertFalse((self.out / export_offline_updates.INDEX_FILE_NAME).exists())

    def test_missing_installer_still_fails_after_missing_update(self):
        status, requests, error = self.export(
            {self.latest_update_endpoint: 404, self.installer_endpoint: 404}, "--from-version", "1.4.18.1",
        )

        self.assertEqual(1, status)
        self.assertEqual([self.latest_endpoint, self.latest_update_endpoint, self.installer_endpoint], requests)
        self.assertIn("HTTP Error 404", error)
        self.assertFalse((self.out / export_offline_updates.INDEX_FILE_NAME).exists())

    def test_update_server_error_still_fails(self):
        status, requests, error = self.export(
            {self.latest_update_endpoint: 503}, "--from-version", "1.4.18.1",
        )

        self.assertEqual(1, status)
        self.assertEqual([self.latest_endpoint, self.latest_update_endpoint], requests)
        self.assertIn("HTTP Error 503", error)
        self.assertFalse((self.out / export_offline_updates.INDEX_FILE_NAME).exists())

    def test_interrupted_package_leaves_the_existing_destination_empty_and_retryable(self):
        class InterruptedInstaller(io.BytesIO):
            headers = {"Content-Length": "9"}

            def read(self, size=-1):
                if self.tell() != 0:
                    raise IncompleteRead(b"", 5)
                return super().read(4)

        self.out.mkdir()
        responses = {self.latest_update_endpoint: b"latest update", self.installer_endpoint: InterruptedInstaller(b"installer")}
        args = ("--from-version", "1.4.18.1")
        status, _, error = self.export(responses, *args)

        self.assertEqual(1, status)
        self.assertIn("IncompleteRead", error)
        self.assertEqual([], list(self.out.iterdir()))
        self.assertEqual([self.out], list(self.out.parent.iterdir()))

        responses[self.installer_endpoint] = b"installer"
        status, _, _ = self.export(responses, *args)

        self.assertEqual(0, status)
        self.assert_index_packages({self.latest_update_path: b"latest update", self.installer_path: b"installer"})

    def test_destination_written_during_export_is_preserved(self):
        concurrent = self.out / "README.txt"

        def download_installer():
            self.out.mkdir()
            concurrent.write_bytes(b"unrelated file")
            return b"installer"

        status, _, error = self.export({self.installer_endpoint: download_installer})

        self.assertEqual(1, status)
        self.assertIn("must still be empty", error)
        self.assertEqual([concurrent], list(self.out.iterdir()))
        self.assertEqual(b"unrelated file", concurrent.read_bytes())

    def test_publication_failure_rolls_back_own_files_and_preserves_concurrent_files(self):
        original_publish_file = export_offline_updates.publish_file
        concurrent = self.out / "app" / "unrelated.txt"

        def fail_before_index(source, target, published):
            if target.name == export_offline_updates.INDEX_FILE_NAME:
                self.assertFalse(target.exists())
                self.assertEqual(b"installer", (self.out / self.installer_path).read_bytes())
                concurrent.write_bytes(b"unrelated file")
                raise PermissionError("publication blocked")
            original_publish_file(source, target, published)

        self.out.mkdir()
        with mock.patch.object(export_offline_updates, "publish_file", side_effect=fail_before_index):
            status, _, error = self.export({self.installer_endpoint: b"installer"})

        self.assertEqual(1, status)
        self.assertIn("publication blocked", error)
        self.assertEqual([self.out / "app", concurrent], sorted(self.out.rglob("*")))
        self.assertEqual(b"unrelated file", concurrent.read_bytes())

    def test_complete_incremental_chain_does_not_require_installer(self):
        status, requests, _ = self.export(
            {self.bridge_endpoint: b"bridge update", self.latest_update_endpoint: b"latest update"},
            "--from-version", "1.4.17.100", "--no-installer",
        )

        self.assertEqual(0, status)
        self.assertEqual([self.latest_endpoint, self.bridge_endpoint, self.latest_update_endpoint], requests)
        self.assert_index_packages({self.bridge_path: b"bridge update", self.latest_update_path: b"latest update"})

    def test_cross_series_site_requires_installer_even_with_no_installer_flag(self):
        status, requests, _ = self.export(
            {self.latest_update_endpoint: 404, self.installer_endpoint: b"installer"},
            "--from-version", "1.4.18.1", "--from-version", "1.3.18.1", "--no-installer",
        )

        self.assertEqual(0, status)
        self.assertEqual([self.latest_endpoint, self.latest_update_endpoint, self.installer_endpoint], requests)
        self.assert_index_packages({self.installer_path: b"installer"})


if __name__ == "__main__":
    unittest.main()
