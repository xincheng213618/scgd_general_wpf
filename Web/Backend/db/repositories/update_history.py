"""Transactional storage and paged lookup of desktop updates."""

from __future__ import annotations

import json
import sqlite3
from collections.abc import Callable
from contextlib import closing
from datetime import datetime, timezone
from heapq import merge
from time import time

from db.repositories.update_requests import app_version_transitions
from services.update_history import InstalledUpdateSubmission, UpdateSubmission, is_update_device_id, normalize_update_timestamp
from services.update_ip_location import lookup_update_ip_location


SUBMIT_WINDOW_SECONDS = 60
SUBMIT_DEVICE_LIMIT = 20
SUBMIT_SOURCE_LIMIT = 200
SUBMIT_GLOBAL_LIMIT = 800


class UpdateHistoryConflict(Exception):
    pass


def _install_item(row: sqlite3.Row) -> dict:
    components = json.loads(row["components_json"])
    for component in components:
        del component["eventId"]
    return {
        "operationId": row["operationId"], "completedAt": row["completedAt"], "components": components,
        "reportIp": row["report_ip"], "reportLocation": row["report_location"],
    }


def _timeline_observations(db: sqlite3.Connection, device_id: str, before: str | None, *, after: str | None = None):
    for observed, previous in app_version_transitions(db, device_id):
        observed_at = normalize_update_timestamp(observed["firstReportedAt"], field="firstReportedAt")
        if after is not None and observed_at <= after:
            break
        if before is not None and observed_at > before:
            continue
        if previous:
            previous_at = normalize_update_timestamp(previous["lastReportedAt"], field="lastReportedAt")
            candidates = db.execute(
                """SELECT components_json FROM update_install_history
                   WHERE device_id = ? AND completed_at > ? AND completed_at <= ?""",
                (device_id, previous_at, observed_at),
            )
            if any(
                component["componentType"] == "app" and component["fromVersion"] == previous["version"]
                and component["toVersion"] == observed["version"]
                for row in candidates for component in json.loads(row["components_json"])
            ):
                continue
        yield observed_at, {"kind": "observed", **observed, "previousVersion": previous["version"] if previous else None}


def latest_update_source(db: sqlite3.Connection, device_id: str) -> dict | None:
    """Use the newest change on the device timeline, falling back to its baseline only."""
    install = db.execute(
        """SELECT completed_at AS updatedAt, report_ip AS reportIp, report_location AS reportLocation
           FROM update_install_history WHERE device_id = ?
           ORDER BY completed_at DESC, operation_id DESC LIMIT 1""",
        (device_id,),
    ).fetchone()
    after = install["updatedAt"] if install else None
    observation = next(_timeline_observations(db, device_id, before=None, after=after), None)
    if observation:
        observed_at, item = observation
        # First sight of a version alone does not supersede a confirmed installation.
        if item["previousVersion"] or not install:
            return {
                "kind": "observed" if item["previousVersion"] else "baseline", "updatedAt": observed_at,
                "reportIp": item["reportIp"], "reportLocation": item["reportLocation"],
            }
    return {"kind": "installed", **install} if install else None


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

    def submit_install(self, device_id: str, submission: InstalledUpdateSubmission, *, report_ip: str | None) -> None:
        components = [
            {"eventId": part.event_id, "componentType": part.component_type, "componentId": part.component_id,
             "fromVersion": part.from_version, "toVersion": part.to_version}
            for part in sorted(submission.components, key=lambda part: (part.component_type, part.component_id))
        ]
        payload = json.dumps(components, ensure_ascii=False, separators=(",", ":"))
        received_at = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%f0Z")
        with closing(self._connection_factory()) as db, db:
            inserted = db.execute(
                """INSERT INTO update_install_history
                       (device_id, operation_id, machine_name, completed_at, received_at, components_json, report_ip)
                   VALUES (?, ?, ?, ?, ?, ?, ?)
                   ON CONFLICT(device_id, operation_id) DO NOTHING""",
                (device_id, submission.operation_id, submission.machine_name, submission.completed_at, received_at, payload, report_ip),
            )
            if inserted.rowcount:
                report_location = lookup_update_ip_location(report_ip) if report_ip else None
                if report_location:
                    db.execute(
                        """UPDATE update_install_history SET report_location = ?
                           WHERE device_id = ? AND operation_id = ?""",
                        (report_location, device_id, submission.operation_id),
                    )
                return
            previous = db.execute(
                """SELECT completed_at, components_json FROM update_install_history
                   WHERE device_id = ? AND operation_id = ?""",
                (device_id, submission.operation_id),
            ).fetchone()
            # A retry must preserve the first receipt time and IP, even from another network.
            if tuple(previous) != (submission.completed_at, payload):
                raise UpdateHistoryConflict()

    def query_timeline(self, device_ids: list[str], page: int, page_size: int, *, before: str | None = None) -> dict:
        where = "WHERE device_id IN (SELECT value FROM json_each(?))"
        parameters = [json.dumps(device_ids)]
        if before is not None:
            where += " AND completed_at <= ?"
            parameters.append(before)
        offset = (page - 1) * page_size
        total = 0
        items = []
        with closing(self._connection_factory()) as db:
            db.execute("BEGIN")
            rows = db.execute(
                f"""SELECT device_id, operation_id AS operationId, completed_at AS completedAt, components_json,
                           report_ip, report_location
                    FROM update_install_history {where}
                    ORDER BY completed_at DESC, operation_id DESC, device_id""",
                parameters,
            )
            installs = ((row["completedAt"], {"kind": "installed", **_install_item(row)}) for row in rows)
            # Infer transitions within each source, then interleave events without inventing upgrades between routes.
            observations = [_timeline_observations(db, device_id, before) for device_id in device_ids]
            timeline = merge(installs, *observations, key=lambda entry: entry[0], reverse=True)
            for total, (_, item) in enumerate(timeline, start=1):
                if offset < total <= offset + page_size:
                    items.append(item)
        return {"items": items, "total": total, "page": page, "pageSize": page_size}

    def query(self, machine: str, component_type: str, page: int, page_size: int, *, before: str | None = None,
              device_ids: list[str] | None = None) -> dict:
        filters = []
        parameters = []
        if device_ids:
            filters.append("device_id IN (SELECT value FROM json_each(?))")
            parameters.append(json.dumps(device_ids))
        elif is_update_device_id(machine.lower()):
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
