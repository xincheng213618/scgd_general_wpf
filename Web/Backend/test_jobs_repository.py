"""Repository contracts for scheduled jobs and job-run history."""

from __future__ import annotations

import tempfile
import unittest
from contextlib import closing
from datetime import datetime, timezone
from pathlib import Path
from unittest.mock import patch

from db_cache import CacheManager


class JobRepositoryTests(unittest.TestCase):
    def setUp(self):
        self._temp = tempfile.TemporaryDirectory()
        self.cache = CacheManager(Path(self._temp.name) / "marketplace.db")
        self.cache.init_db()
        self.jobs = self.cache.jobs
        self.defaults = [
            {
                "id": "z-last",
                "name": "Last",
                "job_type": "test",
                "interval_seconds": 60,
                "config": "{}",
            },
            {
                "id": "a-first",
                "name": "First",
                "job_type": "test",
                "interval_seconds": 0,
                "config": "{}",
            },
        ]
        self.jobs.ensure_defaults(self.defaults, "2026-08-10T00:00:00+00:00")

    def tearDown(self):
        self._temp.cleanup()

    def test_list_is_sorted_and_keeps_null_latest_run(self):
        jobs = self.jobs.list_with_latest_runs()

        self.assertEqual([job["id"] for job in jobs], ["a-first", "z-last"])
        self.assertIsNone(jobs[0]["updated_at"])
        self.assertIsNone(jobs[0]["latest_run"])
        self.assertEqual(
            jobs[0]["run_counts"],
            {"total": 0, "success": 0, "error": 0, "interrupted": 0, "running": 0},
        )

    def test_defaults_refresh_owned_metadata_without_resetting_runtime_state(self):
        db = self.cache.get_db()
        try:
            db.execute(
                """UPDATE scheduled_jobs
                   SET name = 'Legacy name', job_type = 'legacy', enabled = 0,
                       interval_seconds = 900, next_run_at = '2026-08-11T00:00:00+00:00',
                       config = '{"custom":true}', updated_at = '2026-08-10T12:00:00+00:00'
                   WHERE id = 'a-first'"""
            )
            db.commit()
        finally:
            db.close()

        refreshed = [{
            **self.defaults[1],
            "name": "Account Security Cleanup",
            "job_type": "security_cleanup",
        }]
        self.jobs.ensure_defaults(refreshed, "2026-08-12T00:00:00+00:00")
        job = self.jobs.get("a-first")

        self.assertEqual(job["name"], "Account Security Cleanup")
        self.assertEqual(job["job_type"], "security_cleanup")
        self.assertEqual(job["enabled"], 0)
        self.assertEqual(job["interval_seconds"], 900)
        self.assertEqual(job["next_run_at"], "2026-08-11T00:00:00+00:00")
        self.assertEqual(job["config"], '{"custom":true}')
        self.assertEqual(job["created_at"], "2026-08-10T00:00:00+00:00")
        self.assertEqual(job["updated_at"], "2026-08-10T12:00:00+00:00")

    def test_daily_default_adopts_a_legacy_deadline_and_survives_old_registration(self):
        created = "2026-08-10T00:00:00+00:00"
        finished = "2026-08-10T04:00:02+00:00"
        restarted = "2026-08-10T08:00:00+00:00"
        legacy = {
            **self.defaults[0], "id": "plugin_index_check", "interval_seconds": 300,
        }
        tool = {**legacy, "id": "tool_index_check", "interval_seconds": 600}
        default_config = '{"default_interval_seconds":86400}'
        updated = [
            {**job, "legacy_default_interval_seconds": job["interval_seconds"],
             "interval_seconds": 86400, "config": default_config}
            for job in (legacy, tool)
        ]
        self.jobs.ensure_defaults([legacy], created)
        run_id = self.jobs.start_run(legacy["id"], created)
        self.jobs.complete_run(
            run_id, legacy["id"], status="success", finished_at=finished,
            duration_ms=2000, summary="No changes detected", error="",
            now_epoch_seconds=datetime.fromisoformat(finished).timestamp() + 0.25,
        )

        self.jobs.ensure_defaults(updated, restarted)
        adopted = self.jobs.get(legacy["id"])
        fresh = self.jobs.get(tool["id"])
        self.assertEqual(adopted["interval_seconds"], 86400)
        self.assertEqual(adopted["config"], default_config)
        self.assertEqual(adopted["next_run_at"], "2026-08-11T04:00:02+00:00")
        self.assertEqual(adopted["updated_at"], finished)
        self.assertEqual(adopted["created_at"], created)
        self.assertEqual(fresh["interval_seconds"], 86400)
        self.assertEqual(fresh["config"], default_config)
        self.assertEqual(fresh["next_run_at"], restarted)

        later = "2026-08-10T09:00:00+00:00"
        self.jobs.ensure_defaults(updated, later)
        self.jobs.ensure_defaults([legacy, tool], later)
        self.assertEqual(self.jobs.get(legacy["id"]), adopted)
        self.assertEqual(self.jobs.get(tool["id"]), fresh)

    def test_daily_default_preserves_disabled_custom_and_unrelated_definitions(self):
        created = "2026-08-10T00:00:00+00:00"
        legacy = {**self.defaults[0], "interval_seconds": 300}
        disabled = {**legacy, "id": "disabled"}
        custom_interval = {**legacy, "id": "custom_interval", "interval_seconds": 900}
        custom_config = {**legacy, "id": "custom_config", "config": '{"custom":true}'}
        unrelated = {**legacy, "id": "unrelated"}
        latched = [disabled, custom_interval, custom_config, unrelated]
        self.jobs.ensure_defaults(latched, created)
        self.jobs.set_enabled(disabled["id"], False, created)
        updated = [
            {**job, "legacy_default_interval_seconds": 300, "interval_seconds": 86400,
             "config": '{"default_interval_seconds":86400}'}
            for job in (disabled, custom_interval, custom_config)
        ]
        original = [self.jobs.get(job["id"]) for job in latched]

        self.jobs.ensure_defaults(updated, "2026-08-11T00:00:00+00:00")

        self.assertEqual([self.jobs.get(job["id"]) for job in latched], original)

    def test_daily_default_keeps_deadlines_for_unfinished_failed_or_special_schedules(self):
        finished = "2026-08-10T04:00:00+00:00"
        cadence = "2026-08-10T04:10:00+00:00"
        cases = {
            "dirty": ("success", "Refreshed; changes queued for next check", cadence),
            "deferred": ("success", "tools: No changes detected; Spectrum: kept previous snapshot", cadence),
            "running": ("running", "", cadence),
            "error": ("error", "Storage unavailable", cadence),
            "custom": ("success", "No changes detected", "2026-08-10T07:00:00+00:00"),
            "unstarted": (None, "", finished),
        }
        legacy = [{**self.defaults[0], "id": job_id, "interval_seconds": 600} for job_id in cases]
        self.jobs.ensure_defaults(legacy, finished)
        with closing(self.cache.get_db()) as db, db:
            for job_id, (status, summary, deadline) in cases.items():
                db.execute("UPDATE scheduled_jobs SET next_run_at = ? WHERE id = ?", (deadline, job_id))
                if status is not None:
                    db.execute(
                        "INSERT INTO job_runs (job_id, status, started_at, finished_at, summary) VALUES (?, ?, ?, ?, ?)",
                        (job_id, status, finished, None if status == "running" else finished, summary),
                    )

        self.jobs.ensure_defaults([
            {**job, "interval_seconds": 86400, "legacy_default_interval_seconds": 600,
             "config": '{"default_interval_seconds":86400}'}
            for job in legacy
        ], "2026-08-10T06:00:00+00:00")

        for job_id, (_, _, deadline) in cases.items():
            with self.subTest(job_id=job_id):
                job = self.jobs.get(job_id)
                self.assertEqual(job["interval_seconds"], 86400)
                self.assertEqual(job["next_run_at"], deadline)

    def test_list_attaches_only_latest_run(self):
        first = self.jobs.start_run("a-first", "2026-08-10T01:00:00+00:00")
        self.jobs.complete_run(
            first,
            "a-first",
            status="success",
            finished_at="2026-08-10T01:00:01+00:00",
            duration_ms=1000,
            summary="first",
            error="",
            now_epoch_seconds=0,
        )
        latest = self.jobs.start_run("a-first", "2026-08-10T02:00:00+00:00")

        job = self.jobs.list_with_latest_runs()[0]

        self.assertEqual(job["latest_run"]["id"], latest)
        self.assertEqual(job["latest_run"]["status"], "running")
        self.assertEqual(job["run_counts"]["total"], 2)
        self.assertEqual(job["run_counts"]["success"], 1)
        self.assertEqual(job["run_counts"]["running"], 1)

        overview = self.jobs.list_overview()
        self.assertEqual(overview, [
            {
                "id": "a-first", "name": "First", "job_type": "test", "enabled": 1,
                "latest_run": {"status": "running", "summary": None, "error": None},
            },
            {"id": "z-last", "name": "Last", "job_type": "test", "enabled": 1, "latest_run": None},
        ])

    def test_start_run_is_single_flight_per_job(self):
        first = self.jobs.start_run("a-first", "2026-08-10T01:00:00+00:00")
        duplicate = self.jobs.start_run("a-first", "2026-08-10T01:00:01+00:00")

        self.assertIsInstance(first, int)
        self.assertIsNone(duplicate)
        self.assertEqual(self.jobs.list_runs_page(
            "a-first", status="running", limit=20, offset=0
        )["total"], 1)

    def test_run_history_page_filters_and_paginates(self):
        for index, status in enumerate(("success", "error", "success"), start=1):
            run_id = self.jobs.start_run(
                "a-first", f"2026-08-10T0{index}:00:00+00:00"
            )
            self.assertIsNotNone(run_id)
            self.jobs.complete_run(
                run_id,
                "a-first",
                status=status,
                finished_at=f"2026-08-10T0{index}:00:01+00:00",
                duration_ms=index * 100,
                summary=f"run {index}",
                error="boom" if status == "error" else "",
                now_epoch_seconds=0,
            )

        page = self.jobs.list_runs_page(
            "a-first", status="success", limit=1, offset=1
        )

        self.assertEqual(page["total"], 2)
        self.assertEqual(page["limit"], 1)
        self.assertEqual(page["offset"], 1)
        self.assertEqual([item["summary"] for item in page["items"]], ["run 1"])

    def test_recover_running_runs_marks_abandoned_records_interrupted(self):
        run_id = self.jobs.start_run("a-first", "2026-08-10T01:00:00+00:00")

        recovered = self.jobs.recover_running_runs("2026-08-10T01:00:02+00:00")
        run = self.jobs.list_runs_page(
            "a-first", status="interrupted", limit=20, offset=0
        )["items"][0]

        self.assertEqual(recovered, 1)
        self.assertEqual(run["id"], run_id)
        self.assertEqual(run["status"], "interrupted")
        self.assertEqual(run["finished_at"], "2026-08-10T01:00:02+00:00")
        self.assertGreaterEqual(run["duration_ms"], 1999)
        self.assertIn("service process stopped", run["error"])
        self.assertIsInstance(
            self.jobs.start_run("a-first", "2026-08-10T01:00:03+00:00"),
            int,
        )

    def test_enable_disable_is_transactional_and_reports_missing_job(self):
        self.assertTrue(
            self.jobs.set_enabled(
                "a-first", False, "2026-08-10T03:00:00+00:00"
            )
        )
        self.assertEqual(self.jobs.get("a-first")["enabled"], 0)
        self.assertEqual(
            self.jobs.get("a-first")["updated_at"],
            "2026-08-10T03:00:00+00:00",
        )
        self.assertFalse(
            self.jobs.set_enabled(
                "missing", True, "2026-08-10T03:00:01+00:00"
            )
        )

    def test_schedule_earlier_only_changes_valid_later_deadlines_for_enabled_recurring_jobs(self):
        created = "2026-08-10T00:00:00+00:00"
        deadline = "2026-08-10T04:00:00.150000+00:00"
        later = "2026-08-10T04:00:00.150010+00:00"
        cases = {
            "later": (4321, later),
            "earlier": (300, "2026-08-10T04:00:00.149999+00:00"),
            "same_time": (300, "2026-08-10T06:00:00.150000+02:00"),
            "unset": (300, None),
            "invalid": (300, "2026-08-32T00:00:00+00:00"),
            "sqlite_only": (300, "4000000"),
            "disabled": (300, later),
            "nonrecurring": (0, later),
            "no_interval": (None, later),
            "invalid_interval": ("unknown", later),
        }
        self.jobs.ensure_defaults([
            {**self.defaults[0], "id": job_id, "interval_seconds": interval, "config": '{"custom":true}'}
            for job_id, (interval, _) in cases.items()
        ], created)
        self.jobs.set_enabled("disabled", False, created)
        with closing(self.cache.get_db()) as db, db:
            db.executemany(
                "UPDATE scheduled_jobs SET next_run_at = ?, updated_at = ? WHERE id = ?",
                [(next_run_at, created, job_id) for job_id, (_, next_run_at) in cases.items()],
            )
        original = {job_id: self.jobs.get(job_id) for job_id in cases}

        self.jobs.schedule_earlier("later", "2026-02-30T00:00:00+00:00")
        self.assertEqual(self.jobs.get("later"), original["later"])
        for job_id in cases:
            self.jobs.schedule_earlier(job_id, deadline)
        self.jobs.schedule_earlier("later", later)
        self.jobs.schedule_earlier("unknown_job", deadline)

        original["later"]["next_run_at"] = deadline
        self.assertEqual({job_id: self.jobs.get(job_id) for job_id in cases}, original)
        self.assertIsNone(self.jobs.get("unknown_job"))

    def test_complete_run_updates_history_and_next_run_in_one_transaction(self):
        run_id = self.jobs.start_run("z-last", "2026-08-10T04:00:00+00:00")
        self.jobs.complete_run(
            run_id,
            "z-last",
            status="error",
            finished_at="2026-08-10T04:00:02+00:00",
            duration_ms=2000,
            summary="failed",
            error="boom",
            now_epoch_seconds=0,
        )

        run = self.jobs.recent_runs(1)[0]
        job = self.jobs.get("z-last")
        self.assertEqual(run["status"], "error")
        self.assertEqual(run["error"], "boom")
        self.assertEqual(run["duration_ms"], 2000)
        self.assertEqual(
            job["next_run_at"],
            datetime.fromtimestamp(60, tz=timezone.utc).isoformat(),
        )

    def test_retry_deadline_does_not_replace_the_daily_interval_or_lengthen_a_custom_interval(self):
        time = "2026-08-10T04:00:00+00:00"
        start = datetime.fromisoformat(time).timestamp()
        daily = {**self.defaults[0], "id": "daily", "interval_seconds": 86400}
        unscheduled = {**daily, "id": "unscheduled", "interval_seconds": None}
        self.jobs.ensure_defaults([daily, unscheduled], time)

        for retry_seconds, status, expected_deadline in (
            (3600, "error", "2026-08-10T05:00:00+00:00"),
            (None, "success", "2026-08-11T04:00:00+00:00"),
        ):
            run_id = self.jobs.start_run("daily", time)
            self.jobs.complete_run(
                run_id, "daily", status=status, finished_at=time, duration_ms=0,
                summary=status, error="", now_epoch_seconds=start, retry_interval_seconds=retry_seconds,
            )
            job = self.jobs.get("daily")
            self.assertEqual(job["next_run_at"], expected_deadline)
            self.assertEqual(job["interval_seconds"], 86400)

        for job_id, retry, expected_deadline in (
            ("z-last", 3600, "2026-08-10T04:01:00+00:00"),
            ("z-last", 0, "2026-08-10T04:01:00+00:00"),
            ("a-first", 3600, "2026-08-10T00:00:00+00:00"),
            ("unscheduled", 3600, time),
            ("missing", 3600, None),
        ):
            with self.subTest(job_id=job_id, retry=retry):
                run_id = self.jobs.start_run(job_id, time)
                self.jobs.complete_run(
                    run_id, job_id, status="error", finished_at=time, duration_ms=0,
                    summary="retry", error="failed", now_epoch_seconds=start, retry_interval_seconds=retry,
                )
                job = self.jobs.get(job_id) or {}
                self.assertEqual(job.get("next_run_at"), expected_deadline)

    def test_prune_history_keeps_latest_and_running_runs(self):
        db = self.cache.get_db()
        try:
            rows = [
                ("a-first", "success", "2026-01-01T00:00:00+00:00"),
                ("a-first", "running", "2026-01-02T00:00:00+00:00"),
                ("a-first", "error", "2026-01-03T00:00:00+00:00"),
                ("z-last", "success", "2026-01-01T00:00:00+00:00"),
                ("z-last", "success", "2026-08-01T00:00:00+00:00"),
            ]
            db.executemany(
                "INSERT INTO job_runs (job_id, status, started_at) VALUES (?, ?, ?)",
                rows,
            )
            db.commit()
        finally:
            db.close()

        deleted = self.jobs.prune_history_before("2026-07-01T00:00:00+00:00")

        runs = sorted(self.jobs.recent_runs(10), key=lambda run: run["id"])
        self.assertEqual(deleted, 2)
        self.assertEqual(
            [(run["job_id"], run["status"]) for run in runs],
            [
                ("a-first", "running"),
                ("a-first", "error"),
                ("z-last", "success"),
            ],
        )

    def test_scheduler_registers_and_runs_configured_retention(self):
        from services.scheduler import ensure_default_jobs, run_job_now

        ensure_default_jobs(self.cache)

        db = self.cache.get_db()
        try:
            db.execute(
                "INSERT INTO job_runs (job_id, status, started_at) VALUES (?, ?, ?)",
                ("a-first", "success", "2000-01-01T00:00:00+00:00"),
            )
            db.execute(
                "INSERT INTO job_runs (job_id, status, started_at) VALUES (?, ?, ?)",
                ("a-first", "success", "2999-01-01T00:00:00+00:00"),
            )
            db.commit()
        finally:
            db.close()

        result = run_job_now(
            self.cache,
            Path(self._temp.name),
            lambda: {"job_run_retention_days": 45},
            self.cache.get_db,
            "job_history_retention",
        )

        self.assertIsNotNone(self.jobs.get("job_history_retention"))
        self.assertEqual(result["status"], "success")
        self.assertIn("Pruned 1 job runs", result["summary"])
        self.assertIn("45 days retained", result["summary"])

    def test_scheduler_skips_duplicate_manual_run(self):
        from services.scheduler import ensure_default_jobs, run_job_now

        ensure_default_jobs(self.cache)
        active_run = self.jobs.start_run(
            "cache_cleanup", "2026-08-10T01:00:00+00:00"
        )

        result = run_job_now(
            self.cache,
            Path(self._temp.name),
            lambda: {},
            self.cache.get_db,
            "cache_cleanup",
        )

        self.assertIsNotNone(active_run)
        self.assertEqual(result["status"], "skipped")
        self.assertIsNone(result["run_id"])
        self.assertEqual(result["error"], "Job is already running")

    def test_tool_inventory_failure_is_recorded_and_keeps_committed_catalog(self):
        from services.artifact_index import get_tool_index_snapshot, refresh_tool_index
        from services.scheduler import ensure_default_jobs, run_job_now

        storage = Path(self._temp.name) / "artifacts"
        tools = storage / "Tool"
        tools.mkdir(parents=True)
        (tools / "Utility.exe").write_bytes(b"existing tool")
        self.assertFalse(refresh_tool_index(self.cache, storage)["errors"])
        snapshot = get_tool_index_snapshot(self.cache, storage)
        ensure_default_jobs(self.cache)

        with patch("services.artifact_index._read_tool_inventory", side_effect=OSError("artifact storage unavailable")):
            result = run_job_now(self.cache, storage, dict, self.cache.get_db, "tool_index_check", scheduled=True)

        self.assertEqual(result["status"], "error")
        self.assertEqual(result["error"], "artifact storage unavailable")
        self.assertEqual(self.cache.index_states.get("tools")["status"], "error")
        self.assertEqual(get_tool_index_snapshot(self.cache, storage), snapshot)


if __name__ == "__main__":
    unittest.main()
