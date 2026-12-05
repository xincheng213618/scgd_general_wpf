import json
import os
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from contextlib import closing
from pathlib import Path
from unittest.mock import Mock, patch

from db_cache import CacheManager
from services.app_latest_version_cache import _key, read_plugin_latest_versions
from services.plugin_index import PluginCatalogUnavailable, refresh_all_plugin_index
from services.scheduler import SchedulerThread


class AppLatestVersionCacheTests(unittest.TestCase):
    def test_key_is_lexically_normalized_without_resolving_filesystem(self):
        with tempfile.TemporaryDirectory() as temp_dir:
            storage = Path(temp_dir) / "missing" / ".." / "storage"
            with patch.object(Path, "resolve", side_effect=AssertionError("must not resolve")):
                actual = _key(storage)

        self.assertEqual(actual, os.path.normcase(os.path.abspath(os.fspath(storage))))

    def test_key_collapses_lexical_dot_segments(self):
        base = Path("nonexistent-root")
        self.assertEqual(_key(base / "child" / ".." / "storage"), _key(base / "storage"))


class PluginLatestVersionStartupTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.storage = self.root / "storage"
        self.cache = CacheManager(self.root / "marketplace.db")
        self.cache.init_db()

    def write_marker(self, plugin_id, version):
        marker = self.storage / "Plugins" / plugin_id / "LATEST_RELEASE"
        marker.parent.mkdir(parents=True, exist_ok=True)
        marker.write_text(version, encoding="utf-8")
        return marker

    def index_version(self, plugin_id, version):
        with closing(self.cache.get_db()) as db, db:
            db.execute(
                "INSERT INTO plugin_index (plugin_id, latest_version, indexed_at) VALUES (?, ?, ?)",
                (plugin_id, version, "2026-12-01T00:00:00Z"),
            )

    def test_initial_failure_and_partial_catalog_are_unavailable_without_accessing_storage(self):
        self.write_marker("Existing", "1.0.0")
        self.write_marker("Published", "2.0.0")
        self.index_version("Published", "2.0.0")
        self.cache.index_states.update(
            "plugins", status="error", finished_at="2026-12-01T00:00:00Z", error="offline",
        )
        with (
            patch.object(Path, "iterdir", side_effect=AssertionError("must not scan storage")),
            patch.object(Path, "read_text", side_effect=AssertionError("must not read version markers")),
            self.assertRaises(PluginCatalogUnavailable),
        ):
            read_plugin_latest_versions(self.storage, ["Existing", "Published"], self.cache)

    def test_committed_empty_catalog_stays_available_after_later_refresh_failure(self):
        (self.storage / "Plugins").mkdir(parents=True)
        self.assertEqual(refresh_all_plugin_index(self.cache, self.storage)["status"], "ready")
        self.cache.index_states.update("plugins", status="error", error="offline")

        with patch.object(self.cache, "get_db", side_effect=AssertionError("must use read-only SQLite")):
            self.assertEqual(read_plugin_latest_versions(self.storage, ["Missing"], self.cache), {})

    def test_large_lookup_reads_current_index_rows_without_touching_storage(self):
        marker = self.write_marker("Indexed", "1.0.0")
        self.assertEqual(refresh_all_plugin_index(self.cache, self.storage)["status"], "ready")
        marker.write_text("9.0.0", encoding="utf-8")
        self.index_version("Published", "2.0.0")
        ids = ["Indexed"] + [f"Missing{i}" for i in range(1100)] + ["Published"]

        with (
            patch.object(Path, "iterdir", side_effect=AssertionError("must not scan storage")),
            patch.object(Path, "read_text", side_effect=AssertionError("must not read version markers")),
            patch.object(self.cache, "get_db", side_effect=AssertionError("must use read-only SQLite")),
        ):
            self.assertEqual(read_plugin_latest_versions(self.storage, ids, self.cache), {
                "Indexed": "1.0.0", "Published": "2.0.0",
            })

    def test_sqlite_failure_is_unavailable_and_empty_input_needs_no_catalog(self):
        with patch.object(self.cache, "get_read_db", side_effect=sqlite3.OperationalError("database unavailable")):
            self.assertEqual(read_plugin_latest_versions(self.storage, [], self.cache), {})
            with self.assertRaises(PluginCatalogUnavailable):
                read_plugin_latest_versions(self.storage, ["Existing"], self.cache)

    def test_application_import_does_not_scan_plugin_storage_or_documents(self):
        data = self.root / "data"
        docs = self.root / "docs"
        for directory in (data, docs, self.storage):
            directory.mkdir()
        (data / "config.json").write_text(json.dumps({
            "storage_path": str(self.storage),
            "host": "127.0.0.1",
            "secret_key": "startup-warm-test-key",
            "upload_auth": {"username": "startup-test", "password": "fixture-only-password"},
            "access_analytics_enabled": False,
            "scheduler_enabled": False,
        }), encoding="utf-8")
        environment = {key: value for key, value in os.environ.items() if not key.startswith("COLORVISION_")}
        environment.update(
            COLORVISION_WEB_DATA_DIR=str(data),
            COLORVISION_WEB_DOCS_DIR=str(docs),
        )
        script = """
from unittest.mock import patch

with patch("services.plugin_index.refresh_all_plugin_index") as plugin_scan, \
     patch("services.plugin_index.build_plugin_summary_from_disk") as plugin_detail_scan, \
     patch("services.docs_site.get_docs_index") as docs_scan:
    import app
    plugin_scan.assert_not_called()
    plugin_detail_scan.assert_not_called()
    docs_scan.assert_not_called()
    with app.app.test_client() as client:
        assert client.get("/api/health").status_code == 200
"""
        result = subprocess.run(
            [sys.executable, "-c", script],
            cwd=Path(__file__).resolve().parent,
            env=environment,
            capture_output=True,
            text=True,
            timeout=30,
        )
        self.assertEqual(result.returncode, 0, result.stderr)

    def test_scheduler_warms_document_snapshot_after_startup_indexes(self):
        cache = Mock()
        cache.jobs.recover_running_runs.return_value = 0
        scheduler = SchedulerThread(cache, lambda: self.storage, lambda: {}, cache.get_db)
        operations = Mock()
        operations.docs.side_effect = OSError("docs temporarily unavailable")
        with patch("services.scheduler.run_job_now", operations.indexes), \
                patch("services.docs_site.get_docs_index", operations.docs), \
                patch.object(scheduler, "_tick", side_effect=scheduler.stop) as tick:
            scheduler.run()

        self.assertEqual([call[0] for call in operations.mock_calls], ["indexes", "docs"])
        operations.docs.assert_called_once_with(cache, refresh_if_missing=True)
        tick.assert_called_once()


if __name__ == "__main__":
    unittest.main()
