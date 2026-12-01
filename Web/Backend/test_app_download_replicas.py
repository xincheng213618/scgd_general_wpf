"""Publication, repair and expiration tests for optional desktop download replicas."""

import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from db_cache import CacheManager
from services.app_download_replicas import (
    find_app_download_replica,
    maintain_app_download_replicas,
    register_app_download_replica,
)
from services.app_publication import set_published_app_version
from services.artifact_index import refresh_release_index, refresh_update_index
from services.scheduler import ensure_default_jobs, run_job_now


class AppDownloadReplicaTests(unittest.TestCase):
    version = "1.2.3.4"
    installer = f"ColorVision-{version}.exe"
    update = f"Update/ColorVision-Update-[{version}].cvx"

    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        self.root = Path(directory.name).resolve()
        self.storage = self.root / "storage"
        self.fast = self.root / "fast"
        self.fast.mkdir()
        self.config = {"app_download_replica_path": str(self.fast)}
        self.cache = CacheManager(self.root / "marketplace.db")
        self.cache.init_db()

    def put_fixture(self, relative_path: str, payload: bytes) -> Path:
        target = self.storage / relative_path
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(payload)
        return target

    def find(self, relative_path):
        return find_app_download_replica(self.cache, self.storage, self.config, relative_path)

    def register(self, relative_path):
        path = self.storage / relative_path
        return register_app_download_replica(self.cache, self.storage, self.config, relative_path, path, path.stat().st_size)

    def test_identical_bytes_at_distinct_paths_keep_both_records_valid(self):
        first = self.put_fixture(self.installer, b"some bytes")
        second = self.put_fixture(self.update, b"some bytes")
        os.utime(first, (1_770_000_000, 1_770_000_000))
        os.utime(second, (1_771_000_000, 1_771_000_000))
        self.assertTrue(self.register(self.installer))
        original = self.find(self.installer)
        self.assertTrue(self.register(self.update))
        self.assertEqual(self.find(self.installer), original)
        self.assertEqual(self.find(self.update).path, original.path)
        self.assertEqual(self.find(self.update).source_modified_ns, second.stat().st_mtime_ns)

    def test_daily_job_seeds_current_and_expires_only_old_derived_files(self):
        current = self.put_fixture(self.installer, b"current setup")
        self.put_fixture(self.update, b"current update")
        previous = self.put_fixture("ColorVision-1.2.3.3.exe", b"previous setup")
        with patch("services.app_download_replicas.now_ts", return_value=10):
            self.assertTrue(self.register(previous.name))
        previous_replica = self.find(previous.name)
        refresh_release_index(self.cache, self.storage)
        refresh_update_index(self.cache, self.storage)
        set_published_app_version(self.cache, self.storage, self.version)

        ensure_default_jobs(self.cache)
        job = run_job_now(self.cache, self.storage, lambda: self.config, self.cache.get_db, "app_download_replica_check")
        self.assertEqual(job["status"], "success")
        self.assertEqual(job["summary"], "Prepared 2 desktop replicas; expired 1 old registrations")
        self.assertTrue(previous.exists())
        self.assertFalse(previous_replica.path.exists())
        self.assertEqual(self.find(self.installer).path.read_bytes(), current.read_bytes())

        self.storage.rename(self.root / "offline")
        self.assertEqual(
            maintain_app_download_replicas(self.cache, self.storage, self.config),
            "Prepared 0 desktop replicas; expired 0 old registrations",
        )
        self.assertEqual(self.find(self.update).path.read_bytes(), b"current update")

    def test_repair_rejects_same_size_unpublished_change_on_primary(self):
        source = self.put_fixture(self.installer, b"old bytes")
        refresh_release_index(self.cache, self.storage)
        refresh_update_index(self.cache, self.storage)
        set_published_app_version(self.cache, self.storage, self.version)
        self.assertTrue(self.register(self.installer))
        old_replica = self.find(self.installer)
        old_replica.path.unlink()
        source.write_bytes(b"new bytes")

        with self.assertRaisesRegex(ValueError, "differs from its registered replica"):
            maintain_app_download_replicas(self.cache, self.storage, self.config)
        self.assertIsNone(self.find(self.installer))
        self.assertEqual(list(self.fast.iterdir()), [])

        source.write_bytes(b"old bytes")
        maintain_app_download_replicas(self.cache, self.storage, self.config)
        self.assertEqual(self.find(self.installer).etag, old_replica.etag)

    def test_fast_directory_cannot_be_inside_primary_storage(self):
        source = self.put_fixture(self.installer, b"fixture")
        inside = self.storage / "replicas"
        inside.mkdir()
        self.config["app_download_replica_path"] = str(inside)
        with self.assertRaisesRegex(ValueError, "separate from primary storage"):
            register_app_download_replica(self.cache, self.storage, self.config, self.installer, source, 7)
        self.assertEqual(list(inside.iterdir()), [])


if __name__ == "__main__":
    unittest.main()
