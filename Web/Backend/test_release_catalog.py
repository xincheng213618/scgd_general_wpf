"""Verification and public reads of the committed Windows/Android release catalog."""

import hashlib
import os
import tempfile
import unittest
from contextlib import closing
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

from flask import Flask

from db_cache import CacheManager
from marketplace_services import MarketplaceCacheSettings, MarketplaceDataService
from routes import pages
from services.app_publication import initialize_app_publication, set_published_app_version
from services.artifact_index import get_compact_releases_from_index, get_releases_from_index, refresh_release_index
from services.release_catalog import (
    backfill_android_release_integrity,
    publish_release_catalog_file,
    recover_recorded_release_archives,
    verify_release_catalog,
)
from services.scheduler import run_job_now
from services.setup_download import SETUP_RELATIVE_PATH, record_download_assistant


class ReleaseCatalogTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name).resolve()
        self.storage = self.root / "storage"
        self.storage.mkdir()
        self.cache = CacheManager(self.root / "marketplace.db")
        self.cache.init_db()

        app = Flask(__name__)
        app.register_blueprint(pages.pages)
        self.client = app.test_client()
        context = patch.object(pages, "_ctx", SimpleNamespace(
            cache=self.cache, storage=self.storage,
            services=SimpleNamespace(get_request_compact_release_page=self._compact),
        ))
        context.start()
        self.addCleanup(context.stop)

    def _compact(self, **filters):
        return get_compact_releases_from_index(self.cache, storage=self.storage, **filters)

    def create(self, relative_path: str, data: bytes = b"fixture") -> Path:
        target = self.storage / relative_path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(data)
        return target

    def import_catalog(self):
        self.assertFalse(refresh_release_index(self.cache, self.storage)["errors"])

    def _home_service(self):
        def forbid_cache_use(*args, **kwargs):
            raise AssertionError("legacy release cache was accessed")

        return MarketplaceDataService(
            storage_getter=lambda: self.storage,
            config_getter=dict,
            get_cache_entry=forbid_cache_use,
            set_cache_entry=forbid_cache_use,
            refresh_related_caches=forbid_cache_use,
            get_db=forbid_cache_use,
            cache_settings=MarketplaceCacheSettings(app_releases_cache_key="", app_releases_cache_ttl_seconds=0),
            cache_manager=self.cache,
        )

    def _android_integrity_rows(self):
        with closing(self.cache.get_read_db()) as db:
            return {row["relative_path"]: dict(row) for row in db.execute("SELECT * FROM android_release_integrity")}

    def test_release_import_hashes_only_the_latest_current_canonical_apk(self):
        from services import release_catalog

        self.create("ColorVision-Android-2.9.apk", b"older")
        latest = self.create("ColorVision-Android-2.10.apk", b"latest")
        self.create("History/9.9/9.9.0/ColorVision-Android-9.9.apk", b"archive")
        with patch.object(release_catalog, "_hash_stable_android_file", wraps=release_catalog._hash_stable_android_file) as capture:
            self.import_catalog()

        self.assertEqual([call.args[0] for call in capture.call_args_list], [latest])
        self.assertEqual({path: row["sha256"] for path, row in self._android_integrity_rows().items()}, {
            latest.name: hashlib.sha256(b"latest").hexdigest(),
        })

    def test_import_and_reader_choose_same_apk_when_numeric_versions_and_times_tie(self):
        from services.android_update import read_android_release

        alias = self.create("ColorVision-Android-2.01.apk", b"alias")
        latest = self.create("ColorVision-Android-2.1.apk", b"winner")
        metadata = latest.stat()
        os.utime(alias, ns=(metadata.st_atime_ns, metadata.st_mtime_ns))
        self.import_catalog()

        published = read_android_release(self.cache, self.storage)
        self.assertEqual(published["filename"], latest.name)
        self.assertEqual(published["sha256"], hashlib.sha256(b"winner").hexdigest())

    def test_official_apk_publication_recomputes_digest_even_for_the_same_signature(self):
        from services import release_catalog

        apk = self.create("ColorVision-Android-2.10.apk", b"old bytes")
        with patch.object(release_catalog, "_hash_stable_android_file", wraps=release_catalog._hash_stable_android_file) as capture:
            self.assertEqual(publish_release_catalog_file(self.cache, self.storage, apk.name, 9, keep_latest=5), apk.name)
        capture.assert_called_once()
        prior = self._android_integrity_rows()[apk.name]
        metadata = apk.stat()
        apk.write_bytes(b"new bytes")
        os.utime(apk, ns=(metadata.st_atime_ns, metadata.st_mtime_ns))

        self.assertEqual(publish_release_catalog_file(self.cache, self.storage, apk.name, 9, keep_latest=5), apk.name)
        current = self._android_integrity_rows()[apk.name]
        self.assertEqual(current["file_signature"], prior["file_signature"])
        self.assertEqual(current["sha256"], hashlib.sha256(b"new bytes").hexdigest())
        self.assertNotEqual(current["sha256"], prior["sha256"])

    def test_apk_replaced_after_hash_does_not_commit_metadata_even_with_unchanged_stamp(self):
        from services import release_catalog

        apk = self.create("ColorVision-Android-2.10.apk", b"previous")
        self.import_catalog()
        prior = self._android_integrity_rows()[apk.name]
        apk.write_bytes(b"proposed bytes")
        capture = release_catalog._hash_stable_android_file

        def replace_after_capture(path, metadata):
            digest = capture(path, metadata)
            replaced = self.create("replacement.tmp", b"unwanted bytes")
            os.utime(replaced, ns=(metadata.st_atime_ns, metadata.st_mtime_ns))
            os.replace(replaced, path)
            return digest

        with patch.object(release_catalog, "_hash_stable_android_file", side_effect=replace_after_capture):
            with self.assertRaisesRegex(OSError, "changed while verifying"):
                publish_release_catalog_file(self.cache, self.storage, apk.name, len(b"proposed bytes"), keep_latest=5)

        self.assertEqual(self._android_integrity_rows()[apk.name], prior)
        self.assertEqual(get_releases_from_index(self.cache)[0]["file_signature"], prior["file_signature"])

    def test_existing_catalog_backfills_only_selected_apk_then_allows_offline_fast_path(self):
        from services import release_catalog

        older = self.create("ColorVision-Android-2.9.apk", b"older")
        latest = self.create("ColorVision-Android-2.10.apk", b"latest")
        self.import_catalog()
        with closing(self.cache.get_db()) as db, db:
            db.execute("DELETE FROM android_release_integrity")
        with patch.object(release_catalog, "_hash_stable_android_file", wraps=release_catalog._hash_stable_android_file) as capture:
            self.assertTrue(backfill_android_release_integrity(self.cache, self.storage))
        self.assertEqual([call.args[0] for call in capture.call_args_list], [latest])

        with (
            patch.object(Path, "lstat", side_effect=AssertionError("already verified catalog touched storage")),
            patch.object(self.cache, "get_db", side_effect=AssertionError("already verified catalog opened write DB")),
        ):
            self.assertFalse(backfill_android_release_integrity(self.cache, self.storage))

        latest.unlink()
        self.assertEqual(verify_release_catalog(self.cache, self.storage), 1)
        self.assertEqual(self._android_integrity_rows(), {})
        self.assertTrue(backfill_android_release_integrity(self.cache, self.storage))
        self.assertEqual(set(self._android_integrity_rows()), {older.name})

    def test_both_release_queries_distinguish_unbuilt_and_known_empty(self):
        for url in ("/api/site/releases", "/api/site/releases?view=compact"):
            response = self.client.get(url)
            self.assertEqual(response.status_code, 503)
            self.assertEqual(response.headers["Retry-After"], "5")
            self.assertEqual(response.headers["Cache-Control"], "no-store")
        self.import_catalog()
        for url in ("/api/site/releases", "/api/site/releases?view=compact"):
            response = self.client.get(url)
            self.assertEqual(response.status_code, 200)
            self.assertEqual(response.get_json()["archive_visible_groups"], [])
            self.assertIsNone(response.get_json()["download_assistant"])

    def test_legacy_home_release_models_distinguish_unbuilt_and_committed_empty(self):
        service = self._home_service()
        self.create("LATEST_RELEASE", b"9.9.9.9")
        with (
            patch.object(Path, "iterdir", side_effect=AssertionError("directory scan")),
            patch.object(Path, "stat", side_effect=AssertionError("artifact stat")),
            patch.object(Path, "read_text", side_effect=AssertionError("marker read")),
        ):
            self.assertIsNone(service.build_home_app_info())
            self.assertIsNone(service.build_compact_home_app_info())

        self.import_catalog()
        for load in (service.build_home_app_info, service.build_compact_home_app_info):
            model = load()
            self.assertEqual(model["latest_version"], "")
            self.assertIsNone(model["latest_release"])
            self.assertEqual(model["current_releases"], [])
            self.assertEqual(model["archive_recent"], [])

    def test_legacy_home_release_models_use_committed_version_and_keep_preview_shapes_offline(self):
        service = self._home_service()
        for fix in range(1, 9):
            self.create(f"ColorVision-1.2.3.{fix}.exe")
            self.create(f"History/1.2/1.2.2/ColorVision-1.2.2.{fix}.zip")
        self.create("LATEST_RELEASE", b"9.9.9.9")
        self.import_catalog()
        set_published_app_version(self.cache, self.storage, "1.2.3.5")
        self.cache.index_states.update("releases", status="error", error="storage offline")
        self.storage.rename(self.root / "offline")

        with (
            patch.object(Path, "iterdir", side_effect=AssertionError("directory scan")),
            patch.object(Path, "stat", side_effect=AssertionError("artifact stat")),
            patch.object(Path, "read_text", side_effect=AssertionError("marker read")),
            patch.object(self.cache, "get_db", side_effect=AssertionError("write DB opened")),
        ):
            full = service.build_home_app_info()
            compact = service.build_compact_home_app_info()

        for model in (full, compact):
            self.assertEqual(model["latest_version"], "1.2.3.5")
            self.assertEqual(model["latest_release"]["version"], "1.2.3.8")
            self.assertEqual(model["current_count"], 8)
            self.assertEqual(model["archive_count"], 8)
        self.assertEqual(len(full["current_releases"]), 8)
        self.assertEqual(len(full["archive_preview"]), 8)
        self.assertEqual(len(full["archive_timeline_groups"]), 1)
        self.assertFalse(full["release_preview_fast"])
        self.assertFalse(full["archive_count_estimated"])
        self.assertEqual(len(compact["current_releases"]), 6)
        self.assertEqual(len(compact["archive_recent"]), 4)
        self.assertNotIn("archived_releases", compact)

    def test_published_version_assistant_and_deep_history_survive_an_offline_disk(self):
        self.create("ColorVision-1.2.3.4.exe")
        self.create("ColorVision-1.2.3.5.exe")
        self.create("ColorVision-Android-1.2.3.5.apk")
        deep = "History/1.2/1.2.2/older/releases/ColorVision-1.2.2.1.exe"
        loose = "History/1.2/ColorVision-1.2.2.2.zip"
        self.create(deep)
        self.create(loose)
        self.create(SETUP_RELATIVE_PATH, b"assistant")
        self.create("LATEST_RELEASE", b"1.2.3.5")
        self.import_catalog()
        set_published_app_version(self.cache, self.storage, "1.2.3.4")
        record_download_assistant(self.cache, self.storage, 9)
        self.cache.index_states.update("releases", status="error", error="storage offline")
        self.storage.rename(self.root / "offline")

        with (
            patch.object(Path, "iterdir", side_effect=AssertionError("directory scan")),
            patch.object(Path, "stat", side_effect=AssertionError("artifact stat")),
            patch.object(Path, "read_text", side_effect=AssertionError("marker read")),
            patch.object(self.cache, "get_db", side_effect=AssertionError("write DB opened")),
        ):
            for url in ("/api/site/releases", "/api/site/releases?view=compact&page_size=20"):
                response = self.client.get(url)
                self.assertEqual(response.status_code, 200)
                payload = response.get_json()
                self.assertEqual(payload["app_info"]["latest_version"], "1.2.3.4")
                self.assertEqual(payload["app_info"]["latest_release"]["relative_path"], "ColorVision-1.2.3.4.exe")
                self.assertEqual(payload["download_assistant"]["size"], 9)
                self.assertEqual(
                    {item["relative_path"] for group in payload["archive_visible_groups"] for item in group["visible_items"]},
                    {deep, loose},
                )
            home = self.client.get("/api/site/home/downloads")
            self.assertEqual(home.get_json()["latest_release"]["version"], "1.2.3.4")

    def test_unpublished_first_installer_is_not_offered_as_the_public_latest(self):
        initialize_app_publication(self.cache, self.storage)
        self.create("ColorVision-1.2.3.4.exe")
        self.import_catalog()
        payload = self.client.get("/api/site/releases?view=compact").get_json()["app_info"]
        self.assertIsNone(payload["latest_release"])
        self.assertEqual(payload["current_releases"][0]["version"], "1.2.3.4")
        self.assertIsNone(self.client.get("/api/site/home/downloads").get_json()["latest_release"])

    def test_verification_checks_known_paths_without_adopting_a_new_file(self):
        published = self.create("ColorVision-1.2.3.4.exe")
        self.import_catalog()
        self.create("ColorVision-1.2.3.5.exe")
        published.write_bytes(b"unregistered replacement")
        with patch.object(os, "scandir", side_effect=AssertionError("directory scan")):
            self.assertEqual(verify_release_catalog(self.cache, self.storage), 1)
        self.assertIsNone(get_releases_from_index(self.cache))

    def test_scheduled_verification_skips_recently_checked_releases(self):
        from services.changelog_publication import refresh_changelog_catalog
        from services.home_overview import refresh_home_overview

        self.create("ColorVision-1.2.3.4.exe")
        self.import_catalog()
        self.assertTrue(refresh_changelog_catalog(self.cache, self.storage))
        self.assertTrue(refresh_home_overview(self.cache, self.storage))
        with patch.object(Path, "lstat", side_effect=AssertionError("scheduled check touched storage early")):
            report = run_job_now(self.cache, self.storage, dict, self.cache.get_db, "release_index_check", scheduled=True)
        self.assertEqual(report["status"], "success")
        self.assertIn("not due", report["summary"])

    def test_verification_removes_missing_history_directory_and_other_missing_files(self):
        current = self.create("ColorVision-1.2.3.4.exe")
        removed = self.create("History/1.2/1.2.2/ColorVision-1.2.2.1.exe")
        remaining = self.create("History/1.2/1.2.1/ColorVision-1.2.1.1.exe")
        self.import_catalog()
        removed.unlink()
        removed.parent.rmdir()
        current.unlink()

        with patch.object(os, "scandir", side_effect=AssertionError("directory scan")):
            self.assertEqual(verify_release_catalog(self.cache, self.storage), 2)
        self.assertEqual(
            [item["relative_path"] for item in get_releases_from_index(self.cache)],
            [remaining.relative_to(self.storage).as_posix()],
        )

    def test_verification_keeps_last_availability_when_storage_is_offline_or_denied(self):
        current = self.create("ColorVision-1.2.3.4.exe")
        blocked = self.create("History/1.2/1.2.2/ColorVision-1.2.2.1.exe")
        self.import_catalog()
        prior = get_releases_from_index(self.cache)
        current.unlink()
        lstat = Path.lstat

        def deny_history_directory(path):
            if path == blocked.parent:
                raise PermissionError(path)
            return lstat(path)

        with patch.object(Path, "lstat", deny_history_directory):
            with self.assertRaises(PermissionError):
                verify_release_catalog(self.cache, self.storage)
        self.assertEqual(get_releases_from_index(self.cache), prior)

        self.storage.rename(self.root / "offline")
        with self.assertRaises(FileNotFoundError):
            verify_release_catalog(self.cache, self.storage)
        self.assertEqual(get_releases_from_index(self.cache), prior)

    def test_interrupted_archive_write_recovers_only_the_recorded_destination(self):
        previous = self.create("ColorVision-1.2.3.4.exe")
        self.import_catalog()
        new = self.create("ColorVision-1.2.3.5.exe")
        with patch("services.release_catalog._finish_archive_move", side_effect=OSError("failed to commit move")):
            with self.assertRaisesRegex(OSError, "failed to commit move"):
                publish_release_catalog_file(self.cache, self.storage, new.name, len(b"fixture"), keep_latest=1)
        self.assertFalse(previous.exists())
        recovered = "History/1.2/1.2.3/ColorVision-1.2.3.4.exe"
        archive_dir = (self.storage / recovered).parent
        missing_dir = archive_dir.rename(self.root / "archive-offline")
        with patch.object(os, "scandir", side_effect=AssertionError("directory scan")):
            self.assertEqual(verify_release_catalog(self.cache, self.storage), 0)
            self.assertIn(previous.name, {record["relative_path"] for record in get_releases_from_index(self.cache)})
            missing_dir.rename(archive_dir)
            recover_recorded_release_archives(self.cache, self.storage)
        releases = {record["version"]: record for record in get_releases_from_index(self.cache)}
        self.assertEqual(releases["1.2.3.4"]["relative_path"], recovered)
        self.assertEqual((self.storage / recovered).read_bytes(), b"fixture")

    def test_warm_archive_tree_preserves_unregistered_changed_file(self):
        prior = self.create("ColorVision-1.2.3.4.exe")
        self.import_catalog()
        prior.write_bytes(b"external change")
        staged = self.create("ColorVision-1.2.3.5.exe")
        with patch.object(os, "scandir", side_effect=AssertionError("directory scan")):
            self.assertEqual(publish_release_catalog_file(
                self.cache, self.storage, staged.name, len(b"fixture"), keep_latest=1,
            ), staged.name)
        self.assertEqual(prior.read_bytes(), b"external change")
        self.assertFalse((self.storage / "History").exists())
