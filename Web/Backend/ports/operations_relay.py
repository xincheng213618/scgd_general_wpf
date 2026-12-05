"""Persistence boundary for legacy Operations relay hosts, tasks, and receipts."""

from __future__ import annotations

from dataclasses import dataclass
from typing import Any, Literal, Protocol


@dataclass(frozen=True)
class TaskCreation:
    status: Literal["created", "deduplicated", "host_not_found", "support_session_not_active"]
    task_id: str | None = None


class OperationsRelayStore(Protocol):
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
    ) -> None: ...

    def poll_tasks(self, host_id: str, delivered_at: str) -> list[dict[str, Any]]: ...

    def list_tasks(self, host_id: str) -> list[dict[str, Any]]: ...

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
    ) -> TaskCreation: ...

    def record_receipt(
        self,
        *,
        receipt_id: str,
        task_id: str,
        host_id: str,
        status: str,
        evidence_json: str,
        created_at: str,
    ) -> bool: ...

    def list_hosts(self) -> list[dict[str, Any]]: ...

    def list_receipts(self, host_id: str) -> list[dict[str, Any]]: ...
