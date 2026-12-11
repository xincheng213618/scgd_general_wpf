"""Read-only contract for the Web Operations overview."""

from __future__ import annotations

from datetime import datetime
from typing import Any, Protocol, TypedDict


class OperationsHostCounts(TypedDict):
    totalHosts: int
    onlineHosts: int


class OperationsAdminQuery(Protocol):
    def get_host_counts(self, *, now: datetime, host_id: str | None = None) -> OperationsHostCounts: ...

    def get_overview(
        self,
        *,
        now: datetime,
        host_limit: int,
        activity_limit: int,
        host_id: str | None = None,
    ) -> dict[str, Any]: ...
