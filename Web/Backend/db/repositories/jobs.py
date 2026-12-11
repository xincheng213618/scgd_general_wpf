"""SQLite adapter for scheduled jobs and job-run history."""

from __future__ import annotations

import sqlite3
from collections.abc import Callable
from contextlib import closing
from datetime import datetime, timedelta, timezone
from typing import Any


def _stored_job_time(value: str) -> datetime:
    timestamp = datetime.fromisoformat(value)
    if timestamp.tzinfo is None:
        return timestamp.replace(tzinfo=timezone.utc)
    return timestamp.astimezone(timezone.utc)


def _rebased_default_deadline(
    db: sqlite3.Connection, job_id: str, deadline: str | None, old_interval: int, new_interval: int,
) -> str | None:
    latest = db.execute(
        """SELECT status, finished_at, summary, error FROM job_runs
           WHERE job_id = ? ORDER BY id DESC LIMIT 1""",
        (job_id,),
    ).fetchone()
    if deadline is None or not latest or latest["status"] != "success" or latest["error"]:
        return deadline

    # Older checks could report partial or skipped work as successful.
    summary = str(latest["summary"] or "").strip().lower()
    unverified = ("changes queued", "in progress", "backfill deferred", "kept previous")
    if not summary or any(marker in summary for marker in unverified):
        return deadline

    try:
        finished_at = _stored_job_time(latest["finished_at"])
        old_offset = (_stored_job_time(deadline) - finished_at).total_seconds()
        # Existing jobs record finished_at just before calculating the next deadline.
        if abs(old_offset - old_interval) <= 1:
            return (finished_at + timedelta(seconds=new_interval)).isoformat()
    except (TypeError, ValueError, OverflowError):
        pass
    return deadline


class SqliteJobRepository:
    def __init__(self, connection_factory: Callable[[], sqlite3.Connection]):
        self._connection_factory = connection_factory

    def ensure_defaults(self, jobs: list[dict[str, Any]], now: str) -> None:
        db = self._connection_factory()
        try:
            for job in jobs:
                db.execute(
                    """INSERT INTO scheduled_jobs
                       (id, name, job_type, enabled, interval_seconds, next_run_at, config, created_at)
                       VALUES (?, ?, ?, 1, ?, ?, ?, ?)
                       ON CONFLICT(id) DO UPDATE SET
                           name = excluded.name,
                           job_type = excluded.job_type
                       WHERE scheduled_jobs.name IS NOT excluded.name OR scheduled_jobs.job_type IS NOT excluded.job_type""",
                    (
                        job["id"],
                        job["name"],
                        job["job_type"],
                        job["interval_seconds"],
                        now,
                        job["config"],
                        now,
                    ),
                )
                legacy_interval = job.get("legacy_default_interval_seconds")
                if legacy_interval is not None:
                    self._adopt_default_interval(db, job, legacy_interval)
            db.commit()
        except Exception as exc:
            db.rollback()
            print(f"[scheduler] ensure_default_jobs failed: {exc}")
        finally:
            db.close()

    @staticmethod
    def _adopt_default_interval(db: sqlite3.Connection, job: dict[str, Any], old_interval: int) -> None:
        row = db.execute(
            """SELECT next_run_at FROM scheduled_jobs
               WHERE id = ? AND enabled = 1 AND interval_seconds = ? AND config = '{}'""",
            (job["id"], old_interval),
        ).fetchone()
        if row is None:
            return

        new_interval = job["interval_seconds"]
        deadline = _rebased_default_deadline(db, job["id"], row["next_run_at"], old_interval, new_interval)
        db.execute(
            "UPDATE scheduled_jobs SET interval_seconds = ?, next_run_at = ?, config = ? WHERE id = ?",
            (new_interval, deadline, job["config"], job["id"]),
        )

    def list_with_latest_runs(self) -> list[dict[str, Any]]:
        db = self._connection_factory()
        try:
            rows = db.execute("SELECT * FROM scheduled_jobs ORDER BY id").fetchall()
            jobs = [dict(row) for row in rows]
            run_counts: dict[str, dict[str, int]] = {}
            for row in db.execute(
                """SELECT job_id, status, COUNT(*) AS count
                   FROM job_runs GROUP BY job_id, status"""
            ).fetchall():
                counts = run_counts.setdefault(
                    row["job_id"],
                    {"total": 0, "success": 0, "error": 0, "interrupted": 0, "running": 0},
                )
                count = int(row["count"] or 0)
                counts["total"] += count
                if row["status"] in counts:
                    counts[row["status"]] += count
            for job in jobs:
                run = db.execute(
                    "SELECT * FROM job_runs WHERE job_id = ? ORDER BY id DESC LIMIT 1",
                    (job["id"],),
                ).fetchone()
                job["latest_run"] = dict(run) if run else None
                job["run_counts"] = run_counts.get(
                    job["id"],
                    {"total": 0, "success": 0, "error": 0, "interrupted": 0, "running": 0},
                )
            return jobs
        finally:
            db.close()

    def list_overview(self) -> list[dict[str, Any]]:
        # The dashboard uses the latest outcome and enabled state, so avoid
        # aggregating all retained run history for that view.
        with closing(self._connection_factory()) as db:
            rows = db.execute(
                """SELECT job.id, job.name, job.job_type, job.enabled,
                          run.id AS run_id, run.status, run.summary, run.error
                   FROM scheduled_jobs AS job
                   LEFT JOIN job_runs AS run ON run.id = (
                       SELECT id FROM job_runs WHERE job_id = job.id ORDER BY id DESC LIMIT 1
                   )
                   ORDER BY job.id"""
            ).fetchall()
        return [
            {
                "id": row["id"],
                "name": row["name"],
                "job_type": row["job_type"],
                "enabled": row["enabled"],
                "latest_run": (
                    {"status": row["status"], "summary": row["summary"], "error": row["error"]}
                    if row["run_id"] is not None else None
                ),
            }
            for row in rows
        ]

    def get(self, job_id: str) -> dict[str, Any] | None:
        db = self._connection_factory()
        try:
            row = db.execute(
                "SELECT * FROM scheduled_jobs WHERE id = ?",
                (job_id,),
            ).fetchone()
            return dict(row) if row else None
        finally:
            db.close()

    def set_enabled(self, job_id: str, enabled: bool, updated_at: str) -> bool:
        db = self._connection_factory()
        try:
            cursor = db.execute(
                "UPDATE scheduled_jobs SET enabled = ?, updated_at = ? WHERE id = ?",
                (1 if enabled else 0, updated_at, job_id),
            )
            db.commit()
            return cursor.rowcount != 0
        except Exception:
            db.rollback()
            raise
        finally:
            db.close()

    def schedule_earlier(self, job_id: str, deadline: str) -> None:
        with closing(self._connection_factory()) as db, db:
            db.execute("BEGIN IMMEDIATE")
            job = db.execute(
                """SELECT next_run_at FROM scheduled_jobs WHERE id = ? AND enabled = 1
                   AND typeof(interval_seconds) IN ('integer', 'real') AND interval_seconds > 0
                   AND next_run_at IS NOT NULL""",
                (job_id,),
            ).fetchone()
            if job is None:
                return
            try:
                if _stored_job_time(job["next_run_at"]) <= _stored_job_time(deadline):
                    return
            except (TypeError, ValueError, OverflowError):
                # The scheduler treats an unreadable deadline as due.
                return
            db.execute("UPDATE scheduled_jobs SET next_run_at = ? WHERE id = ?", (deadline, job_id))

    def start_run(self, job_id: str, started_at: str) -> int | None:
        db = self._connection_factory()
        try:
            cursor = db.execute(
                "INSERT INTO job_runs (job_id, status, started_at) VALUES (?, 'running', ?)",
                (job_id, started_at),
            )
            db.commit()
            return int(cursor.lastrowid)
        except sqlite3.IntegrityError:
            db.rollback()
            running = db.execute(
                "SELECT 1 FROM job_runs WHERE job_id = ? AND status = 'running' LIMIT 1",
                (job_id,),
            ).fetchone()
            if running is not None:
                return None
            raise
        except Exception:
            db.rollback()
            raise
        finally:
            db.close()

    def complete_run(
        self,
        run_id: int,
        job_id: str,
        *,
        status: str,
        finished_at: str,
        duration_ms: int,
        summary: str,
        error: str,
        now_epoch_seconds: float,
        retry_interval_seconds: int | None = None,
    ) -> None:
        db = self._connection_factory()
        try:
            db.execute(
                """UPDATE job_runs SET status = ?, finished_at = ?, duration_ms = ?,
                                         summary = ?, error = ?
                   WHERE id = ?""",
                (status, finished_at, duration_ms, summary, error, run_id),
            )
            job = db.execute(
                "SELECT interval_seconds FROM scheduled_jobs WHERE id = ?",
                (job_id,),
            ).fetchone()
            interval = job["interval_seconds"] if job else None
            if interval and interval > 0:
                if retry_interval_seconds is not None and retry_interval_seconds > 0:
                    interval = min(interval, retry_interval_seconds)
                next_run_at = datetime.fromtimestamp(
                    now_epoch_seconds + interval,
                    tz=timezone.utc,
                ).isoformat()
                db.execute(
                    "UPDATE scheduled_jobs SET next_run_at = ?, updated_at = ? WHERE id = ?",
                    (next_run_at, finished_at, job_id),
                )
            db.commit()
        except Exception as exc:
            db.rollback()
            print(f"[scheduler] failed to update job run: {exc}")
        finally:
            db.close()

    def list_enabled(self) -> list[dict[str, Any]]:
        db = self._connection_factory()
        try:
            rows = db.execute(
                "SELECT * FROM scheduled_jobs WHERE enabled = 1"
            ).fetchall()
            return [dict(row) for row in rows]
        finally:
            db.close()

    def has_successful_run(self, job_id: str) -> bool:
        db = self._connection_factory()
        try:
            row = db.execute(
                """SELECT COUNT(*) AS cnt FROM job_runs
                   WHERE job_id = ? AND status = 'success'""",
                (job_id,),
            ).fetchone()
            return bool(row and row["cnt"] > 0)
        finally:
            db.close()

    def recent_runs(self, limit: int) -> list[dict[str, Any]]:
        db = self._connection_factory()
        try:
            rows = db.execute(
                "SELECT * FROM job_runs ORDER BY id DESC LIMIT ?",
                (limit,),
            ).fetchall()
            return [dict(row) for row in rows]
        finally:
            db.close()

    def list_runs_page(
        self,
        job_id: str,
        *,
        status: str | None,
        limit: int,
        offset: int,
    ) -> dict[str, Any]:
        db = self._connection_factory()
        try:
            where = "job_id = ?"
            parameters: list[Any] = [job_id]
            if status:
                where += " AND status = ?"
                parameters.append(status)
            total = int(db.execute(
                f"SELECT COUNT(*) FROM job_runs WHERE {where}",
                parameters,
            ).fetchone()[0])
            rows = db.execute(
                f"""SELECT * FROM job_runs WHERE {where}
                    ORDER BY id DESC LIMIT ? OFFSET ?""",
                [*parameters, limit, offset],
            ).fetchall()
            return {
                "items": [dict(row) for row in rows],
                "total": total,
                "limit": limit,
                "offset": offset,
            }
        finally:
            db.close()

    def recover_running_runs(self, finished_at: str) -> int:
        db = self._connection_factory()
        try:
            cursor = db.execute(
                """
                UPDATE job_runs
                SET status = 'interrupted',
                    finished_at = ?,
                    duration_ms = MAX(
                        0,
                        COALESCE(
                            CAST((julianday(?) - julianday(started_at)) * 86400000 AS INTEGER),
                            duration_ms,
                            0
                        )
                    ),
                    summary = CASE
                        WHEN COALESCE(summary, '') = '' THEN 'Interrupted by service restart'
                        ELSE summary
                    END,
                    error = CASE
                        WHEN COALESCE(error, '') = '' THEN 'The previous service process stopped before this run completed.'
                        ELSE error
                    END
                WHERE status = 'running'
                """,
                (finished_at, finished_at),
            )
            db.commit()
            return int(cursor.rowcount)
        except Exception:
            db.rollback()
            raise
        finally:
            db.close()

    def prune_history_before(self, cutoff: str) -> int:
        """Delete old completed runs while keeping every job's latest state."""
        db = self._connection_factory()
        try:
            cursor = db.execute(
                """DELETE FROM job_runs
                   WHERE started_at < ?
                     AND status <> 'running'
                     AND id NOT IN (
                         SELECT MAX(id) FROM job_runs GROUP BY job_id
                     )""",
                (cutoff,),
            )
            db.commit()
            return cursor.rowcount
        except Exception:
            db.rollback()
            raise
        finally:
            db.close()
