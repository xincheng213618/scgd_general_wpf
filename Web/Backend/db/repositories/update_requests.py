"""Persist and page individual update requests separately from download receipts."""

import json
from contextlib import closing
from dataclasses import astuple, dataclass
from itertools import chain, groupby, pairwise

from services.update_history import is_update_device_id
from services.update_ip_location import lookup_update_ip_location


@dataclass(frozen=True, slots=True)
class UpdateRequestEvent:
    requested_at: str
    day: str
    source_hint: str | None
    device_id: str | None
    machine_name: str | None
    component_type: str
    component_id: str | None
    request_kind: str
    client_version: str | None
    target_version: str | None
    status: int
    report_ip: str | None = None


def write_update_request(db, event: UpdateRequestEvent) -> None:
    report_location = lookup_update_ip_location(event.report_ip) if event.report_ip else None
    db.execute("""
        INSERT INTO update_request_log
            (requested_at, day, source_hint, device_id, machine_name, component_type,
             component_id, request_kind, client_version, target_version, status, report_ip, report_location)
        VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
    """, (*astuple(event), report_location))


def list_update_requests(get_db, *, machine: str, component_type: str, page: int, page_size: int,
                         device_ids: list[str] | None = None) -> dict:
    filters = []
    args = []
    if device_ids:
        filters.append("device_id IN (SELECT value FROM json_each(?))")
        args.append(json.dumps(device_ids))
    elif is_update_device_id(machine.lower()):
        filters.append("device_id = ?")
        args.append(machine.lower())
    elif machine:
        # INSTR treats every character in a machine-name search literally.
        filters.append("(source_hint = ? OR instr(lower(machine_name), lower(?)) > 0)")
        args.extend((machine.lower(), machine))
    if component_type:
        filters.append("component_type = ?")
        args.append(component_type)
    where = " WHERE " + " AND ".join(filters) if filters else ""

    with closing(get_db()) as db:
        db.execute("BEGIN")
        total = db.execute("SELECT count(*) FROM update_request_log" + where, args).fetchone()[0]
        rows = db.execute("""
            SELECT id, requested_at AS requestedAt, device_id AS deviceId, machine_name AS machineName,
                   source_hint AS sourceHint, component_type AS componentType, component_id AS componentId,
                   request_kind AS requestKind, client_version AS fromVersion, target_version AS targetVersion, status
            FROM update_request_log
        """ + where + " ORDER BY requested_at DESC, id DESC LIMIT ? OFFSET ?",
            [*args, page_size, (page - 1) * page_size]).fetchall()
    return {"items": [dict(row) for row in rows], "page": page, "pageSize": page_size, "total": total}


# Without ANALYZE, SQLite can scan every app check for each device sharing a name.
# The component is common, whereas the device ID narrows the ordered lookup.
SUCCESSFUL_APP_CHECK = """
    likely(component_type = 'app') AND request_kind = 'check'
    AND client_version IS NOT NULL AND client_version != ''
    AND (status BETWEEN 200 AND 299 OR status = 304)
"""


def latest_app_check_source(db, device_id: str) -> dict | None:
    row = db.execute(f"""
        SELECT requested_at AS requestedAt, report_ip AS reportIp, report_location AS reportLocation
        FROM update_request_log
        WHERE device_id = ? AND {SUCCESSFUL_APP_CHECK} AND report_ip > ''
        ORDER BY requested_at DESC, id DESC LIMIT 1
    """, (device_id,)).fetchone()
    return dict(row) if row else None


def _app_version_spans(db, device_id: str):
    rows = db.execute(f"""
        SELECT id, requested_at, client_version, report_ip, report_location
        FROM update_request_log
        WHERE device_id = ? AND {SUCCESSFUL_APP_CHECK}
        ORDER BY requested_at DESC, id DESC
    """, (device_id,))
    for version, observations in groupby(rows, key=lambda row: row["client_version"]):
        latest = earliest = next(observations)
        for observation in observations:
            earliest = observation
        yield {
            "id": latest["id"],
            "version": version,
            "firstReportedAt": earliest["requested_at"],
            "lastReportedAt": latest["requested_at"],
            "reportIp": earliest["report_ip"],
            "reportLocation": earliest["report_location"],
        }


def app_version_transitions(db, device_id: str):
    """Yield each observed span with its preceding span, if retained."""
    return pairwise(chain(_app_version_spans(db, device_id), (None,)))
