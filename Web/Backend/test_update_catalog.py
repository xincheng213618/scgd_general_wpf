"""Explicit imports, authorized registration and known-only update verification."""

import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from db_cache import CacheManager
from services import update_catalog
from services.app_publication import set_published_app_version
from services.artifact_index import refresh_update_index
from services.scheduler import ensure_default_jobs, run_job_now
from services.update_catalog import publish_update_catalog_file, read_update_catalog, verify_update_catalog


class UpdateCatalogTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name).resolve()
        self.storage = self.root / "artifacts"
        (self.storage / "Update").mkdir(parents=True)
        self.cache = CacheManager(self.root / "marketplace.db")
        self.cache.init_db()

    def file(self, relative_path: str, content: bytes = b"package") -> Path:
        target = self.storage / relative_path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(content)
        return target

    def package(self, fix: int) -> Path:
        return self.file(f"Update/ColorVision-Update-[1.2.3.{fix}].cvx")

    def import_catalog(self):
        self.assertFalse(refresh_update_index(self.cache, self.storage)["errors"])

    def catalog(self):
        return read_update_catalog(self.cache, self.storage)

    def test_initial_import_preserves_different_legacy_bytes_with_the_same_size(self):
        current = self.file("Update/notes.txt", b"main")
        legacy = self.file("ColorVision/Update/notes.txt", b"old!")
        self.import_catalog()

        _, loose, _ = self.catalog()
        self.assertFalse(legacy.exists())
        self.assertEqual(current.read_bytes(), b"main")
        saved = next(item for item in loose if item["filename"] != "notes.txt")
        self.assertEqual((self.storage / saved["relative_path"]).read_bytes(), b"old!")

    def test_catalog_is_reimported_after_an_old_package_rebuilds_the_index(self):
        self.package(1)
        self.import_catalog()
        self.file("Update/added-by-old-runtime.txt")
        self.cache.index_states.update("updates", status="ready", signature="3edbec10a346e016")
        self.assertIsNone(self.catalog())

        ensure_default_jobs(self.cache)
        result = run_job_now(self.cache, self.storage, dict, self.cache.get_db, "update_index_check", scheduled=True)
        self.assertEqual(result["status"], "success")
        self.assertIn("Imported", result["summary"])
        self.assertEqual([row["filename"] for row in self.catalog()[1]], ["added-by-old-runtime.txt"])

    def test_verification_only_checks_known_paths_and_preserves_the_committed_fingerprint(self):
        official = self.package(1)
        original = official.stat()
        notes = self.file("Update/notes.txt", b"old note")
        self.import_catalog()

        unregistered = self.package(25)
        self.file("Update/outside-workflow.txt", b"unregistered")
        official.unlink()
        notes.write_bytes(b"unregistered replacement")
        with patch.object(Path, "iterdir", side_effect=AssertionError("unexpected directory listing")):
            self.assertEqual(verify_update_catalog(self.cache, self.storage), 2)
        self.assertEqual(self.catalog(), ([], [], None))
        self.assertTrue(unregistered.is_file())

        official.write_bytes(b"package")
        os.utime(official, ns=(original.st_atime_ns, original.st_mtime_ns))
        self.assertEqual(verify_update_catalog(self.cache, self.storage), 1)
        self.assertEqual([row["version"] for row in self.catalog()[0]], ["1.2.3.1"])

    def test_periodic_unavailable_storage_preserves_data_and_defers_another_disk_probe(self):
        self.package(1)
        with patch("services.update_catalog.now_ts", return_value=1):
            self.import_catalog()
        ensure_default_jobs(self.cache)
        self.storage.rename(self.root / "offline")
        job_id = "update_index_check"

        failed = run_job_now(self.cache, self.storage, dict, self.cache.get_db, job_id, scheduled=True)
        self.assertEqual(failed["status"], "error")
        self.assertEqual(self.cache.index_states.get("updates")["status"], "error")
        self.assertEqual([row["version"] for row in self.catalog()[0]], ["1.2.3.1"])
        with patch("services.update_catalog._known_directory", side_effect=AssertionError("unexpected storage probe")):
            deferred = run_job_now(self.cache, self.storage, dict, self.cache.get_db, job_id, scheduled=True)
        self.assertIn("not due", deferred["summary"])

    def test_mid_verification_directory_loss_preserves_the_entire_catalog(self):
        for lose_storage_root in (False, True):
            with self.subTest(lose_storage_root=lose_storage_root):
                self.package(1)
                self.package(2)
                with patch("services.update_catalog.now_ts", return_value=1):
                    self.import_catalog()
                before = self.catalog()
                ensure_default_jobs(self.cache)
                offline_dir = self.storage if lose_storage_root else self.storage / "Update"
                moved_dir = self.root / "offline"
                inspect_file = update_catalog._inspect_file
                missing = []

                def inspect_after_disappearance(path):
                    if not missing:
                        path.unlink()
                        missing.append(path.name)
                    elif path.name not in missing:
                        offline_dir.rename(moved_dir)
                    return inspect_file(path)

                def run(scheduled=True):
                    return run_job_now(self.cache, self.storage, dict, self.cache.get_db,
                                       "update_index_check", scheduled=scheduled)

                with patch.object(update_catalog, "_inspect_file", side_effect=inspect_after_disappearance):
                    failed = run()

                self.assertEqual(failed["status"], "error")
                self.assertEqual(self.cache.index_states.get("updates")["status"], "error")
                self.assertEqual(self.catalog(), before)
                moved_dir.rename(offline_dir)
                self.assertIn("not due", run()["summary"])
                self.assertEqual(self.catalog(), before)
                self.assertIn("Verified 1 availability changes", run(scheduled=False)["summary"])
                self.assertEqual(
                    [row["filename"] for row in self.catalog()[0]],
                    [row["filename"] for row in before[0] if row["filename"] not in missing],
                )

    def test_verification_retries_a_transient_leaf_miss(self):
        package = self.package(1)
        self.import_catalog()
        before = self.catalog()
        real_lstat = Path.lstat
        seen = []

        def lstat_after_transient_miss(path):
            if path == package:
                seen.append(path)
                if len(seen) == 1:
                    raise FileNotFoundError(path)
            return real_lstat(path)

        with patch.object(Path, "lstat", lstat_after_transient_miss):
            self.assertEqual(verify_update_catalog(self.cache, self.storage), 0)

        self.assertEqual(seen, [package, package])
        self.assertEqual(self.catalog(), before)

    def test_authoritative_registration_prunes_only_known_unretained_versions(self):
        paths = {fix: self.package(fix) for fix in (1, 5, 6, 7, 8)}
        set_published_app_version(self.cache, self.storage, "1.2.3.6")
        self.file("LATEST_RELEASE", b"1.2.3.8")
        self.import_catalog()
        external = self.package(10)
        uploaded = self.package(9)
        with (
            patch.object(Path, "iterdir", side_effect=AssertionError("unexpected directory listing")),
            patch.object(Path, "read_text", side_effect=AssertionError("unexpected marker read")),
        ):
            publish_update_catalog_file(self.cache, self.storage, f"Update/{uploaded.name}", len(b"package"))

        self.assertEqual([row["version"] for row in self.catalog()[0]], ["1.2.3.9", "1.2.3.6", "1.2.3.5", "1.2.3.1"])
        self.assertTrue(paths[1].exists() and paths[5].exists() and paths[6].exists())
        self.assertFalse(paths[7].exists() or paths[8].exists())
        self.assertTrue(external.exists())
