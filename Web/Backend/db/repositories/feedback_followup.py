"""Read the update evidence for a release once per distinct, exact feedback device ID."""

from __future__ import annotations

import json
from contextlib import closing
from dataclasses import dataclass
from datetime import datetime

from db.repositories.update_requests import SUCCESSFUL_APP_CHECK
from services.update_history import normalize_update_timestamp


@dataclass(slots=True)
class AppEvidence:
    version: str | None
    checked_at: str | None
    target_checked_at: str | None
    downloaded_at: str | None
    clock_skew: bool
    target_install: dict | None = None
    last_install: dict | None = None
    last_received_target: dict | None = None
    skewed_install: dict | None = None


def _utc(value: str | None) -> str | None:
    return normalize_update_timestamp(value, field="requested_at") if value else None


def read_followup_evidence(get_db, device_ids: set[str], target: str, now: datetime) -> dict[str, AppEvidence]:
    """Select last observations, not just the newest page of any component's history.

    Each feedback supplies its own start time at projection. A report can establish
    that the device ran the target without having an installation receipt.
    """
    if not device_ids:
        return {}
    params = {
        "ids": json.dumps(sorted(device_ids)), "target": target,
        # The writer uses UTC ISO strings with a +00:00 suffix for requests
        # and seven fractional places with a Z suffix for desktop receipts.
        "now": now.isoformat(), "end": _utc(now.isoformat()),
    }
    with closing(get_db()) as db:
        db.execute("BEGIN")
        rows = db.execute(f"""
            SELECT ids.value AS device_id, current.client_version, current.requested_at,
                   (SELECT requested_at FROM update_request_log
                    WHERE device_id = ids.value AND {SUCCESSFUL_APP_CHECK}
                      AND client_version = :target AND requested_at <= :now
                    ORDER BY requested_at DESC, id DESC LIMIT 1) AS target_check,
                   (SELECT updated_at FROM update_history
                    WHERE device_id = ids.value AND likely(component_type = 'app')
                      AND to_version = :target AND updated_at <= :end
                    ORDER BY updated_at DESC LIMIT 1) AS downloaded,
                   EXISTS (SELECT 1 FROM update_history
                           WHERE device_id = ids.value AND likely(component_type = 'app')
                             AND to_version = :target AND updated_at > :end) AS future_download
            FROM json_each(:ids) AS ids
            LEFT JOIN update_request_log AS current ON current.id = (
                SELECT id FROM update_request_log
                WHERE device_id = ids.value AND {SUCCESSFUL_APP_CHECK} AND requested_at <= :now
                ORDER BY requested_at DESC, id DESC LIMIT 1
            )
            """, params)
        evidence = {
            row["device_id"]: AppEvidence(
                row["client_version"], _utc(row["requested_at"]), _utc(row["target_check"]),
                row["downloaded"], bool(row["future_download"]),
            )
            for row in rows
        }

        # A late report can belong to an installation much earlier than the
        # feedback. Keep both clocks, even for a combined app+plugin operation.
        installs = db.execute("""
            SELECT r.device_id, r.completed_at, r.received_at,
                   json_extract(part.value, '$.toVersion') AS version
            FROM update_install_history AS r, json_each(r.components_json) AS part
            WHERE r.device_id IN (SELECT value FROM json_each(:ids))
              AND (r.received_at IS NULL OR r.received_at <= :end)
              AND json_extract(part.value, '$.componentType') = 'app'
            ORDER BY r.device_id, r.completed_at DESC, r.operation_id DESC
            """, params)
        for row in installs:
            item = evidence[row["device_id"]]
            install = {"version": row["version"], "completed_at": row["completed_at"], "received_at": row["received_at"]}
            if row["completed_at"] > (row["received_at"] or params["end"]):
                if row["version"] == target and not item.skewed_install:
                    item.skewed_install = install
                continue
            if not item.last_install:
                item.last_install = install
            if row["version"] != target:
                continue
            if not item.target_install:
                item.target_install = install
            if row["received_at"] and (not item.last_received_target
                                       or row["received_at"] > item.last_received_target["received_at"]):
                item.last_received_target = install
    return evidence
