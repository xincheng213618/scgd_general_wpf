"""Public download choices, isolated from application config and databases."""

import os
import tempfile
import unittest
from contextlib import closing
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock, patch

from flask import Flask

from db_cache import CacheManager
from routes import pages
from services.artifact_delivery import ArtifactDeliveryService
from services.artifact_index import refresh_release_index, startup_check_all_indexes
from services.scheduler import ensure_default_jobs, run_job_now
from services.setup_download import (
    DownloadAssistantInvalid, SETUP_RELATIVE_PATH, get_indexed_download_assistant,
    record_download_assistant, verify_download_assistant,
)
from storage_paths import normalize_relative_path, resolve_storage_file, storage_target


class SetupDownloadTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name).resolve()
        self.storage = self.root / "storage"
        self.target = self.storage / SETUP_RELATIVE_PATH
        self.target.parent.mkdir(parents=True)
        self.cache = CacheManager(self.root / "test.db")
        self.cache.init_db()
        self.installer = {"relative_path": "ColorVision-1.2.3.4.exe", "version": "1.2.3.4", "size": 12345}
        self.app_info = {
            "latest_version": "1.2.3.4",
            "latest_release": self.installer,
            "current_preview": [self.installer],
            "current_releases": [self.installer],
            "archive_timeline_groups": [],
        }
        self.services = Mock()
        self.services.get_request_compact_home_app_info.return_value = self.app_info
        self.services.get_request_home_app_info.return_value = self.app_info
        self.services.get_request_home_tool_preview.return_value = {"items": [], "summary": {}}
        self.services.resolve_storage_file.side_effect = lambda path: resolve_storage_file(self.storage, path)
        self.app = Flask(__name__)
        self.app.config.update(TESTING=True, SECRET_KEY="isolated-download-test")
        self.app.register_blueprint(pages.pages)
        self.context_patch = patch.object(pages, "_ctx", SimpleNamespace(
            storage=self.storage, cache=self.cache, services=self.services,
            active_config={}, artifact_delivery=ArtifactDeliveryService(),
            normalize_relative_path=normalize_relative_path,
            storage_target=lambda path: storage_target(self.storage, path),
        ))
        self.context_patch.start()
        self.addCleanup(self.context_patch.stop)
        self.client = self.app.test_client()

    def assert_indexed_home_choices(self, expected):
        for path in ("/api/site/home", "/api/site/home?view=compact"):
            with self.subTest(path=path):
                response = self.client.get(path)
                self.assertEqual(response.status_code, 200)
                payload = response.get_json()
                self.assertEqual(payload["download_assistant"], expected)
                self.assertEqual(payload["app_info"]["latest_release"], self.installer)
                self.assertEqual(payload["app_info"]["latest_version"], "1.2.3.4")

    def test_legacy_home_keeps_installer_available_without_assistant(self):
        self.assert_indexed_home_choices(None)

    def test_legacy_home_reads_assistant_publication_and_preserves_it_until_verification(self):
        self.target.write_bytes(b"setup fixture")
        self.assert_indexed_home_choices(None)
        record_download_assistant(self.cache, self.storage, expected_size=13)
        self.assert_indexed_home_choices({"relative_path": SETUP_RELATIVE_PATH, "size": 13})
        self.target.write_bytes(b"replacement fixture")
        self.assert_indexed_home_choices({"relative_path": SETUP_RELATIVE_PATH, "size": 13})
        record_download_assistant(self.cache, self.storage, expected_size=19)
        self.assert_indexed_home_choices({"relative_path": SETUP_RELATIVE_PATH, "size": 19})
        self.target.unlink()
        self.assert_indexed_home_choices({"relative_path": SETUP_RELATIVE_PATH, "size": 19})
        self.assertFalse(verify_download_assistant(self.cache, self.storage))
        self.assert_indexed_home_choices(None)

    def test_home_downloads_uses_latest_index_candidates_without_assembling_home_summary(self):
        cache = self.cache
        current = "ColorVision-1.2.3.10.exe"
        archive = "History/3.4/3.4.5/ColorVision-3.4.5.6.zip"
        android = "History/2.7/2.7.1/ColorVision-Android-2.7.1.4.apk"
        for relative_path in (self.installer["relative_path"], current, archive, android):
            path = self.storage / relative_path
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(b"release fixture")
            os.utime(path, (1_775_000_000, 1_775_000_000))
        self.target.write_bytes(b"assistant fixture")
        self.assertTrue(verify_download_assistant(cache, self.storage))
        refresh_release_index(cache, self.storage)
        modified = "2026-03-31T23:33:20+00:00"
        with (
            patch.object(pages._ctx, "cache", cache),
            patch("services.artifact_index._release_counts", side_effect=AssertionError("unexpected release counts")),
        ):
            for status in ("ready", "refreshing", "error"):
                with self.subTest(status=status):
                    cache.index_states.update("releases", status=status)
                    with (
                        patch.object(cache, "get_db", side_effect=AssertionError("unexpected database write")),
                        patch.object(Path, "resolve", side_effect=AssertionError("unexpected path resolution")),
                        patch.object(Path, "stat", side_effect=AssertionError("unexpected file stat")),
                        patch.object(Path, "iterdir", side_effect=AssertionError("unexpected directory scan")),
                    ):
                        response = self.client.get("/api/site/home/downloads")
                    self.assertEqual(response.status_code, 200)
                    self.assertEqual(response.get_json(), {
                        "latest_release": {"relative_path": current, "version": "1.2.3.10", "size": 15, "modified": modified},
                        "latest_android_release": {"relative_path": android, "version": "2.7.1.4", "size": 15, "modified": modified},
                        "download_assistant": {"relative_path": SETUP_RELATIVE_PATH, "size": 17},
                    })
        self.assertEqual(self.services.mock_calls, [])

    def test_home_downloads_distinguishes_unbuilt_empty_and_invalid_index_paths(self):
        with patch.object(pages._ctx, "cache", self.cache):
            with patch.object(Path, "iterdir", side_effect=AssertionError("unexpected directory scan")):
                unbuilt = self.client.get("/api/site/home/downloads")
            self.assertEqual(unbuilt.status_code, 503)
            self.assertEqual(unbuilt.headers["Retry-After"], "5")
            self.assertEqual(unbuilt.headers["Cache-Control"], "no-store")

            expected = {"latest_release": None, "latest_android_release": None, "download_assistant": None}
            startup_check_all_indexes(self.cache, self.storage)
            empty = self.client.get("/api/site/home/downloads")
            self.assertEqual(empty.status_code, 200)
            self.assertEqual(empty.get_json(), expected)
            with patch.object(Path, "iterdir", side_effect=AssertionError("unexpected directory scan")):
                startup_check_all_indexes(self.cache, self.storage)

            for hidden in ("Private/ColorVision-Android-2.7.1.4.apk", "History/../Private/ColorVision-Android-2.7.1.4.apk"):
                with self.subTest(hidden=hidden):
                    with closing(self.cache.get_db()) as db, db:
                        db.execute("DELETE FROM release_index")
                        db.execute(
                            "INSERT INTO release_index (relative_path, version, kind) VALUES (?, '2.7.1.4', 'APK')",
                            (hidden,),
                        )
                    response = self.client.get("/api/site/home/downloads")
                    self.assertEqual(response.status_code, 200)
                    self.assertEqual(response.get_json(), expected)
        self.assertEqual(self.services.mock_calls, [])

    def test_assistant_verifier_preserves_known_snapshot_when_storage_is_offline(self):
        self.target.write_bytes(b"assistant fixture")
        refresh_release_index(self.cache, self.storage)
        ensure_default_jobs(self.cache)
        result = run_job_now(self.cache, self.storage, dict, self.cache.get_db, "setup_download_check")
        self.assertEqual(result["status"], "success")

        self.storage.rename(self.root / "offline")
        result = run_job_now(self.cache, self.storage, dict, self.cache.get_db, "setup_download_check")
        self.assertEqual(result["status"], "error")
        with patch.object(pages._ctx, "cache", self.cache):
            response = self.client.get("/api/site/home/downloads")
        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.get_json()["download_assistant"], {"relative_path": SETUP_RELATIVE_PATH, "size": 17})

    def test_assistant_verifier_only_adopts_new_content_through_an_authorized_publication(self):
        self.assertFalse(verify_download_assistant(self.cache, self.storage))
        self.target.write_bytes(b"assistant fixture")
        with patch("services.setup_download._probe_download_assistant", side_effect=AssertionError("unexpected probe")):
            self.assertFalse(verify_download_assistant(self.cache, self.storage))

        record_download_assistant(self.cache, self.storage, 17)
        self.assertTrue(verify_download_assistant(self.cache, self.storage))
        self.target.write_bytes(b"untracked change")
        self.assertFalse(verify_download_assistant(self.cache, self.storage))
        with closing(self.cache.get_read_db()) as db:
            self.assertIsNone(get_indexed_download_assistant(db, self.storage))

        record_download_assistant(self.cache, self.storage, 16)
        self.assertTrue(verify_download_assistant(self.cache, self.storage))
        self.target.unlink()
        self.assertFalse(verify_download_assistant(self.cache, self.storage))

    def test_empty_files_and_directories_are_not_downloads(self):
        self.target.touch()
        with self.assertRaises(DownloadAssistantInvalid):
            record_download_assistant(self.cache, self.storage, expected_size=0)
        self.target.unlink()
        self.target.mkdir()
        with self.assertRaises(DownloadAssistantInvalid):
            record_download_assistant(self.cache, self.storage, expected_size=self.target.stat().st_size)

    def test_both_download_choices_deliver_their_own_file_anonymously(self):
        self.target.write_bytes(b"assistant fixture")
        installer_path = self.storage / self.installer["relative_path"]
        installer_path.write_bytes(b"full installer fixture")
        for path, expected in ((SETUP_RELATIVE_PATH, b"assistant fixture"), (installer_path.name, b"full installer fixture")):
            with self.subTest(path=path), self.client.get("/download/" + path, buffered=True) as response:
                self.assertEqual(response.status_code, 200)
                self.assertEqual(response.data, expected)
                self.assertIn(Path(path).name, response.headers["Content-Disposition"])

    def test_symlink_is_not_advertised(self):
        private_file = self.storage / "private.exe"
        private_file.write_bytes(b"private")
        try:
            self.target.symlink_to(private_file)
        except OSError as exc:
            self.skipTest(f"Symbolic links unavailable: {exc}")
        with self.assertRaises(DownloadAssistantInvalid):
            record_download_assistant(self.cache, self.storage, expected_size=private_file.stat().st_size)


if __name__ == "__main__":
    unittest.main()
