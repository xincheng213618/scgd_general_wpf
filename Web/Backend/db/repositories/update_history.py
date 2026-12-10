"""Transactional storage and paged lookup of desktop download receipts."""

from __future__ import annotations

import sqlite3
from collections.abc import Callable
from contextlib import closing
from time import time

from services.update_history import UpdateSubmission, is_update_device_id


SUBMIT_WINDOW_SECONDS = 60
SUBMIT_DEVICE_LIMIT = 20
SUBMIT_SOURCE_LIMIT = 200
SUBMIT_GLOBAL_LIMIT = 800


class UpdateHistoryConflict(Exception):
    pass


class SqliteUpdateHistoryRepository:
    def __init__(self, connection_factory: Callable[[], sqlite3.Connection]):
        self._connection_factory = connection_factory

    def charge_submission(self, device_id: str, source_id: str) -> int:
        """Return the retry delay in seconds, or zero after consuming an attempt."""
        now = int(time())
        window = now - now % SUBMIT_WINDOW_SECONDS
        limits = {
            "global": SUBMIT_GLOBAL_LIMIT,
            "source:" + source_id: SUBMIT_SOURCE_LIMIT,
            "device:" + device_id: SUBMIT_DEVICE_LIMIT,
        }
        with closing(self._connection_factory()) as db, db:
            db.execute("BEGIN IMMEDIATE")
            active = db.execute(
                """SELECT bucket, attempt_count FROM update_history_submit_rate_limits
                   WHERE window_start = ? AND bucket IN (?, ?, ?)""",
                (window, *limits),
            ).fetchall()
            if any(row["attempt_count"] >= limits[row["bucket"]] for row in active):
                return window + SUBMIT_WINDOW_SECONDS - now
            db.execute("DELETE FROM update_history_submit_rate_limits WHERE window_start < ?", (window,))
            db.executemany(
                """INSERT INTO update_history_submit_rate_limits (bucket, window_start, attempt_count) VALUES (?, ?, 1)
                   ON CONFLICT(bucket) DO UPDATE SET
                       attempt_count = CASE WHEN window_start = excluded.window_start THEN attempt_count + 1 ELSE 1 END,
                       window_start = excluded.window_start""",
                ((bucket, window) for bucket in limits),
            )
        return 0

    def submit(self, device_id: str, submission: UpdateSubmission) -> None:
        with closing(self._connection_factory()) as db, db:
            for event in submission.events:
                inserted = db.execute(
                    """INSERT INTO update_history (
                           device_id, machine_name, event_id, component_type, component_id, from_version, to_version, updated_at
                       ) VALUES (?, ?, ?, ?, ?, ?, ?, ?)
                       ON CONFLICT(device_id, event_id) DO NOTHING""",
                    (device_id, submission.machine_name, *event),
                )
                if inserted.rowcount:
                    continue
                previous = db.execute(
                    """SELECT event_id, component_type, component_id, from_version, to_version, updated_at
                       FROM update_history WHERE device_id = ? AND event_id = ?""",
                    (device_id, event.event_id),
                ).fetchone()
                # The batch's current machine label can change between retries.
                if tuple(previous) != event:
                    raise UpdateHistoryConflict()

    def query(self, machine: str, component_type: str, page: int, page_size: int, *, before: str | None = None) -> dict:
        filters = []
        parameters = []
        if is_update_device_id(machine.lower()):
            filters.append("device_id = ?")
            parameters.append(machine.lower())
        elif machine:
            escaped = machine.replace("!", "!!").replace("%", "!%").replace("_", "!_")
            filters.append(
                "device_id IN (SELECT device_id FROM update_history WHERE machine_name LIKE ? ESCAPE '!')"
            )
            parameters.append(f"%{escaped}%")
        if component_type:
            filters.append("component_type = ?")
            parameters.append(component_type)
        if before is not None:
            filters.append("updated_at <= ?")
            parameters.append(before)
        where = "WHERE " + " AND ".join(filters) if filters else ""
        with closing(self._connection_factory()) as db, db:
            db.execute("BEGIN")
            total = db.execute(f"SELECT COUNT(*) FROM update_history {where}", parameters).fetchone()[0]
            items = db.execute(
                f"""SELECT device_id AS deviceId, machine_name AS machineName, event_id AS eventId,
                           component_type AS componentType, component_id AS componentId,
                           from_version AS fromVersion, to_version AS toVersion, updated_at AS updatedAt
                    FROM update_history {where}
                    ORDER BY updated_at DESC, device_id DESC, event_id DESC
                    LIMIT ? OFFSET ?""",
                (*parameters, page_size, (page - 1) * page_size),
            ).fetchall()
        return {"items": [dict(row) for row in items], "total": total, "page": page, "pageSize": page_size}
