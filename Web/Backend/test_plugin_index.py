"""Tests for plugin index service and admin API endpoints."""

import base64
import copy
import hashlib
import io
import json
import os
import sqlite3
import tempfile
import unittest
import zipfile
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from datetime import datetime, timedelta, timezone
from pathlib import Path
from threading import Barrier
from unittest.mock import patch

import app as marketplace_app
from db_cache import CacheManager, now_ts


class PluginIndexTests(unittest.TestCase):
    """Tests for the plugin index service and related admin APIs."""

    def setUp(self):
        self.temp_dir = tempfile.TemporaryDirectory()
        self.root = Path(self.temp_dir.name)
        self.storage = self.root / "storage"
        (self.storage / "Plugins").mkdir(parents=True, exist_ok=True)

        self.original_storage = marketplace_app.STORAGE
        self.original_db_path = marketplace_app.DB_PATH
        self.original_config = copy.deepcopy(marketplace_app.CONFIG)
        self.original_testing = marketplace_app.app.config.get("TESTING", False)
        self.original_secret_key = marketplace_app.app.secret_key

        marketplace_app.STORAGE = self.storage
        marketplace_app.DB_PATH = self.root / "marketplace.db"
        marketplace_app.CONFIG = copy.deepcopy(marketplace_app.CONFIG)
        marketplace_app.CONFIG["access_analytics_enabled"] = False
        marketplace_app.CONFIG["storage_path"] = str(self.storage)
        marketplace_app.CONFIG["upload_auth"] = {
            "username": "tester",
            "password": "secret",
        }
        marketplace_app.CONFIG["secret_key"] = "test-secret-key"
        marketplace_app.CONFIG["debug"] = False
        marketplace_app.app.secret_key = marketplace_app.CONFIG["secret_key"]
        marketplace_app.app.config["TESTING"] = True
        marketplace_app.app.config["MAX_CONTENT_LENGTH"] = marketplace_app.MAX_UPLOAD_SIZE_BYTES
        marketplace_app.init_db()

        self.cache = CacheManager(self.root / "marketplace.db")
        self.cache.init_db()

        self.client = marketplace_app.app.test_client()

    def tearDown(self):
        marketplace_app.STORAGE = self.original_storage
        marketplace_app.DB_PATH = self.original_db_path
        marketplace_app.CONFIG = self.original_config
        marketplace_app.app.secret_key = self.original_secret_key
        marketplace_app.app.config["TESTING"] = self.original_testing
        self.temp_dir.cleanup()

    def _auth_headers(self, username: str = "tester", password: str = "secret"):
        token = base64.b64encode(f"{username}:{password}".encode("utf-8")).decode("ascii")
        return {"Authorization": f"Basic {token}"}

    def _create_plugin(self, plugin_id: str = "TestPlugin", version: str = "1.0.0"):
        plugin_dir = self.storage / "Plugins" / plugin_id
        plugin_dir.mkdir(parents=True, exist_ok=True)
        (plugin_dir / "LATEST_RELEASE").write_text(version, encoding="utf-8")
        (plugin_dir / f"{plugin_id}-{version}.cvxp").write_bytes(b"test-package")
        (plugin_dir / "manifest.json").write_text(
            json.dumps({"id": plugin_id, "name": f"{plugin_id} Name", "description": "test"}),
            encoding="utf-8",
        )
        return plugin_dir

    def _rewrite_with_new_stat(self, path: Path, payload: bytes | str) -> None:
        """Rewrite a fixture and force a distinct NTFS metadata signature."""
        before = path.stat()
        if isinstance(payload, bytes):
            path.write_bytes(payload)
        else:
            path.write_text(payload, encoding="utf-8")
        forced_mtime_ns = before.st_mtime_ns + 2_000_000_000
        os.utime(path, ns=(forced_mtime_ns, forced_mtime_ns))
        after = path.stat()
        self.assertNotEqual(
            (before.st_size, before.st_mtime_ns),
            (after.st_size, after.st_mtime_ns),
        )

    # -------------------------------------------------------------------
    # Plugin index refresh tests
    # -------------------------------------------------------------------

    def test_refresh_all_plugin_index_writes_to_tables(self):
        self._create_plugin("PluginA", "1.0.0")
        self._create_plugin("PluginB", "2.0.0")

        from services.plugin_index import refresh_all_plugin_index
        result = refresh_all_plugin_index(self.cache, self.storage)

        self.assertEqual(result["indexed_count"], 2)
        self.assertEqual(result["deleted_count"], 0)
        self.assertEqual(len(result["errors"]), 0)

        # Verify plugin_index table
        db = self.cache.get_db()
        rows = db.execute("SELECT * FROM plugin_index WHERE is_deleted = 0").fetchall()
        db.close()
        self.assertEqual(len(rows), 2)
        plugin_ids = {r["plugin_id"] for r in rows}
        self.assertEqual(plugin_ids, {"PluginA", "PluginB"})

    def test_refresh_all_plugin_index_marks_deleted_plugins(self):
        self._create_plugin("ExistingPlugin", "1.0.0")

        from services.plugin_index import refresh_all_plugin_index
        refresh_all_plugin_index(self.cache, self.storage)

        # Verify it's in the index
        db = self.cache.get_db()
        row = db.execute(
            "SELECT * FROM plugin_index WHERE plugin_id = 'ExistingPlugin'"
        ).fetchone()
        self.assertEqual(row["is_deleted"], 0)
        db.close()

        # Remove the plugin directory
        import shutil
        shutil.rmtree(self.storage / "Plugins" / "ExistingPlugin")

        # Refresh again
        result = refresh_all_plugin_index(self.cache, self.storage)
        self.assertEqual(result["deleted_count"], 1)

        db = self.cache.get_db()
        row = db.execute(
            "SELECT * FROM plugin_index WHERE plugin_id = 'ExistingPlugin'"
        ).fetchone()
        self.assertEqual(row["is_deleted"], 1)
        db.close()

    def test_offline_plugin_root_preserves_registered_plugins_and_packages(self):
        from services.plugin_index import get_plugin_index_state, refresh_all_plugin_index

        self._create_plugin("ExistingPlugin", "1.0.0")
        refresh_all_plugin_index(self.cache, self.storage)
        previous = get_plugin_index_state(self.cache)

        result = refresh_all_plugin_index(self.cache, self.root / "unavailable-storage")

        self.assertEqual(result["status"], "error")
        self.assertEqual(result["deleted_count"], 0)
        self.assertTrue(result["errors"])
        state = get_plugin_index_state(self.cache)
        self.assertEqual(state["signature"], previous["signature"])
        self.assertEqual(state["item_count"], 1)
        with closing(self.cache.get_read_db()) as db:
            self.assertEqual(db.execute("SELECT is_deleted FROM plugin_index WHERE plugin_id = 'ExistingPlugin'").fetchone()[0], 0)
            self.assertEqual(db.execute("SELECT is_deleted FROM package_index WHERE plugin_id = 'ExistingPlugin'").fetchone()[0], 0)

    def test_refresh_rechecks_root_before_marking_missing_plugins_deleted(self):
        from services.plugin_index import get_plugin_catalog_from_index, refresh_all_plugin_index

        self._create_plugin("ExistingPlugin", "1.0.0")
        refresh_all_plugin_index(self.cache, self.storage)
        plugins = self.storage / "Plugins"
        original_stat = Path.stat

        def stat_after_census(path, *args, **kwargs):
            if path == plugins:
                raise OSError("Plugin root disconnected after census")
            return original_stat(path, *args, **kwargs)

        with (
            patch("services.plugin_index.os.scandir") as census,
            patch.object(Path, "stat", stat_after_census),
        ):
            census.return_value.__enter__.return_value = iter(())
            result = refresh_all_plugin_index(self.cache, self.storage)

        self.assertEqual(result["status"], "error")
        self.assertEqual(result["deleted_count"], 0)
        self.assertEqual([plugin["id"] for plugin in get_plugin_catalog_from_index(self.cache, {})], ["ExistingPlugin"])

    def test_refresh_single_plugin_writes_index(self):
        self._create_plugin("SinglePlugin", "1.0.0")

        from services.plugin_index import refresh_plugin_index
        result = refresh_plugin_index(self.cache, self.storage, "SinglePlugin")

        self.assertIsNotNone(result)
        self.assertEqual(result["plugin_id"], "SinglePlugin")
        self.assertEqual(result["latest_version"], "1.0.0")

        # Verify package_index
        db = self.cache.get_db()
        pkgs = db.execute(
            "SELECT * FROM package_index WHERE plugin_id = 'SinglePlugin' AND is_deleted = 0"
        ).fetchall()
        db.close()
        self.assertGreaterEqual(len(pkgs), 1)

    def test_refresh_plugin_missing_dir_marks_deleted(self):
        from services.plugin_index import is_plugin_index_populated, refresh_plugin_index
        result = refresh_plugin_index(self.cache, self.storage, "NonExistent")
        self.assertIsNone(result)

        db = self.cache.get_db()
        row = db.execute(
            "SELECT * FROM plugin_index WHERE plugin_id = 'NonExistent'"
        ).fetchone()
        db.close()
        self.assertIsNotNone(row)
        self.assertEqual(row["is_deleted"], 1)
        self.assertFalse(is_plugin_index_populated(self.cache))

    def test_retention_preserves_different_bytes_with_same_name_and_size(self):
        from plugin_marketplace import reconcile_plugin_package_history

        plugin_dir = self._create_plugin("RetentionPlugin", "2.0.0")
        history = self.storage / "History" / "Plugins" / "RetentionPlugin"
        history.mkdir(parents=True)
        filename = "RetentionPlugin-1.0.0.cvxp"
        (history / filename).write_bytes(b"old")
        (plugin_dir / filename).write_bytes(b"new")

        moved = reconcile_plugin_package_history(self.storage, "RetentionPlugin", keep_latest=1)

        self.assertEqual(len(moved), 1)
        self.assertEqual((history / filename).read_bytes(), b"old")
        self.assertEqual((self.storage / moved[0]["to"]).read_bytes(), b"new")

    # -------------------------------------------------------------------
    # API reads from index
    # -------------------------------------------------------------------

    def test_api_plugins_reads_from_plugin_index(self):
        self._create_plugin("IndexPlugin", "1.0.0")

        from services.plugin_index import get_plugin_catalog_from_index, refresh_all_plugin_index
        refresh_all_plugin_index(self.cache, self.storage)

        # Now the index is populated. API should read from it.
        with (
            patch("services.plugin_index.scan_plugin_catalog", side_effect=AssertionError("should not scan disk")),
            patch("marketplace_services.get_plugin_catalog_from_index", wraps=get_plugin_catalog_from_index) as catalog_read,
        ):
            response = self.client.get("/api/plugins")

        self.assertEqual(catalog_read.call_count, 1)
        self.assertTrue(catalog_read.call_args.kwargs["summary_only"])
        self.assertEqual(response.status_code, 200)
        items = response.get_json()["items"]
        indexed = next(item for item in items if item["pluginId"] == "IndexPlugin")
        self.assertEqual(indexed["latestVersion"], "1.0.0")

    def test_uninitialized_or_partial_catalog_is_retryable_without_disk_scan(self):
        from services.plugin_index import refresh_plugin_index

        plugin = self._create_plugin("UninitializedPlugin", "1.0.0")
        paths = ("/api/plugins", "/api/plugins/categories", f"/api/plugins/{plugin.name}")
        with patch("services.plugin_index.scan_plugin_catalog", side_effect=AssertionError("GET scanned storage")):
            initial = [self.client.get(path) for path in paths]
        refresh_plugin_index(self.cache, self.storage, plugin.name)
        with patch("services.plugin_index.build_plugin_summary_from_disk", side_effect=AssertionError("GET opened storage")):
            partial = [self.client.get(path) for path in paths]
        for response in initial + partial:
            self.assertEqual(response.status_code, 503)
            self.assertEqual(response.headers["Retry-After"], "5")
            self.assertEqual(response.headers["Cache-Control"], "no-store")

    def test_complete_empty_catalog_has_empty_list_and_missing_plugin_until_refresh(self):
        from services.plugin_index import refresh_all_plugin_index

        self.assertEqual(refresh_all_plugin_index(self.cache, self.storage)["status"], "ready")
        plugin = self._create_plugin("ManuallyCopiedPlugin", "1.0.0")
        with patch("services.plugin_index.scan_plugin_catalog", side_effect=AssertionError("GET accessed storage")):
            empty = self.client.get("/api/plugins")
            missing = self.client.get(f"/api/plugins/{plugin.name}")
        self.assertEqual(empty.status_code, 200)
        self.assertEqual(empty.json["items"], [])
        self.assertEqual(empty.json["totalCount"], 0)
        self.assertEqual(missing.status_code, 404)
        self.assertEqual(refresh_all_plugin_index(self.cache, self.storage)["indexed_count"], 1)
        self.assertEqual(self.client.get(f"/api/plugins/{plugin.name}").status_code, 200)

    def test_catalog_read_failure_is_retryable_without_disk_scan(self):
        from services.plugin_index import refresh_all_plugin_index

        plugin = self._create_plugin("UnavailablePlugin", "1.0.0")
        refresh_all_plugin_index(self.cache, self.storage)
        with patch.object(marketplace_app._cache, "get_read_db", side_effect=sqlite3.OperationalError("offline")):
            for path in ("/api/plugins", "/api/plugins/categories", f"/api/plugins/{plugin.name}"):
                with self.subTest(path=path):
                    response = self.client.get(path)
                    self.assertEqual(response.status_code, 503, response.data)
                    self.assertEqual(response.headers["Cache-Control"], "no-store")

    def test_indexed_catalog_summary_uses_read_only_db_and_preserves_full_catalog_documents(self):
        from services.plugin_index import get_plugin_catalog_from_index, refresh_plugin_index

        plugin = self._create_plugin("IndexPlugin", "1.0.0")
        (plugin / "README.md").write_text("README fixture", encoding="utf-8")
        (plugin / "CHANGELOG.md").write_text("CHANGELOG fixture", encoding="utf-8")
        refresh_plugin_index(self.cache, self.storage, plugin.name)

        with patch.object(self.cache, "get_db", side_effect=AssertionError("expected read-only SQLite")):
            summaries = get_plugin_catalog_from_index(self.cache, {plugin.name: 7}, summary_only=True)
            full = get_plugin_catalog_from_index(self.cache, {plugin.name: 7})

        self.assertEqual(len(summaries), 1)
        self.assertEqual(len(full), 1)
        summary = summaries[0]
        self.assertEqual(summary, {name: full[0][name] for name in summary})
        self.assertEqual(summary["id"], plugin.name)
        self.assertEqual(summary["version"], "1.0.0")
        self.assertEqual(summary["total_downloads"], 7)
        self.assertNotIn("readme", summary)
        self.assertNotIn("changelog", summary)
        self.assertNotIn("source_manifest_path", summary)
        self.assertEqual(full[0]["readme"], "README fixture")
        self.assertEqual(full[0]["changelog"], "CHANGELOG fixture")

    # -------------------------------------------------------------------
    # Issue 1: Detail API compatibility after index refresh
    # -------------------------------------------------------------------

    def test_detail_api_compatible_after_index_refresh(self):
        """After refresh_all_plugin_index, /api/plugins/<id> must return 200
        with all required fields: latestVersion, requiresVersion, has_icon, etc."""
        plugin_dir = self._create_plugin("DetailPlugin", "2.0.0")
        (plugin_dir / "manifest.json").write_text(
            json.dumps({
                "id": "DetailPlugin",
                "name": "Detail Plugin",
                "description": "detail test",
                "requires": "2026.01",
                "author": "TestAuthor",
                "category": "Tools",
            }),
            encoding="utf-8",
        )

        from services.plugin_index import refresh_all_plugin_index
        refresh_all_plugin_index(self.cache, self.storage)

        response = self.client.get("/api/plugins/DetailPlugin")
        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertEqual(payload["latestVersion"], "2.0.0")
        self.assertEqual(payload["requiresVersion"], "2026.01")
        self.assertEqual(payload["pluginId"], "DetailPlugin")
        self.assertEqual(payload["name"], "Detail Plugin")
        self.assertEqual(payload["author"], "TestAuthor")
        self.assertEqual(payload["category"], "Tools")
        self.assertIn("totalDownloads", payload)
        self.assertIn("readme", payload)
        self.assertIn("readmeHtml", payload)
        self.assertIn("changelog", payload)
        self.assertIn("changelogHtml", payload)
        self.assertIn("relatedDocs", payload)
        self.assertIn("versions", payload)
        self.assertIn("archivedVersions", payload)
        self.assertIn("currentPackageCount", payload)
        self.assertIn("historicalPackageCount", payload)
        self.assertIn("iconUrl", payload)

    def test_detail_api_sorts_indexed_package_versions_numerically(self):
        plugin_id = "NumericVersionPlugin"
        self._create_plugin(plugin_id, "1.1.7.81")
        history_dir = self.storage / "History" / "Plugins" / plugin_id
        history_dir.mkdir(parents=True)
        for version in ("1.1.7.80", "1.1.7.8", "1.1.7.79"):
            (history_dir / f"{plugin_id}-{version}.cvxp").write_bytes(
                version.encode("ascii")
            )

        from services.plugin_index import refresh_all_plugin_index
        refresh_all_plugin_index(self.cache, self.storage)

        response = self.client.get(f"/api/plugins/{plugin_id}")

        self.assertEqual(response.status_code, 200)
        self.assertEqual(
            [item["version"] for item in response.get_json()["archivedVersions"]],
            ["1.1.7.80", "1.1.7.79", "1.1.7.8"],
        )

    def test_plugin_detail_preserves_old_package_host_requirement_after_publish(self):
        plugin_id = "PluginHostCompatibility"
        plugin_dir = self._create_plugin(plugin_id, "2.0.0")
        (plugin_dir / "manifest.json").write_text(
            json.dumps({"id": plugin_id, "requires": "1.4.18.1"}), encoding="utf-8",
        )
        history_dir = self.storage / "History" / "Plugins" / plugin_id
        history_dir.mkdir(parents=True)
        old_package = history_dir / f"{plugin_id}-1.0.0.cvxp"
        with zipfile.ZipFile(old_package, "w") as archive:
            archive.writestr(
                f"{plugin_id}/manifest.json",
                json.dumps({"id": plugin_id, "RequiresVersion": "1.4.17.116"}),
            )
        # Older bundles without a readable manifest still use the site metadata.
        (history_dir / f"{plugin_id}-0.9.0.cvxp").write_bytes(b"old-package")

        from services.plugin_index import refresh_all_plugin_index
        refresh_all_plugin_index(self.cache, self.storage)

        url = f"/api/plugins/{plugin_id}"
        with (
            patch("services.plugin_index.build_plugin_summary_from_disk", side_effect=AssertionError("Indexed detail used discovery")),
            patch("services.plugin_package_requirements._capture_package_requirement", side_effect=AssertionError("Indexed detail opened a package")),
        ):
            response = self.client.get(f"{url}?view=update")
            self.assertEqual(response.status_code, 200)
            update = response.get_json()
            first_full = self.client.get(url)
            self.assertEqual(first_full.status_code, 200)
            detail = first_full.get_json()
            compact = self.client.get(f"{url}?view=compact")
            self.assertEqual(compact.status_code, 200)
            self.assertEqual(compact.get_json()["archivedVersions"], detail["archivedVersions"])

        for payload in (update, detail):
            self.assertEqual(payload["requiresVersion"], "1.4.18.1")
            self.assertEqual(payload["versions"][0]["requiresVersion"], "1.4.18.1")
            self.assertEqual(
                [(item["version"], item["requiresVersion"]) for item in payload["archivedVersions"]],
                [("1.0.0", "1.4.17.116"), ("0.9.0", "1.4.18.1")],
            )

        with closing(self.cache.get_db()) as db, db:
            db.execute("DELETE FROM plugin_package_requirements")
        with patch("services.plugin_package_requirements._capture_package_requirement", side_effect=AssertionError("Pending requirements used disk")):
            pending = self.client.get(f"{url}?view=update")
        self.assertEqual(pending.status_code, 503)
        self.assertEqual(pending.headers["Retry-After"], "5")
        self.assertEqual(pending.headers["Cache-Control"], "no-store")

        from services.plugin_package_requirements import backfill_package_requirements
        self.assertGreater(backfill_package_requirements(self.cache, self.storage), 0)
        self.assertEqual(self.client.get(f"{url}?view=update").get_json()["archivedVersions"], update["archivedVersions"])

    # -------------------------------------------------------------------
    # Issue 2: fileHash present in detail after index refresh
    # -------------------------------------------------------------------

    def test_detail_returns_file_hash_after_index_refresh(self):
        """Detail endpoint must return fileHash even when reading from index."""
        plugin_dir = self._create_plugin("HashPlugin", "1.0.0")
        (plugin_dir / "manifest.json").write_text(
            json.dumps({"id": "HashPlugin", "name": "Hash Plugin"}),
            encoding="utf-8",
        )

        from services.plugin_index import refresh_all_plugin_index
        refresh_all_plugin_index(self.cache, self.storage)

        response = self.client.get("/api/plugins/HashPlugin")
        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertTrue(payload["versions"], "Should have versions")
        self.assertTrue(payload["versions"][0].get("fileHash"), "fileHash should be present")

        db = self.cache.get_db()
        row = db.execute(
            "SELECT file_hash, file_signature FROM package_index WHERE plugin_id = 'HashPlugin' AND is_deleted = 0"
        ).fetchone()
        db.close()
        self.assertEqual(row["file_hash"], payload["versions"][0]["fileHash"])
        self.assertTrue(row["file_signature"])

    def test_detail_get_never_computes_missing_hash(self):
        self._create_plugin("PendingHash", "1.0.0")
        from services.plugin_index import refresh_all_plugin_index
        refresh_all_plugin_index(self.cache, self.storage)
        db = self.cache.get_db()
        db.execute("UPDATE package_index SET file_hash = '' WHERE plugin_id = 'PendingHash'")
        db.commit()
        db.close()

        with patch("plugin_marketplace._compute_file_hash", side_effect=AssertionError("GET must not hash")):
            response = self.client.get("/api/plugins/PendingHash")

        self.assertEqual(response.status_code, 200)
        version = response.get_json()["versions"][0]
        self.assertTrue(version["hashPending"])
        self.assertIsNone(version["fileHash"])

    def test_refresh_reuses_hash_when_package_signature_is_unchanged(self):
        self._create_plugin("ReuseHash", "1.0.0")
        from services.plugin_index import refresh_plugin_index
        refresh_plugin_index(self.cache, self.storage, "ReuseHash")

        with patch("plugin_marketplace._compute_file_hash", side_effect=AssertionError("unchanged file must reuse hash")):
            refresh_plugin_index(self.cache, self.storage, "ReuseHash")

    def test_refresh_recomputes_hash_when_package_signature_changes(self):
        plugin_dir = self._create_plugin("ChangedHash", "1.0.0")
        from services.plugin_index import refresh_plugin_index
        refresh_plugin_index(self.cache, self.storage, "ChangedHash")
        package = plugin_dir / "ChangedHash-1.0.0.cvxp"
        package.write_bytes(b"changed-package-payload")

        with patch("plugin_marketplace._compute_file_hash", return_value="replacement-hash") as compute_hash:
            refresh_plugin_index(self.cache, self.storage, "ChangedHash")

        compute_hash.assert_called_once_with(package)
        db = self.cache.get_db()
        row = db.execute(
            "SELECT file_hash FROM package_index WHERE plugin_id = 'ChangedHash' AND is_deleted = 0"
        ).fetchone()
        db.close()
        self.assertEqual(row["file_hash"], "replacement-hash")

    def test_changed_package_hash_failure_clears_stale_hash_and_reports_pending(self):
        plugin_dir = self._create_plugin("FailedHash", "1.0.0")
        from services.plugin_index import refresh_all_plugin_index, refresh_plugin_index
        refresh_all_plugin_index(self.cache, self.storage)
        package = plugin_dir / "FailedHash-1.0.0.cvxp"
        package.write_bytes(b"changed-package-that-cannot-be-hashed")

        with patch("plugin_marketplace._compute_file_hash", return_value=None):
            refresh_plugin_index(self.cache, self.storage, "FailedHash")

        db = self.cache.get_db()
        row = db.execute(
            "SELECT file_hash, file_signature FROM package_index WHERE plugin_id = 'FailedHash' AND is_deleted = 0"
        ).fetchone()
        db.close()
        self.assertEqual(row["file_hash"], "")
        self.assertTrue(row["file_signature"])
        with patch("plugin_marketplace._compute_file_hash", side_effect=AssertionError("GET must not hash")):
            response = self.client.get("/api/plugins/FailedHash")
        version = response.get_json()["versions"][0]
        self.assertTrue(version["hashPending"])
        self.assertIsNone(version["fileHash"])

    def test_upsert_does_not_replace_good_hash_with_empty_value(self):
        self._create_plugin("KeepHash", "1.0.0")
        from services.plugin_index import _upsert_package, refresh_plugin_index
        refresh_plugin_index(self.cache, self.storage, "KeepHash")
        db = self.cache.get_db()
        original = db.execute(
            "SELECT * FROM package_index WHERE plugin_id = 'KeepHash' AND is_deleted = 0"
        ).fetchone()
        _upsert_package(
            db,
            "KeepHash",
            {
                "version": original["version"],
                "filename": original["filename"],
                "relative_path": original["relative_path"],
                "size": original["size"],
                "modified": original["modified"],
                "fileHash": "",
                "fileSignature": "",
            },
            "current",
            original["indexed_at"],
            self.storage,
        )
        db.commit()
        updated = db.execute(
            "SELECT file_hash, file_signature FROM package_index WHERE relative_path = ?",
            (original["relative_path"],),
        ).fetchone()
        db.close()

        self.assertEqual(updated["file_hash"], original["file_hash"])
        self.assertEqual(updated["file_signature"], original["file_signature"])

    def test_startup_check_backfills_active_packages_missing_file_metadata(self):
        self._create_plugin("StartupHash", "1.0.0")
        from services.plugin_index import refresh_all_plugin_index
        from services.scheduler import _run_startup_check
        refresh_all_plugin_index(self.cache, self.storage)
        updates = (
            "UPDATE package_index SET file_hash = '' WHERE plugin_id = 'StartupHash'",
            "UPDATE package_index SET file_signature = NULL WHERE plugin_id = 'StartupHash'",
        )
        for update in updates:
            with self.subTest(update=update):
                with closing(self.cache.get_db()) as db, db:
                    db.execute(update)
                with patch("services.artifact_index.startup_check_all_indexes", return_value="artifacts ready"):
                    summary = _run_startup_check(self.cache, self.storage, self.cache.get_db)
                with closing(self.cache.get_read_db()) as db:
                    row = db.execute(
                        "SELECT file_hash, file_signature FROM package_index "
                        "WHERE plugin_id = 'StartupHash' AND is_deleted = 0"
                    ).fetchone()
                self.assertIn("hashes backfilled", summary)
                self.assertTrue(row["file_hash"])
                self.assertTrue(row["file_signature"])

    def test_startup_uses_existing_plugin_index_to_backfill_missing_icons(self):
        from services.plugin_index import refresh_all_plugin_index
        from services.scheduler import _CatalogCheck, _run_startup_check

        self._create_plugin("StartupIcon", "1.0.0")
        refresh_all_plugin_index(self.cache, self.storage)
        with (
            patch("services.artifact_index.startup_check_all_indexes", return_value="artifacts ready"),
            patch("services.scheduler._check_spectrum_tool_snapshot", return_value=_CatalogCheck("Spectrum ready")),
            patch("services.plugin_index.refresh_all_plugin_index", side_effect=AssertionError("should not rescan plugins")),
            patch("services.plugin_icon_snapshot.backfill_plugin_icons", return_value=1) as backfill,
        ):
            summary = _run_startup_check(self.cache, self.storage, lambda: self.fail("unexpected download count scan"))

        backfill.assert_called_once_with(self.cache, self.storage)
        self.assertIn("plugins: already populated", summary)
        self.assertIn("plugin icons: 1 backfilled", summary)
        self.assertIn("artifacts ready", summary)

    # -------------------------------------------------------------------
    # Issue 3: index_state.signature written after refresh
    # -------------------------------------------------------------------

    def test_index_state_signature_written_after_refresh(self):
        """A full refresh records the observed catalog signature."""
        self._create_plugin("SigPlugin", "1.0.0")

        from services.plugin_index import refresh_all_plugin_index, get_plugin_index_state
        refresh_all_plugin_index(self.cache, self.storage)

        state = get_plugin_index_state(self.cache)
        self.assertIsNotNone(state)
        self.assertTrue(state.get("signature"), "signature should be non-empty")

    def test_plugin_index_check_no_change_skips_refresh(self):
        """Second plugin_index_check should detect no changes and skip refresh."""
        self._create_plugin("CheckPlugin", "1.0.0")

        from services.plugin_index import refresh_all_plugin_index
        from services.scheduler import _run_plugin_index_check
        refresh_all_plugin_index(self.cache, self.storage)

        with (
            patch("services.plugin_index.refresh_all_plugin_index", side_effect=AssertionError("should not rescan plugins")),
            patch("services.plugin_icon_snapshot.backfill_plugin_icons", side_effect=(1, 0)) as backfill,
        ):
            result1 = _run_plugin_index_check(self.cache, self.storage, lambda: self.cache.get_db())
            result2 = _run_plugin_index_check(self.cache, self.storage, lambda: self.cache.get_db())

        self.assertEqual(result1.summary, "No changes detected; plugin icons: 1 backfilled")
        self.assertEqual(result2.summary, "No changes detected")
        self.assertEqual(backfill.call_count, 2)

    def test_plugin_summary_signature_is_stat_only_and_covers_summary_inputs(self):
        plugin_dir = self._create_plugin("SignatureOnly", "1.0.0")
        (plugin_dir / "README.md").write_text("readme", encoding="utf-8")
        (plugin_dir / "CHANGELOG.md").write_text("changelog", encoding="utf-8")
        history_dir = self.storage / "History" / "Plugins" / "SignatureOnly"
        history_dir.mkdir(parents=True)
        (history_dir / "SignatureOnly-0.9.0.cvxp").write_bytes(b"history")

        from plugin_marketplace import plugin_summary_signature, read_plugin_catalog_signature, scan_plugin_catalog
        with patch("plugin_marketplace._compute_file_hash", side_effect=AssertionError("signature must not hash")) as compute_hash:
            summary_signature = plugin_summary_signature(self.storage, "SignatureOnly")
            with patch("plugin_marketplace.os.scandir", wraps=os.scandir) as scan_directory:
                inventory = scan_plugin_catalog(self.storage)

        compute_hash.assert_not_called()
        self.assertIn("README.md:", summary_signature)
        self.assertIn("CHANGELOG.md:", summary_signature)
        self.assertIn("history:SignatureOnly-0.9.0.cvxp:", summary_signature)
        self.assertEqual(inventory.signatures["SignatureOnly"], summary_signature)
        self.assertEqual(read_plugin_catalog_signature(inventory.signature), {
            "SignatureOnly": hashlib.sha256(summary_signature.encode()).hexdigest(),
        })
        self.assertEqual([call.args[0] for call in scan_directory.call_args_list], [self.storage / "Plugins", plugin_dir, history_dir])

    def test_inaccessible_history_is_not_interpreted_as_a_missing_archive(self):
        from services.plugin_index import get_plugin_index_state, refresh_all_plugin_index
        from services.scheduler import _run_plugin_index_check

        self._create_plugin("HistoryPlugin", "1.0.0")
        history = self.storage / "History" / "Plugins" / "HistoryPlugin"
        history.mkdir(parents=True)
        (history / "HistoryPlugin-0.9.0.cvxp").write_bytes(b"prior archive")
        refresh_all_plugin_index(self.cache, self.storage)
        previous = get_plugin_index_state(self.cache)["signature"]
        scandir = os.scandir

        def deny_history(path):
            if path == history:
                raise PermissionError("Archive storage unavailable")
            return scandir(path)

        with patch("plugin_marketplace.os.scandir", side_effect=deny_history):
            with self.assertRaisesRegex(PermissionError, "Archive storage unavailable"):
                _run_plugin_index_check(self.cache, self.storage, self.cache.get_db)
        self.assertEqual(get_plugin_index_state(self.cache)["signature"], previous)
        with closing(self.cache.get_read_db()) as db:
            row = db.execute("SELECT is_deleted FROM package_index WHERE version = '0.9.0'").fetchone()
            self.assertEqual(row["is_deleted"], 0)

    def test_changed_patrol_reuses_initial_inventory_and_reads_only_affected_plugin(self):
        from plugin_marketplace import scan_plugin_catalog
        from services.plugin_index import get_plugin_index_state, refresh_all_plugin_index, refresh_plugin_index
        from services.scheduler import _run_plugin_index_check

        changed = self._create_plugin("ChangedPlugin", "1.0.0")
        self._create_plugin("UnchangedPlugin", "1.0.0")
        refresh_all_plugin_index(self.cache, self.storage)
        (changed / "README.md").write_text("updated documentation", encoding="utf-8")

        with (
            patch("plugin_marketplace.scan_plugin_catalog", wraps=scan_plugin_catalog) as initial_scan,
            patch("services.plugin_index.scan_plugin_catalog", wraps=scan_plugin_catalog) as post_scan,
            patch("services.plugin_index.refresh_plugin_index", wraps=refresh_plugin_index) as refresh,
        ):
            result = _run_plugin_index_check(self.cache, self.storage, self.cache.get_db)

        initial_scan.assert_called_once_with(self.storage)
        post_scan.assert_called_once_with(self.storage)
        self.assertEqual([call.args[2] for call in refresh.call_args_list], ["ChangedPlugin"])
        self.assertIn("1 indexed", result.summary)
        self.assertEqual(get_plugin_index_state(self.cache)["item_count"], 2)

    def test_patrol_revisits_plugin_when_late_file_signature_matches_changed_files(self):
        from services import plugin_index
        from services.scheduler import _run_plugin_index_check

        changed = self._create_plugin("RacedPlugin", "1.0.0")
        self._create_plugin("UnchangedPlugin", "1.0.0")
        readme = changed / "README.md"
        readme.write_text("first version", encoding="utf-8")
        plugin_index.refresh_all_plugin_index(self.cache, self.storage)
        self._rewrite_with_new_stat(readme, "second version")
        build_summary = plugin_index.build_plugin_summary_from_disk

        def read_then_mutate(storage, plugin_id, **kwargs):
            summary = build_summary(storage, plugin_id, **kwargs)
            self.assertEqual(plugin_id, "RacedPlugin")
            self._rewrite_with_new_stat(readme, "third version")
            return summary

        with patch("services.plugin_index.build_plugin_summary_from_disk", side_effect=read_then_mutate):
            result = _run_plugin_index_check(self.cache, self.storage, self.cache.get_db)
        self.assertIn("changes queued for next check", result.summary.lower())

        with patch("services.plugin_index.build_plugin_summary_from_disk", wraps=build_summary) as refresh:
            result = _run_plugin_index_check(self.cache, self.storage, self.cache.get_db)
        self.assertEqual([call.args[1] for call in refresh.call_args_list], ["RacedPlugin"])
        self.assertIn("1 indexed", result.summary)
        with closing(self.cache.get_read_db()) as db:
            self.assertEqual(db.execute("SELECT readme FROM plugin_index WHERE plugin_id = 'RacedPlugin'").fetchone()[0], "third version")

    def test_patrol_does_not_delete_plugin_created_after_post_inventory(self):
        from plugin_marketplace import scan_plugin_catalog
        from services.plugin_index import refresh_all_plugin_index

        plugin_dir = self._create_plugin("RelaunchedPlugin", "1.0.0")
        refresh_all_plugin_index(self.cache, self.storage)
        for path in plugin_dir.iterdir():
            path.unlink()
        plugin_dir.rmdir()
        inventory = scan_plugin_catalog(self.storage)

        def scan_then_create(storage):
            result = scan_plugin_catalog(storage)
            self._create_plugin("RelaunchedPlugin", "2.0.0")
            return result

        with patch("services.plugin_index.scan_plugin_catalog", side_effect=scan_then_create):
            result = refresh_all_plugin_index(self.cache, self.storage, patrol_inventory=inventory)
        self.assertEqual(result["deleted_count"], 0)
        with closing(self.cache.get_read_db()) as db:
            self.assertEqual(db.execute("SELECT is_deleted FROM plugin_index WHERE plugin_id = 'RelaunchedPlugin'").fetchone()[0], 0)

    def test_first_patrol_after_legacy_aggregate_runs_full_refresh(self):
        from services.plugin_index import refresh_all_plugin_index, refresh_plugin_index
        from services.scheduler import _run_plugin_index_check

        self._create_plugin("ExistingPlugin", "1.0.0")
        refresh_all_plugin_index(self.cache, self.storage)
        self.cache.index_states.update("plugins", status="ready", signature="legacy signature", item_count=1)
        with patch("services.plugin_index.refresh_plugin_index", wraps=refresh_plugin_index) as refresh:
            self.assertIn("1 indexed", _run_plugin_index_check(self.cache, self.storage, self.cache.get_db).summary)
            self.assertEqual(_run_plugin_index_check(self.cache, self.storage, self.cache.get_db).summary, "No changes detected")
        refresh.assert_called_once()

    def test_per_plugin_refresh_hides_previous_row_while_first_release_is_pending(self):
        from services.plugin_index import refresh_all_plugin_index, refresh_plugin_index

        plugin_dir = self._create_plugin("FirstPendingPlugin", "1.0.0")
        refresh_all_plugin_index(self.cache, self.storage)
        (plugin_dir / "LATEST_RELEASE").unlink()
        with patch("storage_uploads.is_plugin_first_release_pending", return_value=True):
            self.assertIsNone(refresh_plugin_index(self.cache, self.storage, "FirstPendingPlugin"))
        self.assertTrue(plugin_dir.is_dir())
        with closing(self.cache.get_read_db()) as db:
            self.assertEqual(db.execute("SELECT is_deleted FROM plugin_index WHERE plugin_id = 'FirstPendingPlugin'").fetchone()[0], 1)

    def test_periodic_check_refreshes_readme_and_changelog_edits(self):
        plugin_dir = self._create_plugin("DocsPlugin", "1.0.0")
        readme_path = plugin_dir / "README.md"
        changelog_path = plugin_dir / "CHANGELOG.md"
        readme_path.write_text("old readme", encoding="utf-8")
        changelog_path.write_text("old changelog", encoding="utf-8")

        from services.plugin_index import refresh_all_plugin_index
        from services.scheduler import _run_plugin_index_check
        refresh_all_plugin_index(self.cache, self.storage)

        self._rewrite_with_new_stat(readme_path, "new readme content")
        readme_result = _run_plugin_index_check(
            self.cache, self.storage, lambda: self.cache.get_db()
        )
        self.assertIn("Refreshed", readme_result.summary)

        self._rewrite_with_new_stat(changelog_path, "new changelog content")
        changelog_result = _run_plugin_index_check(
            self.cache, self.storage, lambda: self.cache.get_db()
        )
        self.assertIn("Refreshed", changelog_result.summary)

        db = self.cache.get_db()
        row = db.execute(
            "SELECT readme, changelog FROM plugin_index WHERE plugin_id = 'DocsPlugin'"
        ).fetchone()
        db.close()
        self.assertEqual(row["readme"], "new readme content")
        self.assertEqual(row["changelog"], "new changelog content")

    def test_periodic_check_detects_same_name_history_package_overwrite(self):
        self._create_plugin("HistoryOverwrite", "1.0.0")
        history_dir = self.storage / "History" / "Plugins" / "HistoryOverwrite"
        history_dir.mkdir(parents=True)
        package_path = history_dir / "HistoryOverwrite-0.9.0.cvxp"
        package_path.write_bytes(b"old")

        from services.plugin_index import refresh_all_plugin_index
        from services.scheduler import _run_plugin_index_check
        refresh_all_plugin_index(self.cache, self.storage)

        db = self.cache.get_db()
        before = db.execute(
            """SELECT size, file_hash, file_signature FROM package_index
               WHERE plugin_id = 'HistoryOverwrite'
                 AND filename = 'HistoryOverwrite-0.9.0.cvxp'
                 AND is_deleted = 0"""
        ).fetchone()
        db.close()

        # Keep both the path and size unchanged.  NTFS directory mtime and
        # package count are therefore insufficient; the file mtime must be in
        # the catalog signature.
        self._rewrite_with_new_stat(package_path, b"new")
        result = _run_plugin_index_check(
            self.cache, self.storage, lambda: self.cache.get_db()
        )
        self.assertIn("Refreshed", result.summary)

        db = self.cache.get_db()
        row = db.execute(
            """SELECT size, file_hash, file_signature FROM package_index
               WHERE plugin_id = 'HistoryOverwrite'
                 AND filename = 'HistoryOverwrite-0.9.0.cvxp'
                 AND is_deleted = 0"""
        ).fetchone()
        db.close()
        self.assertEqual(row["size"], before["size"])
        self.assertNotEqual(row["file_signature"], before["file_signature"])
        self.assertNotEqual(row["file_hash"], before["file_hash"])

    def test_full_refresh_persists_pre_scan_signature_when_file_changes_mid_scan(self):
        plugin_dir = self._create_plugin("RacePlugin", "1.0.0")
        readme_path = plugin_dir / "README.md"
        readme_path.write_text("before scan", encoding="utf-8")

        import services.plugin_index as plugin_index_service
        from plugin_marketplace import scan_plugin_catalog
        from services.scheduler import _run_plugin_index_check

        pre_scan_signature = scan_plugin_catalog(self.storage).signature
        original_refresh = plugin_index_service.refresh_plugin_index

        def refresh_then_mutate(*args, **kwargs):
            summary = original_refresh(*args, **kwargs)
            self._rewrite_with_new_stat(readme_path, "changed during full refresh")
            return summary

        with patch(
            "services.plugin_index.refresh_plugin_index",
            side_effect=refresh_then_mutate,
        ):
            result = plugin_index_service.refresh_all_plugin_index(
                self.cache, self.storage
            )

        post_scan_signature = scan_plugin_catalog(self.storage).signature
        state = plugin_index_service.get_plugin_index_state(self.cache)
        self.assertNotEqual(pre_scan_signature, post_scan_signature)
        self.assertEqual(state["signature"], pre_scan_signature)
        self.assertTrue(result["changed_during_refresh"])

        db = self.cache.get_db()
        row = db.execute(
            "SELECT readme FROM plugin_index WHERE plugin_id = 'RacePlugin'"
        ).fetchone()
        db.close()
        self.assertEqual(row["readme"], "before scan")

        retry_result = _run_plugin_index_check(
            self.cache, self.storage, lambda: self.cache.get_db()
        )
        self.assertIn("Refreshed", retry_result.summary)
        self.assertIn(
            "No changes detected",
            _run_plugin_index_check(
                self.cache, self.storage, lambda: self.cache.get_db()
            ).summary,
        )

        db = self.cache.get_db()
        row = db.execute(
            "SELECT readme FROM plugin_index WHERE plugin_id = 'RacePlugin'"
        ).fetchone()
        db.close()
        self.assertEqual(row["readme"], "changed during full refresh")

    def test_full_refresh_single_flight_is_nonblocking(self):
        from services.plugin_index import (
            _PLUGIN_FULL_REFRESH_LOCK,
            refresh_all_plugin_index,
        )

        self.assertTrue(_PLUGIN_FULL_REFRESH_LOCK.acquire(blocking=False))
        try:
            result = refresh_all_plugin_index(self.cache, self.storage)
        finally:
            _PLUGIN_FULL_REFRESH_LOCK.release()

        self.assertEqual(result["status"], "skipped")
        self.assertEqual(result["reason"], "refresh_in_progress")

    # -------------------------------------------------------------------
    # Issue 5: Fine-grained scope enforcement
    # -------------------------------------------------------------------

    # -------------------------------------------------------------------
    # Publish triggers index refresh
    # -------------------------------------------------------------------

    def test_publish_triggers_plugin_index_refresh(self):
        # Seed the index first
        self._create_plugin("SeedPlugin", "1.0.0")
        from services.plugin_index import refresh_all_plugin_index
        refresh_all_plugin_index(self.cache, self.storage)

        # Now publish a new plugin
        response = self.client.post(
            "/api/packages/publish",
            headers=self._auth_headers(),
            data={
                "PluginId": "PublishedPlugin",
                "Version": "1.0.0",
                "Name": "Published Plugin",
                "Description": "auto-indexed",
                "package": (io.BytesIO(b"pkg"), "PublishedPlugin-1.0.0.cvxp"),
            },
            content_type="multipart/form-data",
        )
        self.assertEqual(response.status_code, 201)

        # Verify the new plugin is in the index
        db = self.cache.get_db()
        row = db.execute(
            "SELECT * FROM plugin_index WHERE plugin_id = 'PublishedPlugin'"
        ).fetchone()
        db.close()
        self.assertIsNotNone(row)
        self.assertEqual(row["is_deleted"], 0)
        self.assertEqual(row["latest_version"], "1.0.0")

    # -------------------------------------------------------------------
    # Admin API: cache/status
    # -------------------------------------------------------------------

    def test_admin_cache_status_returns_key_fields(self):
        response = self.client.get(
            "/api/admin/cache/status",
            headers=self._auth_headers(),
        )
        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertIn("db_path", payload)
        self.assertIn("cache_entry_count", payload)
        self.assertIn("plugin_index_count", payload)
        self.assertIn("package_index_count", payload)
        self.assertIn("storage_path", payload)

    def test_admin_cache_status_exposes_plugin_index_last_error(self):
        self.cache.index_states.update(
            "plugins",
            status="error",
            finished_at="2026-08-10T04:00:00+00:00",
            error="table plugin_index has no column named readme",
        )

        response = self.client.get(
            "/api/admin/cache/status",
            headers=self._auth_headers(),
        )

        self.assertEqual(response.status_code, 200)
        state = response.get_json()["plugin_index_state"]
        self.assertEqual(state["status"], "error")
        self.assertEqual(
            state["last_error"],
            "table plugin_index has no column named readme",
        )

    def test_admin_cache_status_requires_auth(self):
        response = self.client.get("/api/admin/cache/status")
        self.assertEqual(response.status_code, 401)

    def test_admin_cache_status_accepts_admin_session(self):
        with self.client.session_transaction() as session_state:
            session_state["authenticated"] = True
            session_state["user_authenticated"] = True
            session_state["username"] = "session-admin"
            session_state["role"] = "admin"

        response = self.client.get("/api/admin/cache/status")

        self.assertEqual(response.status_code, 200)

    def test_admin_cache_status_accepts_default_registered_user_permissions(self):
        with self.client.session_transaction() as session_state:
            session_state["user_authenticated"] = True
            session_state["username"] = "ordinary-user"
            session_state["role"] = "user"

        response = self.client.get("/api/admin/cache/status")

        self.assertEqual(response.status_code, 200)

    # -------------------------------------------------------------------
    # Admin API: cache/cleanup
    # -------------------------------------------------------------------

    def test_admin_cache_cleanup_deletes_expired(self):
        # Insert an expired cache entry
        self.cache.set_cache_entry("expired_key", "value", ttl_seconds=0)

        response = self.client.post(
            "/api/admin/cache/cleanup",
            headers=self._auth_headers(),
        )
        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertGreaterEqual(payload["deleted_count"], 1)

        # Verify it's gone
        self.assertIsNone(self.cache.get_cache_entry("expired_key"))

    def test_admin_cache_cleanup_requires_auth(self):
        response = self.client.post("/api/admin/cache/cleanup")
        self.assertEqual(response.status_code, 401)

    # -------------------------------------------------------------------
    # Admin API: index refresh
    # -------------------------------------------------------------------

    def test_admin_index_refresh_all(self):
        self._create_plugin("AdminPlugin", "1.0.0")

        response = self.client.post(
            "/api/admin/index/plugins/refresh",
            headers=self._auth_headers(),
        )
        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertIn("indexed_count", payload)
        self.assertIn("deleted_count", payload)
        self.assertIn("duration_ms", payload)
        self.assertEqual(payload["indexed_count"], 1)

    def test_admin_index_refresh_requires_auth(self):
        response = self.client.post("/api/admin/index/plugins/refresh")
        self.assertEqual(response.status_code, 401)

    def test_admin_index_refresh_single_plugin(self):
        self._create_plugin("RefreshOne", "1.0.0")

        response = self.client.post(
            "/api/admin/index/plugins/RefreshOne/refresh",
            headers=self._auth_headers(),
        )
        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertEqual(payload["pluginId"], "RefreshOne")
        self.assertEqual(payload["status"], "ok")

    def test_admin_index_refresh_single_plugin_not_found(self):
        response = self.client.post(
            "/api/admin/index/plugins/MissingPlugin/refresh",
            headers=self._auth_headers(),
        )
        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertEqual(payload["status"], "not_found")

    # -------------------------------------------------------------------
    # Admin API: stats/overview
    # -------------------------------------------------------------------

    def test_admin_stats_overview(self):
        response = self.client.get(
            "/api/admin/stats/overview",
            headers=self._auth_headers(),
        )
        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertIn("totalDownloads", payload)
        self.assertIn("pluginCount", payload)
        self.assertIn("packageCount", payload)

    # -------------------------------------------------------------------
    # Admin API: audit-log
    # -------------------------------------------------------------------

    def test_admin_audit_log_records_actions(self):
        # Perform an action that writes audit
        self.client.post(
            "/api/admin/cache/cleanup",
            headers=self._auth_headers(),
        )

        response = self.client.get(
            "/api/admin/audit-log",
            headers=self._auth_headers(),
        )
        self.assertEqual(response.status_code, 200)
        entries = response.get_json()["entries"]
        self.assertGreaterEqual(len(entries), 1)
        self.assertEqual(entries[0]["action"], "cache_cleanup")

    # -------------------------------------------------------------------
    # Admin API: jobs
    # -------------------------------------------------------------------

    def test_admin_jobs_list(self):
        from services.scheduler import ensure_default_jobs
        ensure_default_jobs(self.cache)

        response = self.client.get(
            "/api/admin/jobs",
            headers=self._auth_headers(),
        )
        self.assertEqual(response.status_code, 200)
        jobs = response.get_json()
        self.assertGreaterEqual(len(jobs), 1)
        job_ids = {j["id"] for j in jobs}
        self.assertIn("cache_cleanup", job_ids)

    def test_admin_job_run(self):
        from services.scheduler import ensure_default_jobs
        ensure_default_jobs(self.cache)

        response = self.client.post(
            "/api/admin/jobs/cache_cleanup/run",
            headers=self._auth_headers(),
        )
        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertEqual(payload["job_id"], "cache_cleanup")
        self.assertIn(payload["status"], ("success", "error"))

        # Verify job_runs record exists
        db = self.cache.get_db()
        row = db.execute(
            "SELECT * FROM job_runs WHERE job_id = 'cache_cleanup' ORDER BY id DESC LIMIT 1"
        ).fetchone()
        db.close()
        self.assertIsNotNone(row)
        self.assertIn(row["status"], ("success", "error"))

    def test_admin_job_enable_disable(self):
        from services.scheduler import ensure_default_jobs
        ensure_default_jobs(self.cache)

        # Disable
        response = self.client.post(
            "/api/admin/jobs/cache_cleanup/disable",
            headers=self._auth_headers(),
        )
        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.get_json()["status"], "disabled")

        # Enable
        response = self.client.post(
            "/api/admin/jobs/cache_cleanup/enable",
            headers=self._auth_headers(),
        )
        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.get_json()["status"], "enabled")

    # -------------------------------------------------------------------
    # HTTP caching for plugin icon
    # -------------------------------------------------------------------

    def test_plugin_icon_returns_etag(self):
        plugin_dir = self.storage / "Plugins" / "IconPlugin"
        plugin_dir.mkdir(parents=True, exist_ok=True)
        (plugin_dir / "PackageIcon.png").write_bytes(b"icon-bytes")

        response = self.client.get("/plugins/IconPlugin/icon")
        self.assertEqual(response.status_code, 200)
        self.assertIsNotNone(response.headers.get("ETag"))
        self.assertIsNotNone(response.headers.get("Last-Modified"))
        self.assertEqual(response.get_data(), b"icon-bytes")

    def test_plugin_icon_returns_304_on_matching_etag(self):
        plugin_dir = self.storage / "Plugins" / "IconPlugin"
        plugin_dir.mkdir(parents=True, exist_ok=True)
        (plugin_dir / "PackageIcon.png").write_bytes(b"icon-bytes")

        first = self.client.get("/plugins/IconPlugin/icon")
        etag = first.headers.get("ETag")
        self.assertIsNotNone(etag)

        second = self.client.get(
            "/plugins/IconPlugin/icon",
            headers={"If-None-Match": etag},
        )
        self.assertEqual(second.status_code, 304)

    def test_indexed_icon_get_head_and_validators_do_not_read_artifact_storage(self):
        from services.plugin_index import refresh_plugin_index

        plugin_dir = self._create_plugin("IconPlugin")
        (plugin_dir / "PackageIcon.png").write_bytes(b"cached icon bytes")
        refresh_plugin_index(self.cache, self.storage, "IconPlugin")
        url = "/plugins/IconPlugin/icon?indexed=1"
        with (
            patch.object(Path, "stat", side_effect=AssertionError("artifact stat")),
            patch.object(Path, "iterdir", side_effect=AssertionError("artifact scan")),
            patch.object(Path, "read_bytes", side_effect=AssertionError("artifact read")),
            patch.object(marketplace_app._cache, "get_db", side_effect=AssertionError("SQLite writer opened")),
        ):
            first = self.client.get(url)
            self.assertEqual(first.data, b"cached icon bytes")
            head = self.client.head(url)
            self.assertEqual((head.status_code, head.content_length, head.data), (200, len(first.data), b""))
            etag = first.headers["ETag"]
            for validators in ({"If-None-Match": f'"old", W/{etag}'}, {"If-Modified-Since": first.headers["Last-Modified"]}):
                cached = self.client.get(url, headers=validators)
                self.assertEqual((cached.status_code, cached.data, cached.headers["ETag"]), (304, b"", etag))
                self.assertEqual(cached.headers["Cache-Control"], "public, max-age=3600")
            changed = self.client.get(url, headers={
                "If-None-Match": '"old"', "If-Modified-Since": first.headers["Last-Modified"],
            })
            self.assertEqual((changed.status_code, changed.data), (200, first.data))
            missing = self.client.get("/plugins/NoIndex/icon?indexed=1")
            self.assertEqual((missing.status_code, missing.headers["Cache-Control"]), (404, "no-store"))

    def test_existing_index_backfills_icon_from_published_cvxp_with_loose_manifest(self):
        from services.plugin_icon_snapshot import backfill_plugin_icons
        from services.plugin_index import refresh_all_plugin_index

        plugin_dir = self._create_plugin("IconPlugin")
        for version, icon in [("1.0.0", b"published"), ("2.0.0", b"staged")]:
            with zipfile.ZipFile(plugin_dir / f"IconPlugin-{version}.cvxp", "w") as package:
                package.writestr("folder/PackageIcon.png", icon)
        refresh_all_plugin_index(self.cache, self.storage)
        with closing(self.cache.get_db()) as db, db:
            db.execute("DELETE FROM plugin_icon_snapshot")
            db.execute("UPDATE plugin_index SET has_icon = 0")
        self.assertEqual(self.client.get("/plugins/IconPlugin/icon?indexed=1").status_code, 404)
        self.assertEqual(backfill_plugin_icons(self.cache, self.storage), 1)
        self.assertEqual(self.client.get("/plugins/IconPlugin/icon?indexed=1").data, b"published")
        self.assertIsNotNone(self.client.get("/api/plugins?Keyword=IconPlugin").json["items"][0]["iconUrl"])
        with patch("services.plugin_icon_snapshot.capture_plugin_icon", side_effect=AssertionError("already verified")):
            self.assertEqual(backfill_plugin_icons(self.cache, self.storage), 0)

    def test_failed_replacement_preserves_icon_and_backfill_retries_new_signature(self):
        from services.plugin_icon_snapshot import backfill_plugin_icons
        from services.plugin_index import refresh_plugin_index

        plugin_dir = self._create_plugin("IconPlugin")
        icon = plugin_dir / "PackageIcon.png"
        icon.write_bytes(b"old")
        refresh_plugin_index(self.cache, self.storage, "IconPlugin")
        self._rewrite_with_new_stat(icon, b"new icon")
        with patch("services.plugin_icon_snapshot.capture_plugin_icon", return_value=None):
            refresh_plugin_index(self.cache, self.storage, "IconPlugin")
        self.assertEqual(self.client.get("/plugins/IconPlugin/icon?indexed=1").data, b"old")
        self.assertEqual(backfill_plugin_icons(self.cache, self.storage), 1)
        self.assertEqual(self.client.get("/plugins/IconPlugin/icon?indexed=1").data, b"new icon")

    def test_icon_capture_rejects_file_replaced_after_open_even_if_size_matches(self):
        from services.plugin_icon_snapshot import capture_plugin_icon

        plugin_dir = self._create_plugin("IconPlugin")
        icon = plugin_dir / "PackageIcon.png"
        replacement = plugin_dir / "replacement.png"
        icon.write_bytes(b"old")
        replacement.write_bytes(b"new")
        original = icon.stat()
        os.utime(replacement, ns=(original.st_atime_ns, original.st_mtime_ns))
        replacement_meta = replacement.stat()
        stat_path = Path.stat
        icon_stats = iter((original, replacement_meta))

        def observed_stat(path, *args, **kwargs):
            return next(icon_stats) if path == icon else stat_path(path, *args, **kwargs)

        with patch.object(Path, "stat", observed_stat):
            self.assertIsNone(capture_plugin_icon(self.storage, "IconPlugin", "1.0.0", []))

    def test_icon_snapshot_limit_preserves_legacy_url(self):
        from services.plugin_index import refresh_plugin_index

        plugin_dir = self._create_plugin("IconPlugin")
        icon = b"larger than a four byte cap"
        with zipfile.ZipFile(plugin_dir / "IconPlugin-1.0.0.cvxp", "w", zipfile.ZIP_DEFLATED) as package:
            package.writestr("PackageIcon.png", icon)
        with patch("services.plugin_icon_snapshot.MAX_SNAPSHOT_BYTES", 4):
            refresh_plugin_index(self.cache, self.storage, "IconPlugin")
        self.assertEqual(self.client.get("/plugins/IconPlugin/icon?indexed=1").status_code, 404)
        self.assertEqual(self.client.get("/plugins/IconPlugin/icon").data, icon)

    # -------------------------------------------------------------------
    # DB schema: new tables exist
    # -------------------------------------------------------------------

    def test_new_tables_exist(self):
        db = self.cache.get_db()
        tables = {row[0] for row in db.execute(
            "SELECT name FROM sqlite_master WHERE type='table'"
        ).fetchall()}
        db.close()

        for table in ("plugin_index", "package_index", "index_state",
                       "users", "api_keys", "audit_log",
                       "scheduled_jobs", "job_runs"):
            self.assertIn(table, tables, f"Table {table} should exist")

    def test_db_uses_wal_mode(self):
        db = self.cache.get_db()
        mode = db.execute("PRAGMA journal_mode").fetchone()[0]
        db.close()
        self.assertEqual(mode, "wal")

    # -------------------------------------------------------------------
    # Index state tracking
    # -------------------------------------------------------------------

    def test_index_state_updated_after_refresh(self):
        self._create_plugin("StatePlugin", "1.0.0")

        from services.plugin_index import refresh_all_plugin_index, get_plugin_index_state
        refresh_all_plugin_index(self.cache, self.storage)

        state = get_plugin_index_state(self.cache)
        self.assertIsNotNone(state)
        self.assertEqual(state["status"], "ready")
        self.assertGreater(state["item_count"], 0)

    # -------------------------------------------------------------------
    # Audit log writes on publish
    # -------------------------------------------------------------------

    def test_publish_writes_audit_log(self):
        from services.plugin_index import refresh_all_plugin_index
        refresh_all_plugin_index(self.cache, self.storage)
        response = self.client.post(
            "/api/packages/publish",
            headers=self._auth_headers(),
            data={
                "PluginId": "AuditPlugin",
                "Version": "1.0.0",
                "Name": "Audit Plugin",
                "package": (io.BytesIO(b"pkg"), "AuditPlugin-1.0.0.cvxp"),
            },
            content_type="multipart/form-data",
        )
        self.assertEqual(response.status_code, 201)

        entries = self.cache.get_audit_log_page(action="index_refresh_plugin")["entries"]
        self.assertGreaterEqual(len(entries), 1)
        self.assertEqual(entries[0]["target_id"], "AuditPlugin")

    # -------------------------------------------------------------------
    # API Key tests
    # -------------------------------------------------------------------

    def test_create_api_key_returns_plaintext_once(self):
        response = self.client.post(
            "/api/admin/api-keys",
            headers=self._auth_headers(),
            json={"name": "Test Key", "scopes": "cache:read,plugin:publish"},
        )
        self.assertEqual(response.status_code, 201)
        payload = response.get_json()
        self.assertIn("key", payload)
        self.assertTrue(payload["key"].startswith("cvmp_"))
        self.assertEqual(payload["name"], "Test Key")
        self.assertIn("cache:read", payload["scopes"])

    def test_api_key_list_does_not_expose_hash(self):
        self.client.post(
            "/api/admin/api-keys",
            headers=self._auth_headers(),
            json={"name": "List Key"},
        )

        response = self.client.get(
            "/api/admin/api-keys",
            headers=self._auth_headers(),
        )
        self.assertEqual(response.status_code, 200)
        keys = response.get_json()
        self.assertGreaterEqual(len(keys), 1)
        for key in keys:
            self.assertNotIn("key_hash", key)
            self.assertIn(key["status"], {"active", "expired", "revoked", "invalid_expiry"})

    def test_api_key_expiry_is_normalized_and_must_be_future(self):
        from services.api_key_service import create_api_key

        current = datetime(2030, 1, 1, tzinfo=timezone.utc)
        with patch("services.api_key_service._utc_now", return_value=current):
            created = create_api_key(
                self.cache,
                name="Normalized Expiry",
                expires_at="2030-01-02T03:04:05+08:00",
            )
            self.assertEqual(created["expires_at"], "2030-01-01T19:04:05+00:00")

            with self.assertRaisesRegex(ValueError, "must be in the future"):
                create_api_key(
                    self.cache,
                    name="Past Expiry",
                    expires_at="2029-12-31T23:59:59Z",
                )
            with self.assertRaisesRegex(ValueError, "valid ISO 8601"):
                create_api_key(
                    self.cache,
                    name="Invalid Expiry",
                    expires_at="not-a-timestamp",
                )

    def test_legacy_invalid_and_expired_api_key_values_fail_closed(self):
        from services.api_key_service import create_api_key, list_api_keys, verify_api_key

        key_data = create_api_key(
            self.cache,
            name="Legacy Expiry",
            scopes="stats:read",
        )
        db = self.cache.get_db()
        try:
            db.execute(
                "UPDATE api_keys SET expires_at = ? WHERE id = ?",
                ("not-a-timestamp", key_data["id"]),
            )
            db.commit()
        finally:
            db.close()

        self.assertIsNone(verify_api_key(self.cache, key_data["key"]))
        invalid = next(item for item in list_api_keys(self.cache) if item["id"] == key_data["id"])
        self.assertEqual(invalid["status"], "invalid_expiry")

        db = self.cache.get_db()
        try:
            db.execute(
                "UPDATE api_keys SET expires_at = ? WHERE id = ?",
                ("2000-01-01T00:00:00+00:00", key_data["id"]),
            )
            db.commit()
        finally:
            db.close()

        self.assertIsNone(verify_api_key(self.cache, key_data["key"]))
        expired = next(item for item in list_api_keys(self.cache) if item["id"] == key_data["id"])
        self.assertEqual(expired["status"], "expired")

    def test_revoke_api_key(self):
        create_resp = self.client.post(
            "/api/admin/api-keys",
            headers=self._auth_headers(),
            json={"name": "Revoke Key"},
        )
        key_id = create_resp.get_json()["id"]

        response = self.client.post(
            f"/api/admin/api-keys/{key_id}/revoke",
            headers=self._auth_headers(),
        )
        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.get_json()["status"], "revoked")

    def test_rotate_api_key(self):
        create_resp = self.client.post(
            "/api/admin/api-keys",
            headers=self._auth_headers(),
            json={"name": "Rotate Key", "description": "Keep this", "scopes": "cache:read"},
        )
        original = create_resp.get_json()
        key_id = original["id"]
        rotate_path = f"/api/admin/api-keys/{key_id}/rotate"

        response = self.client.post(rotate_path, headers=self._auth_headers())
        self.assertEqual(response.status_code, 201)
        new_key = response.get_json()
        self.assertTrue(new_key["key"].startswith("cvmp_"))
        self.assertNotEqual(new_key["id"], key_id)
        for field in ("name", "description", "scopes", "expires_at"):
            self.assertEqual(new_key[field], original[field])
        already_rotated = self.client.post(rotate_path, headers=self._auth_headers())
        self.assertEqual(already_rotated.status_code, 409)
        self.assertEqual(already_rotated.json["code"], "api_key_already_revoked")
        self.assertEqual(self.client.post(f"/api/admin/api-keys/{key_id + 100}/rotate", headers=self._auth_headers()).status_code, 404)
        keys = self.client.get("/api/admin/api-keys", headers=self._auth_headers()).json
        self.assertEqual({row["id"]: row["status"] for row in keys}, {key_id: "revoked", new_key["id"]: "active"})
        self.assertTrue(all("key" not in row and "key_hash" not in row for row in keys))
        with closing(self.cache.get_read_db()) as db:
            self.assertEqual(db.execute("SELECT COUNT(*) FROM audit_log WHERE action = 'api_key_rotate'").fetchone()[0], 1)

    def test_failed_rotation_keeps_original_key_and_expiry(self):
        from services.api_key_service import create_api_key, rotate_api_key, verify_api_key

        original = create_api_key(self.cache, name="Original Key", scopes="stats:read")
        key_id = original["id"]
        with patch("services.api_key_service._hash_secret", side_effect=OSError("fixture hash failure")):
            with self.assertRaises(OSError):
                rotate_api_key(self.cache, key_id)
        self.assertIsNotNone(verify_api_key(self.cache, original["key"], required_scopes=["stats:read"]))

        with patch("services.api_key_service._generate_key", return_value=("fixture", original["key_prefix"], "fixture")):
            with self.assertRaises(sqlite3.IntegrityError):
                rotate_api_key(self.cache, key_id)
        self.assertIsNotNone(verify_api_key(self.cache, original["key"], required_scopes=["stats:read"]))

        with closing(self.cache.get_db()) as db, db:
            db.execute("UPDATE api_keys SET expires_at = '2000-01-01T00:00:00+00:00' WHERE id = ?", (key_id,))
        expired = self.client.post(f"/api/admin/api-keys/{key_id}/rotate", headers=self._auth_headers())
        self.assertEqual(expired.status_code, 400)
        self.assertEqual(expired.json["error"], "expires_at must be in the future")
        with closing(self.cache.get_read_db()) as db:
            rows = db.execute("SELECT id, is_active, revoked_at FROM api_keys").fetchall()
            self.assertEqual([tuple(row) for row in rows], [(key_id, 1, None)])
            self.assertEqual(db.execute("SELECT COUNT(*) FROM audit_log WHERE action = 'api_key_rotate'").fetchone()[0], 0)

    def test_concurrent_rotation_replaces_same_key_once(self):
        from services import api_key_service

        old_key = api_key_service.create_api_key(self.cache, name="Concurrent Key", scopes="stats:read")
        arrive_before_write = Barrier(2)
        hash_secret = api_key_service._hash_secret

        def synchronized_hash(secret):
            arrive_before_write.wait(timeout=5)
            return hash_secret(secret)

        def rotate():
            try:
                return api_key_service.rotate_api_key(self.cache, old_key["id"])
            except api_key_service.ApiKeyAlreadyRevoked:
                return None

        with patch.object(api_key_service, "_hash_secret", side_effect=synchronized_hash), ThreadPoolExecutor(max_workers=2) as pool:
            results = [pool.submit(rotate) for _ in range(2)]
            replacements = [result for future in results if (result := future.result(timeout=10)) is not None]
        self.assertEqual(len(replacements), 1)
        self.assertIsNone(api_key_service.verify_api_key(self.cache, old_key["key"]))
        self.assertIsNotNone(api_key_service.verify_api_key(self.cache, replacements[0]["key"]))
        self.assertEqual([key["status"] for key in api_key_service.list_api_keys(self.cache)], ["active", "revoked"])

    def test_api_key_usage(self):
        create_resp = self.client.post(
            "/api/admin/api-keys",
            headers=self._auth_headers(),
            json={"name": "Usage Key"},
        )
        key_id = create_resp.get_json()["id"]

        response = self.client.get(
            f"/api/admin/api-keys/{key_id}/usage",
            headers=self._auth_headers(),
        )
        self.assertEqual(response.status_code, 200)
        usage = response.get_json()
        self.assertEqual(usage["name"], "Usage Key")

    def test_bearer_api_key_can_access_admin(self):
        # Create an admin:* key
        create_resp = self.client.post(
            "/api/admin/api-keys",
            headers=self._auth_headers(),
            json={"name": "Admin Key", "scopes": "admin:*"},
        )
        full_key = create_resp.get_json()["key"]

        # Use Bearer token to access admin endpoint
        response = self.client.get(
            "/api/admin/cache/status",
            headers={"Authorization": f"Bearer {full_key}"},
        )
        self.assertEqual(response.status_code, 200)

    def test_api_key_actor_identity_reaches_audit_log(self):
        create_resp = self.client.post(
            "/api/admin/api-keys",
            headers=self._auth_headers(),
            json={"name": "Audit Key", "scopes": "cache:refresh"},
        )
        key_data = create_resp.get_json()

        response = self.client.post(
            "/api/admin/cache/cleanup",
            headers={"Authorization": f"Bearer {key_data['key']}"},
        )

        self.assertEqual(response.status_code, 200)
        audit = self.cache.get_audit_log_page(action="cache_cleanup")["entries"]
        self.assertEqual(audit[0]["actor_type"], "api_key")
        self.assertEqual(audit[0]["actor_id"], f"key:{key_data['key_prefix']}")

    def test_revoked_key_cannot_access(self):
        create_resp = self.client.post(
            "/api/admin/api-keys",
            headers=self._auth_headers(),
            json={"name": "Will Revoke", "scopes": "admin:*"},
        )
        key_data = create_resp.get_json()
        full_key = key_data["key"]
        key_id = key_data["id"]

        # Revoke
        self.client.post(
            f"/api/admin/api-keys/{key_id}/revoke",
            headers=self._auth_headers(),
        )

        # Try to use revoked key
        response = self.client.get(
            "/api/admin/cache/status",
            headers={"Authorization": f"Bearer {full_key}"},
        )
        self.assertEqual(response.status_code, 401)

    def test_api_key_scope_enforcement(self):
        """Key with insufficient scope should get 403."""
        # Create key with only stats:read scope (valid but insufficient for cache:read)
        create_resp = self.client.post(
            "/api/admin/api-keys",
            headers=self._auth_headers(),
            json={"name": "Limited Key", "scopes": "stats:read"},
        )
        self.assertEqual(create_resp.status_code, 201)
        full_key = create_resp.get_json()["key"]

        # Should fail for cache:read endpoint (needs cache:read scope)
        response = self.client.get(
            "/api/admin/cache/status",
            headers={"Authorization": f"Bearer {full_key}"},
        )
        self.assertEqual(response.status_code, 403)

    def test_api_key_cache_read_scope_works(self):
        """Key with cache:read should access cache status."""
        create_resp = self.client.post(
            "/api/admin/api-keys",
            headers=self._auth_headers(),
            json={"name": "Cache Read Key", "scopes": "cache:read"},
        )
        full_key = create_resp.get_json()["key"]

        response = self.client.get(
            "/api/admin/cache/status",
            headers={"Authorization": f"Bearer {full_key}"},
        )
        self.assertEqual(response.status_code, 200)

    def test_api_key_cache_read_cannot_write(self):
        """Key with cache:read should not be able to cleanup cache."""
        create_resp = self.client.post(
            "/api/admin/api-keys",
            headers=self._auth_headers(),
            json={"name": "Read Only Key", "scopes": "cache:read"},
        )
        full_key = create_resp.get_json()["key"]

        response = self.client.post(
            "/api/admin/cache/cleanup",
            headers={"Authorization": f"Bearer {full_key}"},
        )
        self.assertEqual(response.status_code, 403)

    def test_api_key_jobs_read_can_list_but_not_run(self):
        """Key with jobs:read can list but not run jobs."""
        from services.scheduler import ensure_default_jobs
        ensure_default_jobs(self.cache)

        create_resp = self.client.post(
            "/api/admin/api-keys",
            headers=self._auth_headers(),
            json={"name": "Jobs Read Key", "scopes": "jobs:read"},
        )
        full_key = create_resp.get_json()["key"]
        headers = {"Authorization": f"Bearer {full_key}"}

        # Can list
        response = self.client.get("/api/admin/jobs", headers=headers)
        self.assertEqual(response.status_code, 200)

        # Cannot run
        response = self.client.post("/api/admin/jobs/cache_cleanup/run", headers=headers)
        self.assertEqual(response.status_code, 403)

    def test_api_key_stats_read_scope(self):
        """Key with stats:read can access stats overview."""
        create_resp = self.client.post(
            "/api/admin/api-keys",
            headers=self._auth_headers(),
            json={"name": "Stats Key", "scopes": "stats:read"},
        )
        full_key = create_resp.get_json()["key"]

        response = self.client.get(
            "/api/admin/stats/overview",
            headers={"Authorization": f"Bearer {full_key}"},
        )
        self.assertEqual(response.status_code, 200)

    def test_api_key_last_used_at_updated(self):
        create_resp = self.client.post(
            "/api/admin/api-keys",
            headers=self._auth_headers(),
            json={"name": "Tracked Key", "scopes": "admin:*"},
        )
        key_data = create_resp.get_json()
        full_key = key_data["key"]
        key_id = key_data["id"]

        # Use the key
        self.client.get(
            "/api/admin/cache/status",
            headers={"Authorization": f"Bearer {full_key}"},
        )

        # Check last_used_at
        response = self.client.get(
            f"/api/admin/api-keys/{key_id}/usage",
            headers=self._auth_headers(),
        )
        usage = response.get_json()
        self.assertIsNotNone(usage.get("last_used_at"))

    def test_api_key_last_used_writes_are_coalesced_per_minute(self):
        from services.api_key_service import (
            create_api_key,
            get_api_key_usage,
            verify_api_key,
        )

        key_data = create_api_key(
            self.cache,
            name="Coalesced Usage Key",
            scopes="stats:read",
        )
        statements: list[str] = []
        original_get_db = self.cache.get_db

        def traced_get_db():
            db = original_get_db()
            db.set_trace_callback(statements.append)
            return db

        started = datetime(2030, 1, 1, tzinfo=timezone.utc)
        with patch.object(self.cache, "get_db", side_effect=traced_get_db):
            with patch("services.api_key_service._utc_now", return_value=started):
                for _ in range(20):
                    self.assertIsNotNone(verify_api_key(self.cache, key_data["key"]))
            first_used = get_api_key_usage(self.cache, key_data["id"])["last_used_at"]

            with patch(
                "services.api_key_service._utc_now",
                return_value=started + timedelta(seconds=59),
            ):
                self.assertIsNotNone(verify_api_key(self.cache, key_data["key"]))
            self.assertEqual(
                get_api_key_usage(self.cache, key_data["id"])["last_used_at"],
                first_used,
            )

            with patch(
                "services.api_key_service._utc_now",
                return_value=started + timedelta(seconds=60),
            ):
                self.assertIsNotNone(verify_api_key(self.cache, key_data["key"]))
            refreshed_used = get_api_key_usage(self.cache, key_data["id"])["last_used_at"]

        updates = [
            statement for statement in statements
            if "UPDATE API_KEYS SET LAST_USED_AT" in " ".join(statement.upper().split())
        ]
        self.assertEqual(len(updates), 2)
        self.assertNotEqual(refreshed_used, first_used)

    def test_api_key_usage_write_failure_does_not_reject_verified_key(self):
        from services.api_key_service import create_api_key, verify_api_key

        key_data = create_api_key(
            self.cache,
            name="Usage Telemetry Failure Key",
            scopes="stats:read",
        )

        with patch(
            "services.api_key_service._refresh_last_used_at",
            side_effect=RuntimeError("database busy"),
        ), patch("builtins.print"):
            verified = verify_api_key(self.cache, key_data["key"])

        self.assertIsNotNone(verified)
        self.assertEqual(verified["id"], key_data["id"])

    def test_api_key_last_used_compare_and_set_rejects_stale_duplicate_refresh(self):
        from services.api_key_service import (
            _refresh_last_used_at,
            create_api_key,
            get_api_key_usage,
        )

        key_data = create_api_key(
            self.cache,
            name="Concurrent Usage Key",
            scopes="stats:read",
        )
        first_db = self.cache.get_db()
        second_db = self.cache.get_db()
        try:
            first_row = first_db.execute(
                "SELECT * FROM api_keys WHERE id = ?", (key_data["id"],)
            ).fetchone()
            stale_second_row = second_db.execute(
                "SELECT * FROM api_keys WHERE id = ?", (key_data["id"],)
            ).fetchone()
            started = datetime(2030, 1, 1, tzinfo=timezone.utc)

            first_result = _refresh_last_used_at(first_db, first_row, started)
            stale_result = _refresh_last_used_at(
                second_db,
                stale_second_row,
                started + timedelta(seconds=1),
            )
        finally:
            first_db.close()
            second_db.close()

        self.assertEqual(first_result, started.isoformat())
        self.assertIsNone(stale_result)
        self.assertEqual(
            get_api_key_usage(self.cache, key_data["id"])["last_used_at"],
            started.isoformat(),
        )


if __name__ == "__main__":
    unittest.main()
