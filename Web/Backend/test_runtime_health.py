"""Explicit public catalog preparation preserves ordinary service readiness."""

import tempfile
import unittest
from contextlib import closing
from pathlib import Path
from unittest.mock import patch

from db.schema_version import CURRENT_SCHEMA_VERSION, read_schema_version
from db_cache import CacheManager
from runtime_health import (
    prepare_plugin_catalog, prepare_public_catalogs, probe_android_release_integrity,
    probe_changelog_catalog, probe_home_overview, probe_public_catalogs,
)
from services.artifact_index import get_home_downloads_from_index
from services.plugin_index import get_plugin_catalog_from_index
from services.update_catalog import read_update_catalog


class PublicCatalogPreparationTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.storage = self.root / "storage"
        self.storage.mkdir()
        self.cache = CacheManager(self.root / "marketplace.db")
        self.cache.init_db()

    def test_imports_missing_catalogs_from_legacy_schema_31_once(self):
        version = "2.0.0.7"
        installer = f"ColorVision-{version}.exe"
        update = f"ColorVision-Update-[{version}].cvx"
        (self.storage / installer).write_bytes(b"sample installer")
        (self.storage / "LATEST_RELEASE").write_text(version, encoding="utf-8")
        (self.storage / "Update").mkdir()
        (self.storage / "Update" / update).write_bytes(b"sample update")
        (self.storage / "Tool").mkdir()
        (self.storage / "Tool" / "fixture.exe").write_bytes(b"sample tool")
        cvws = self.storage / "Tool" / "CVWindowsService"
        cvws.mkdir()
        (cvws / "LATEST_RELEASE").write_text("2.0.0.7", encoding="utf-8")
        (cvws / "CVWindowsService[2.0.0.7].zip").write_bytes(b"sample service package")
        plugin = self.storage / "Plugins" / "FixturePlugin"
        plugin.mkdir(parents=True)
        (plugin / "manifest.json").write_text('{"name": "Fixture Plugin"}', encoding="utf-8")

        # These tables were absent before the public catalog additions at schema 31.
        with closing(self.cache.get_db()) as db, db:
            for table in ("release_catalog_state", "release_archive_move", "update_catalog_state", "update_other_file_index",
                          "setup_download_snapshot", "app_download_replicas", "tool_catalog_state",
                          "spectrum_tool_snapshot", "plugin_catalog_state", "cvws_package_index", "cvws_catalog_state",
                          "home_overview_snapshot"):
                db.execute(f"DROP TABLE {table}")
            db.execute("INSERT INTO download_log (plugin_id, version) VALUES ('retained-plugin', '1.0.0')")
            db.execute("INSERT INTO release_index (relative_path, version) VALUES (?, ?)", (installer, version))
            db.execute("INSERT INTO update_index (filename, version, relative_path) VALUES (?, ?, ?)",
                       (update, version, f"Update/{update}"))
        for scope in ("releases", "updates"):
            self.cache.index_states.update(scope, status="ready", signature="legacy-snapshot", item_count=1)

        with patch.object(self.cache, "get_db", side_effect=AssertionError("probe opened a writer")):
            status = probe_public_catalogs(self.cache, self.storage)
        self.assertFalse(status["ready"])
        self.assertEqual(
            {scope: check["status"] for scope, check in status["checks"].items()},
            {scope: "not_initialized" for scope in ("published_version", "releases", "updates", "tools", "plugins", "cvwindowsservice")},
        )

        prepared = prepare_public_catalogs(self.cache, self.storage)
        self.assertTrue(prepared["ready"])
        self.assertTrue(prepared["checks"]["tools"]["ready"])
        self.assertTrue(prepared["checks"]["plugins"]["ready"])
        self.assertTrue(prepared["checks"]["cvwindowsservice"]["ready"])
        self.assertTrue(probe_home_overview(self.cache, self.storage))
        from services.cvws_catalog import read_cvws_latest_version
        self.assertEqual(read_cvws_latest_version(self.cache, self.storage), "2.0.0.7")
        self.assertEqual(get_plugin_catalog_from_index(self.cache, {}, storage=self.storage)[0]["name"], "Fixture Plugin")
        self.assertEqual(prepared["checks"]["published_version"]["version"], version)
        self.assertEqual(get_home_downloads_from_index(self.cache, self.storage)["latest_release"]["relative_path"], installer)
        self.assertEqual(read_update_catalog(self.cache, self.storage)[0][0]["relative_path"], f"Update/{update}")
        with closing(self.cache.get_read_db()) as db:
            self.assertEqual(read_schema_version(db), CURRENT_SCHEMA_VERSION)
            self.assertEqual(db.execute("SELECT plugin_id FROM download_log").fetchone()[0], "retained-plugin")

        with (
            patch.object(self.cache, "get_db", side_effect=AssertionError("repeat opened a writer")),
            patch.object(Path, "stat", side_effect=AssertionError("repeat inspected primary storage")),
        ):
            self.assertEqual(prepare_public_catalogs(self.cache, self.storage), prepared)
            self.assertFalse(probe_public_catalogs(self.cache, self.root / "different-storage")["ready"])

    def test_prepare_rejects_unknown_or_different_schema_before_writes(self):
        for version in (CURRENT_SCHEMA_VERSION - 1, CURRENT_SCHEMA_VERSION + 1, None):
            with self.subTest(version=version):
                with closing(self.cache.get_db()) as db, db:
                    if version is None:
                        db.execute("DELETE FROM schema_version WHERE key = 'version'")
                    else:
                        db.execute("UPDATE schema_version SET value = ? WHERE key = 'version'", (version,))
                with patch.object(self.cache, "get_db", side_effect=AssertionError("unsupported schema opened a writer")):
                    with self.assertRaisesRegex(ValueError, "Public catalog preparation requires schema"):
                        prepare_public_catalogs(self.cache, self.storage)

    def test_prepared_empty_catalog_and_empty_published_version_are_ready(self):
        prepared = prepare_public_catalogs(self.cache, self.storage)
        self.assertTrue(prepared["ready"])
        self.assertEqual(prepared["checks"]["published_version"]["version"], "")
        self.assertEqual(get_home_downloads_from_index(self.cache, self.storage)["latest_release"], None)
        self.assertEqual(read_update_catalog(self.cache, self.storage)[0], [])
        self.assertEqual(get_plugin_catalog_from_index(self.cache, {}, storage=self.storage), [])
        self.assertTrue(probe_changelog_catalog(self.cache, self.storage))
        self.assertTrue(probe_home_overview(self.cache, self.storage))

    def test_prepares_legacy_home_overview_once_without_changing_public_readiness(self):
        prepare_public_catalogs(self.cache, self.storage)
        with closing(self.cache.get_db()) as db, db:
            db.execute("DROP TABLE home_overview_snapshot")

        with patch.object(self.cache, "get_db", side_effect=AssertionError("probe opened a writer")):
            baseline = probe_public_catalogs(self.cache, self.storage)
            self.assertTrue(baseline["ready"])
            self.assertFalse(probe_home_overview(self.cache, self.storage))

        from services.home_overview import refresh_home_overview
        with (
            patch("services.home_overview.refresh_home_overview", wraps=refresh_home_overview) as refresh,
            patch("services.artifact_index._scan_release_artifacts", side_effect=AssertionError("release catalog was rescanned")),
        ):
            self.assertEqual(prepare_public_catalogs(self.cache, self.storage), baseline)
            refresh.assert_called_once_with(self.cache, self.storage)
            self.assertTrue(probe_home_overview(self.cache, self.storage))
            self.assertFalse(probe_home_overview(self.cache, self.root / "different-storage"))
            refresh.side_effect = AssertionError("repeat refreshed the overview")
            self.assertEqual(prepare_public_catalogs(self.cache, self.storage), baseline)

    def test_unavailable_home_overview_preparation_preserves_core_catalogs(self):
        prepare_public_catalogs(self.cache, self.storage)
        with closing(self.cache.get_db()) as db, db:
            db.execute("DELETE FROM home_overview_snapshot")

        with patch("services.home_overview.refresh_home_overview", side_effect=OSError("offline legacy overview")):
            with self.assertRaisesRegex(OSError, "offline legacy overview"):
                prepare_public_catalogs(self.cache, self.storage)

        self.assertTrue(probe_public_catalogs(self.cache, self.storage)["ready"])
        self.assertFalse(probe_home_overview(self.cache, self.storage))

    def test_existing_catalog_prepares_changelog_without_rescanning_public_artifacts(self):
        from services.changelog_catalog import read_changelog_text

        prepare_public_catalogs(self.cache, self.storage)
        with closing(self.cache.get_db()) as db, db:
            db.execute("DROP TABLE app_changelog_section")
            db.execute("DROP TABLE app_changelog_snapshot")
        changelog = "# Test notes\n\n## [2.0.0] 2026.12.01\n\n- Legacy change"
        (self.storage / "CHANGELOG.md").write_text(changelog + "\n", encoding="utf-8")

        self.assertTrue(probe_public_catalogs(self.cache, self.storage)["ready"])
        self.assertFalse(probe_changelog_catalog(self.cache, self.storage))
        with patch("services.artifact_index._scan_release_artifacts", side_effect=AssertionError("release catalog was rescanned")):
            self.assertTrue(prepare_public_catalogs(self.cache, self.storage)["ready"])
        self.assertEqual(read_changelog_text(self.cache, self.storage), changelog)
        with (
            patch.object(self.cache, "get_db", side_effect=AssertionError("prepared catalog opened a writer")),
            patch.object(Path, "lstat", side_effect=AssertionError("prepared catalog inspected storage")),
        ):
            self.assertTrue(prepare_public_catalogs(self.cache, self.storage)["ready"])
        with closing(self.cache.get_read_db()) as db:
            self.assertEqual(read_schema_version(db), CURRENT_SCHEMA_VERSION)

    def test_existing_catalog_prepares_only_selected_android_file_without_rescan(self):
        from services.android_update import build_indexed_android_update_manifest
        from services.release_catalog import _hash_stable_android_file

        latest = self.storage / "ColorVision-Android-2.10.apk"
        latest.write_bytes(b"newer APK fixture")
        (self.storage / "ColorVision-Android-2.9.apk").write_bytes(b"older APK fixture")
        prepare_public_catalogs(self.cache, self.storage)
        with closing(self.cache.get_db()) as db, db:
            db.execute("DROP TABLE android_release_integrity")

        self.assertTrue(probe_public_catalogs(self.cache, self.storage)["ready"])
        self.assertFalse(probe_android_release_integrity(self.cache, self.storage))
        with (
            patch("services.artifact_index._scan_release_artifacts", side_effect=AssertionError("release catalog was rescanned")),
            patch("services.release_catalog._hash_stable_android_file", wraps=_hash_stable_android_file) as digest,
        ):
            self.assertTrue(prepare_public_catalogs(self.cache, self.storage)["ready"])
            self.assertTrue(prepare_public_catalogs(self.cache, self.storage)["ready"])
        digest.assert_called_once()
        self.assertEqual(digest.call_args.args[0], latest)
        self.assertEqual(build_indexed_android_update_manifest(self.cache, self.storage)["release"]["version"], "2.10")
        with closing(self.cache.get_read_db()) as db:
            self.assertEqual(read_schema_version(db), CURRENT_SCHEMA_VERSION)

    def test_plugin_catalog_prepares_empty_root_without_other_scopes(self):
        prepare_plugin_catalog(self.cache, self.storage)
        checks = probe_public_catalogs(self.cache, self.storage)["checks"]
        self.assertEqual({scope for scope, check in checks.items() if check["ready"]}, {"plugins"})
        self.assertEqual(get_plugin_catalog_from_index(self.cache, {}, storage=self.storage), [])

    def test_plugin_catalog_prepares_older_database_with_catalog_table_but_no_journal(self):
        with closing(self.cache.get_db()) as db, db:
            db.execute("DROP TABLE plugin_publication_recovery")

        prepare_plugin_catalog(self.cache, self.storage)

        self.assertTrue(probe_public_catalogs(self.cache, self.storage)["checks"]["plugins"]["ready"])
        with closing(self.cache.get_read_db()) as db:
            self.assertEqual(db.execute("SELECT COUNT(*) FROM plugin_publication_recovery").fetchone()[0], 0)

    def test_plugin_catalog_does_not_create_an_unavailable_root(self):
        disconnected = self.root / "unavailable-artifacts"
        with self.assertRaises(FileNotFoundError):
            prepare_plugin_catalog(self.cache, disconnected)
        self.assertFalse(disconnected.exists())
        self.assertFalse(probe_public_catalogs(self.cache, disconnected)["checks"]["plugins"]["ready"])


if __name__ == "__main__":
    unittest.main()
