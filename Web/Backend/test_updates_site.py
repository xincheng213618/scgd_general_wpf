"""Read-only HTTP contract for the incremental update catalog."""

import os
import sqlite3
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

from flask import Flask

from db_cache import CacheManager
from routes import pages
from services.app_publication import set_published_app_version
from services.artifact_index import refresh_update_index


class UpdatesSiteTests(unittest.TestCase):
    endpoint = "/api/site/updates"

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root = Path(temp.name)
        self.storage = root / "storage"
        self.update_dir = self.storage / "Update"
        self.update_dir.mkdir(parents=True)
        self.cache = CacheManager(root / "marketplace.db")
        self.cache.init_db()

        app = Flask(__name__)
        app.config["TESTING"] = True
        app.register_blueprint(pages.pages)
        context = patch.object(pages, "_ctx", SimpleNamespace(storage=self.storage, cache=self.cache))
        context.start()
        self.addCleanup(context.stop)
        self.client = app.test_client()

    def request_read_only(self, method="GET"):
        with (
            patch.object(Path, "iterdir", side_effect=AssertionError("GET scanned storage")),
            patch.object(Path, "read_text", side_effect=AssertionError("GET read a storage file")),
            patch.object(Path, "stat", side_effect=AssertionError("GET inspected a storage file")),
            patch.object(self.cache, "get_db", side_effect=AssertionError("GET opened SQLite for writing")),
        ):
            return self.client.open(self.endpoint, method=method)

    def test_uninitialized_catalog_returns_retryable_503_without_repairing_legacy_layout(self):
        legacy = self.storage / "ColorVision" / "Update" / "ColorVision-Update-[1.2.3.4].cvx"
        legacy.parent.mkdir(parents=True)
        legacy.write_bytes(b"legacy update")

        with self.request_read_only() as response:
            self.assertEqual(response.status_code, 503)
            self.assertIn("error", response.get_json())
            self.assertEqual(response.headers["Cache-Control"], "no-store")
            self.assertEqual(response.headers["Retry-After"], "5")
        with self.request_read_only(method="HEAD") as response:
            self.assertEqual(response.status_code, 503)
            self.assertEqual(response.get_data(), b"")
        self.assertTrue(legacy.is_file())
        self.assertFalse((self.update_dir / legacy.name).exists())

    def test_initialized_empty_catalog_returns_empty_data_until_the_next_refresh(self):
        self.assertFalse(refresh_update_index(self.cache, self.storage)["errors"])
        (self.update_dir / "ColorVision-Update-[1.2.3.4].cvx").write_bytes(b"unindexed update")
        (self.update_dir / "unindexed.txt").write_text("unindexed notes", encoding="utf-8")

        with self.request_read_only() as response:
            self.assertEqual(response.status_code, 200)
            payload = response.get_json()
        self.assertEqual(set(payload), {
            "update_packages", "other_update_files", "other_update_items", "update_summary", "retention_note",
        })
        for key in ("update_packages", "other_update_files", "other_update_items"):
            self.assertEqual(payload[key], [])
        self.assertEqual(payload["update_summary"], {
            "canonical_count": 0, "retained_count": 0, "other_file_count": 0, "latest_version": "",
        })

    def test_unavailable_database_returns_retryable_503_without_storage_fallback(self):
        self.assertFalse(refresh_update_index(self.cache, self.storage)["errors"])
        with (
            patch.object(self.cache, "get_read_db", side_effect=sqlite3.OperationalError("test database unavailable")),
            self.request_read_only() as response,
        ):
            self.assertEqual(response.status_code, 503)
            self.assertEqual(response.headers["Retry-After"], "5")

    def test_catalog_keeps_committed_packages_loose_files_and_published_retention(self):
        versions = ["1.4.10.9", "1.4.10.8", "1.4.10.7", "1.4.10.2", "1.4.9.9", "1.4.9.1"]
        for version in reversed(versions):
            (self.update_dir / f"ColorVision-Update-[{version}].cvx").write_bytes(version.encode())
        for filename, stamp in (("B.bin", 1700000000), ("a.txt", 1700000000), ("old.txt", 1699999999), (".hidden", 1700000001)):
            loose = self.update_dir / filename
            loose.write_bytes(b"other")
            os.utime(loose, (stamp, stamp))
        (self.update_dir / "nested").mkdir()
        set_published_app_version(self.cache, self.storage, "1.4.10.7")
        (self.storage / "LATEST_RELEASE").write_text("1.4.9.1", encoding="utf-8")
        self.assertFalse(refresh_update_index(self.cache, self.storage)["errors"])
        (self.update_dir / "a.txt").unlink()

        for status in ("ready", "refreshing", "error"):
            self.cache.index_states.update("updates", status=status)
            with self.subTest(status=status), self.request_read_only() as response:
                self.assertEqual(response.status_code, 200)
                payload = response.get_json()
                self.assertEqual([item["version"] for item in payload["update_packages"]], versions)
                self.assertEqual([item["filename"] for item in payload["other_update_files"]], ["a.txt", "B.bin", "old.txt"])
                self.assertEqual([item["name"] for item in payload["other_update_items"]], ["a.txt", "B.bin", "old.txt"])
                self.assertEqual(payload["other_update_files"][0], {
                    "filename": "a.txt", "relative_path": "Update/a.txt", "size": 5, "modified": "2023-11-14T22:13:20+00:00",
                })
                self.assertEqual(payload["other_update_items"][0], {
                    "name": "a.txt", "is_dir": False, "path": "Update/a.txt", "relative_path": "Update/a.txt",
                    "size": 5, "modified": "2023-11-14T22:13:20",
                })
                self.assertEqual(payload["update_summary"], {
                    "canonical_count": 6, "retained_count": 4, "other_file_count": 3, "latest_version": "1.4.10.9",
                })

        set_published_app_version(self.cache, self.storage, "1.4.10.9")
        with self.request_read_only() as response:
            self.assertEqual(response.status_code, 200)
            self.assertEqual(response.get_json()["update_summary"]["retained_count"], 3)
