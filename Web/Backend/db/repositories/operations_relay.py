"""SQLite adapter for legacy Operations relay hosts, tasks, and receipts."""

from __future__ import annotations

import json
import sqlite3
from collections.abc import Callable
from typing import Any

from ports.operations_relay import TaskCreation
from ports.operations_support import OperationsSupportStore


class SqliteOperationsRelayStore:
    def __init__(
        self,
        connection_factory: Callable[[], sqlite3.Connection],
        support_store: OperationsSupportStore,
    ):
        self._connection_factory = connection_factory
        self._support_store = support_store

    def store_heartbeat(
        self,
        *,
        host_id: str,
        display_name: str,
        app_version: str,
        status: str,
        capabilities_json: str,
        snapshot_json: str,
        seen_at: str,
    ) -> None:
        db = self._connection_factory()
        try:
            db.execute(
                """INSERT INTO operations_hosts
                   (host_id, display_name, app_version, status, capabilities, snapshot, last_seen_at, created_at, updated_at)
                   VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)
                   ON CONFLICT(host_id) DO UPDATE SET display_name=excluded.display_name,
                     app_version=excluded.app_version, status=excluded.status,
                     capabilities=excluded.capabilities, snapshot=excluded.snapshot,
                     last_seen_at=excluded.last_seen_at, updated_at=excluded.updated_at""",
                (host_id, display_name, app_version, status, capabilities_json, snapshot_json, seen_at, seen_at, seen_at),
            )
            db.commit()
        finally:
            db.close()

    def poll_tasks(self, host_id: str, delivered_at: str) -> list[dict[str, Any]]:
        db = self._connection_factory()
        try:
            rows = db.execute(
                """SELECT * FROM operations_tasks
                   WHERE host_id=? AND status IN ('queued','delivered') AND expires_at>?
                   ORDER BY created_at LIMIT 50""",
                (host_id, delivered_at),
            ).fetchall()
            task_ids = [row["task_id"] for row in rows if row["status"] == "queued"]
            if task_ids:
                placeholders = ",".join("?" for _ in task_ids)
                db.execute(
                    f"UPDATE operations_tasks SET status='delivered', delivered_at=? WHERE task_id IN ({placeholders})",
                    (delivered_at, *task_ids),
                )
                db.commit()
            return [{**dict(row), "payload": json.loads(row["payload"])} for row in rows]
        finally:
            db.close()

    def list_tasks(self, host_id: str) -> list[dict[str, Any]]:
        db = self._connection_factory()
        try:
            if host_id:
                rows = db.execute(
                    "SELECT * FROM operations_tasks WHERE host_id=? ORDER BY created_at DESC LIMIT 500",
                    (host_id,),
                ).fetchall()
            else:
                rows = db.execute("SELECT * FROM operations_tasks ORDER BY created_at DESC LIMIT 500").fetchall()
            return [{**dict(row), "payload": json.loads(row["payload"])} for row in rows]
        finally:
            db.close()

    def create_task(
        self,
        *,
        task_id: str,
        host_id: str,
        capability_id: str,
        payload_json: str,
        idempotency_key: str,
        created_by: str,
        created_at: str,
        expires_at: str,
        support_session_id: str | None,
    ) -> TaskCreation:
        db = self._connection_factory()
        try:
            host = db.execute("SELECT host_id FROM operations_hosts WHERE host_id=?", (host_id,)).fetchone()
            if not host:
                return TaskCreation("host_not_found")
            if support_session_id and self._support_store.latest_state(host_id, support_session_id) != "session.active":
                return TaskCreation("support_session_not_active")
            try:
                db.execute(
                    """INSERT INTO operations_tasks
                       (task_id, host_id, capability_id, payload, status, idempotency_key, created_by, created_at, expires_at)
                       VALUES (?, ?, ?, ?, 'queued', ?, ?, ?, ?)""",
                    (task_id, host_id, capability_id, payload_json, idempotency_key, created_by, created_at, expires_at),
                )
                db.commit()
            except sqlite3.IntegrityError as exc:
                if "UNIQUE" not in str(exc).upper():
                    raise
                existing = db.execute(
                    "SELECT task_id FROM operations_tasks WHERE host_id=? AND idempotency_key=?",
                    (host_id, idempotency_key),
                ).fetchone()
                if not existing:
                    raise
                return TaskCreation("deduplicated", existing["task_id"])
            return TaskCreation("created", task_id)
        finally:
            db.close()

    def record_receipt(
        self,
        *,
        receipt_id: str,
        task_id: str,
        host_id: str,
        status: str,
        evidence_json: str,
        created_at: str,
    ) -> bool:
        db = self._connection_factory()
        try:
            task = db.execute("SELECT * FROM operations_tasks WHERE task_id=? AND host_id=?", (task_id, host_id)).fetchone()
            if not task:
                return False
            db.execute(
                """INSERT INTO operations_task_receipts
                   (receipt_id, task_id, host_id, status, evidence, created_at)
                   VALUES (?, ?, ?, ?, ?, ?)""",
                (receipt_id, task_id, host_id, status, evidence_json, created_at),
            )
            task_status = status if status in {"completed", "failed", "rejected"} else "accepted"
            db.execute("UPDATE operations_tasks SET status=? WHERE task_id=?", (task_status, task_id))
            db.commit()
            return True
        finally:
            db.close()

    def list_hosts(self) -> list[dict[str, Any]]:
        db = self._connection_factory()
        try:
            rows = db.execute("SELECT * FROM operations_hosts ORDER BY last_seen_at DESC LIMIT 500").fetchall()
            return [
                {**dict(row), "capabilities": json.loads(row["capabilities"]), "snapshot": json.loads(row["snapshot"])}
                for row in rows
            ]
        finally:
            db.close()

    def list_receipts(self, host_id: str) -> list[dict[str, Any]]:
        db = self._connection_factory()
        try:
            if host_id:
                rows = db.execute(
                    "SELECT * FROM operations_task_receipts WHERE host_id=? ORDER BY created_at DESC LIMIT 500",
                    (host_id,),
                ).fetchall()
            else:
                rows = db.execute(
                    "SELECT * FROM operations_task_receipts ORDER BY created_at DESC LIMIT 500"
                ).fetchall()
            return [{**dict(row), "evidence": json.loads(row["evidence"])} for row in rows]
        finally:
            db.close()
