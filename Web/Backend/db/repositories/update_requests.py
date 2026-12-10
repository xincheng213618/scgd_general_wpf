"""Persist and page individual update requests separately from download receipts."""

from contextlib import closing
from dataclasses import astuple, dataclass

from services.update_history import is_update_device_id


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


def write_update_request(db, event: UpdateRequestEvent) -> None:
    db.execute("""
        INSERT INTO update_request_log
            (requested_at, day, source_hint, device_id, machine_name, component_type,
             component_id, request_kind, client_version, target_version, status)
        VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
    """, astuple(event))


def list_update_requests(get_db, *, machine: str, component_type: str, page: int, page_size: int) -> dict:
    filters = []
    args = []
    if is_update_device_id(machine.lower()):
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
