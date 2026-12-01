import tempfile
import unittest
from contextlib import closing
from datetime import datetime, timedelta, timezone
from pathlib import Path
from unittest.mock import patch

from db_cache import CacheManager
from plugin_marketplace import scan_plugin_catalog
from services import plugin_index
from services.scheduler import (
    CATALOG_CHANGED_RETRY_SECONDS,
    CATALOG_RETRY_SECONDS,
    CATALOG_VERIFY_INTERVAL_SECONDS,
    SchedulerThread,
    ensure_default_jobs,
    run_job_now,
)


class CatalogPatrolTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        root = Path(temporary.name)
        self.storage = root / "artifacts"
        (self.storage / "Plugins").mkdir(parents=True)
        (self.storage / "Tool").mkdir()
        self.cache = CacheManager(root / "marketplace.db")
        self.cache.init_db()
        self.now = datetime(2026, 12, 1, 9, tzinfo=timezone.utc)
        fixture = self

        class Clock(datetime):
            @classmethod
            def now(cls, tz=None):
                return fixture.now.astimezone(tz) if tz is not None else fixture.now.replace(tzinfo=None)

        for patcher in (
            patch("services.scheduler.datetime", Clock),
            patch("db_cache.datetime", Clock),
            patch("services.scheduler.time.time", lambda: self.now.timestamp()),
        ):
            patcher.start()
            self.addCleanup(patcher.stop)
        ensure_default_jobs(self.cache)
        with closing(self.cache.get_db()) as db, db:
            db.execute("UPDATE scheduled_jobs SET enabled = 0 WHERE id NOT IN ('plugin_index_check', 'tool_index_check')")

    def _next_run(self, job_id):
        return datetime.fromisoformat(self.cache.jobs.get(job_id)["next_run_at"])

    def test_idle_poll_does_not_visit_catalog_storage_at_old_default_deadlines(self):
        from services.artifact_index import _read_tool_inventory

        scheduler = SchedulerThread(self.cache, lambda: self.storage, dict, self.cache.get_db)
        with (
            patch("plugin_marketplace.scan_plugin_catalog", wraps=scan_plugin_catalog) as plugins,
            patch.object(plugin_index, "scan_plugin_catalog", wraps=scan_plugin_catalog) as plugin_rechecks,
            patch("services.artifact_index._read_tool_inventory", wraps=_read_tool_inventory) as tools,
        ):
            scheduler._tick()
            self.assertGreater(plugins.call_count, 0)
            self.assertGreater(tools.call_count, 0)
            deadline = self.now + timedelta(seconds=CATALOG_VERIFY_INTERVAL_SECONDS)
            runs = self.cache.jobs.recent_runs(2)
            self.assertEqual(self._next_run("plugin_index_check"), deadline, runs)
            self.assertEqual(self._next_run("tool_index_check"), deadline, runs)
            plugins.reset_mock()
            plugin_rechecks.reset_mock()
            tools.reset_mock()
            for seconds in (300, 300, 3600):
                self.now += timedelta(seconds=seconds)
                scheduler._tick()
            plugins.assert_not_called()
            plugin_rechecks.assert_not_called()
            tools.assert_not_called()
            self.now = deadline
            scheduler._tick()
            self.assertGreater(plugins.call_count, 0)
            self.assertGreater(tools.call_count, 0)

    def test_tool_retry_preserves_the_later_pending_spectrum_check(self):
        job_id = "tool_index_check"
        starting_time = self.now
        changed = {"errors": [], "indexed_count": 1, "duration_ms": 1, "changed_during_refresh": True}
        with (
            patch("services.artifact_index.refresh_tool_index", return_value=changed),
            patch("services.spectrum_release.read_latest_version", side_effect=OSError("Spectrum offline")),
        ):
            result = run_job_now(self.cache, self.storage, dict, self.cache.get_db, job_id, scheduled=True)
        self.assertIn("kept previous snapshot", result["summary"])
        self.assertEqual(self._next_run(job_id), starting_time + timedelta(seconds=CATALOG_CHANGED_RETRY_SECONDS))

        self.now = self._next_run(job_id)
        with patch("services.spectrum_release.read_latest_version", side_effect=AssertionError("checked before retry deadline")):
            result = run_job_now(self.cache, self.storage, dict, self.cache.get_db, job_id, scheduled=True)
        self.assertIn("verification retry pending", result["summary"])
        self.assertEqual(self._next_run(job_id), starting_time + timedelta(seconds=CATALOG_RETRY_SECONDS))

        self.now = self._next_run(job_id)
        result = run_job_now(self.cache, self.storage, dict, self.cache.get_db, job_id, scheduled=True)
        self.assertEqual(result["status"], "success")
        self.assertIn("verified snapshot", result["summary"])
        self.assertEqual(self._next_run(job_id), self.now + timedelta(seconds=CATALOG_VERIFY_INTERVAL_SECONDS))

    def test_failed_plugin_check_retries_without_changing_daily_interval(self):
        job_id = "plugin_index_check"
        with patch("plugin_marketplace.scan_plugin_catalog", side_effect=OSError("catalog disk unavailable")):
            result = run_job_now(self.cache, self.storage, dict, self.cache.get_db, job_id, scheduled=True)
        self.assertEqual(result["status"], "error")
        self.assertEqual(self._next_run(job_id), self.now + timedelta(seconds=CATALOG_RETRY_SECONDS))
        self.assertEqual(self.cache.jobs.get(job_id)["interval_seconds"], CATALOG_VERIFY_INTERVAL_SECONDS)


if __name__ == "__main__":
    unittest.main()
