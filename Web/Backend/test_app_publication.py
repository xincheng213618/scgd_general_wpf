import sqlite3
import tempfile
import unittest
from contextlib import closing
from pathlib import Path
from unittest.mock import patch

from db_cache import CacheManager
from db.schema_version import CURRENT_SCHEMA_VERSION
from services.app_publication import (
    get_published_app_version,
    initialize_app_publication,
    set_published_app_version,
)


class AppPublicationTests(unittest.TestCase):
    def setUp(self):
        temp_dir = tempfile.TemporaryDirectory()
        self.addCleanup(temp_dir.cleanup)
        self.root = Path(temp_dir.name)
        self.storage = self.root / "storage"
        self.storage.mkdir()
        self.marker = self.storage / "LATEST_RELEASE"
        self.cache = CacheManager(self.root / "marketplace.db")

    def test_import_from_existing_schema_keeps_version_and_does_not_follow_disk_drift(self):
        self.cache.init_db()
        with closing(self.cache.get_db()) as db:
            schema_query = "SELECT value FROM schema_version WHERE key = 'version'"
            self.assertEqual(db.execute(schema_query).fetchone()[0], CURRENT_SCHEMA_VERSION)

        self.marker.write_text(" 1.4.18.16\n", encoding="utf-8")
        self.assertIsNone(get_published_app_version(self.cache, self.storage))
        self.assertEqual(initialize_app_publication(self.cache, self.storage), "1.4.18.16")

        self.marker.write_text("9.9.9.9", encoding="utf-8")
        with patch.object(Path, "read_text", side_effect=AssertionError("read release file")):
            self.assertEqual(get_published_app_version(self.cache, self.storage), "1.4.18.16")
            self.assertEqual(initialize_app_publication(self.cache, self.storage), "1.4.18.16")

        with closing(self.cache.get_db()) as db:
            self.assertEqual(db.execute(schema_query).fetchone()[0], CURRENT_SCHEMA_VERSION)

    def test_fresh_database_distinguishes_known_empty_from_uninitialized_storage(self):
        self.assertEqual(initialize_app_publication(self.cache, self.storage), "")
        self.assertEqual(get_published_app_version(self.cache, self.storage), "")
        self.assertIsNone(get_published_app_version(self.cache, self.root / "different-storage"))

    def test_unavailable_or_invalid_initial_marker_is_not_committed(self):
        self.marker.write_text("1.4.18.16", encoding="utf-8")
        with patch.object(Path, "read_text", side_effect=PermissionError("storage unavailable")):
            with self.assertRaises(PermissionError):
                initialize_app_publication(self.cache, self.storage)
        self.assertIsNone(get_published_app_version(self.cache, self.storage))

        with patch.object(Path, "read_text", side_effect=FileNotFoundError("marker disappeared")):
            with self.assertRaises(FileNotFoundError):
                initialize_app_publication(self.cache, self.storage)
        self.assertIsNone(get_published_app_version(self.cache, self.storage))

        for payload, error_type in ((b"", ValueError), (b"bad", ValueError), (b"\xff", UnicodeError)):
            with self.subTest(payload=payload):
                self.marker.write_bytes(payload)
                with self.assertRaises(error_type):
                    initialize_app_publication(self.cache, self.storage)
                self.assertIsNone(get_published_app_version(self.cache, self.storage))

        missing_storage = self.root / "unavailable"
        with self.assertRaises(FileNotFoundError):
            initialize_app_publication(self.cache, missing_storage)
        self.assertIsNone(get_published_app_version(self.cache, missing_storage))

    def test_explicit_publish_persists_version_and_rejects_invalid_replacement(self):
        initialize_app_publication(self.cache, self.storage)
        aliased_storage = self.storage / ".." / self.storage.name
        self.assertEqual(set_published_app_version(self.cache, aliased_storage, " 2.0.0.0\r\n"), "2.0.0.0")
        reopened_cache = CacheManager(self.cache.db_path)
        self.assertEqual(get_published_app_version(reopened_cache, self.storage), "2.0.0.0")
        with self.assertRaises(ValueError):
            set_published_app_version(self.cache, self.storage, "not a release version")
        self.assertEqual(get_published_app_version(reopened_cache, self.storage), "2.0.0.0")

    def test_initial_import_does_not_overwrite_a_concurrent_publication(self):
        self.marker.write_text("1.4.18.16", encoding="utf-8")

        def read_old_marker(*args, **kwargs):
            set_published_app_version(self.cache, self.storage, "2.0.0.0")
            return "1.4.18.16"

        with patch.object(Path, "read_text", side_effect=read_old_marker):
            self.assertEqual(initialize_app_publication(self.cache, self.storage), "2.0.0.0")
        self.assertEqual(get_published_app_version(self.cache, self.storage), "2.0.0.0")

    def test_database_errors_are_not_reported_as_uninitialized_storage(self):
        self.cache.db_path.write_bytes(b"not a database")
        with self.assertRaises(sqlite3.DatabaseError):
            get_published_app_version(self.cache, self.storage)


if __name__ == "__main__":
    unittest.main()
