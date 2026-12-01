import os
import tempfile
import unittest
from pathlib import Path
from unittest.mock import patch

from db_cache import CacheManager
from services.home_overview import (
    VERIFY_INTERVAL_SECONDS,
    has_home_overview,
    read_home_overview,
    refresh_home_overview,
)


class HomeOverviewTests(unittest.TestCase):
    def setUp(self):
        directory = tempfile.TemporaryDirectory()
        self.addCleanup(directory.cleanup)
        root = Path(directory.name)
        self.storage = root / "artifacts"
        self.storage.mkdir()
        self.cache = CacheManager(root / "marketplace.db")
        self.cache.init_db()

    def test_verifies_public_direct_children_at_daily_deadline(self):
        tool = self.storage / "Tool"
        (tool / "nested").mkdir(parents=True)
        (tool / "tool.exe").write_bytes(b"tool")
        (tool / "nested" / "child.exe").write_bytes(b"nested tool")
        (self.storage / "Feedback").mkdir()
        (self.storage / "private.txt").write_bytes(b"private")
        with patch("services.home_overview.now_ts", return_value=100):
            with patch("services.home_overview.os.scandir", wraps=os.scandir) as scan:
                self.assertTrue(refresh_home_overview(self.cache, self.storage))
                self.assertEqual([call.args[0] for call in scan.call_args_list], [self.storage, tool])
        rows, metadata = read_home_overview(self.cache, self.storage)
        self.assertEqual([(row["name"], row["file_count"]) for row in rows], [("Tool", 1)])
        self.assertTrue(metadata["cache_hit"])

        deadline = 100 + VERIFY_INTERVAL_SECONDS
        with (
            patch("services.home_overview.now_ts", return_value=deadline - 1),
            patch("services.home_overview.os.scandir", side_effect=AssertionError("storage was checked early")),
        ):
            self.assertFalse(refresh_home_overview(self.cache, self.storage, minimum_interval=VERIFY_INTERVAL_SECONDS))
        (tool / "new.exe").write_bytes(b"new")
        with patch("services.home_overview.now_ts", return_value=deadline):
            self.assertTrue(refresh_home_overview(self.cache, self.storage, minimum_interval=VERIFY_INTERVAL_SECONDS))
        self.assertEqual(read_home_overview(self.cache, self.storage)[0][0]["file_count"], 2)

    def test_unreachable_storage_preserves_the_last_snapshot_including_known_empty(self):
        self.assertFalse(has_home_overview(self.cache, self.storage))
        self.assertTrue(refresh_home_overview(self.cache, self.storage))
        prior = read_home_overview(self.cache, self.storage)
        self.assertEqual(prior[0], [])
        self.assertTrue(prior[1]["cache_hit"])
        self.assertFalse(has_home_overview(self.cache, self.storage / "different-root"))
        self.storage.rmdir()
        with self.assertRaises(OSError):
            refresh_home_overview(self.cache, self.storage)
        self.assertEqual(read_home_overview(self.cache, self.storage), prior)
