"""SQLite queries and atomic revisions for manually managed customer workstations."""

from __future__ import annotations

import json
import sqlite3
from contextlib import closing
from uuid import uuid4

from db_cache import CacheManager, now_iso
from services.request_context import Actor
from services.workstations import observation_period


class WorkstationNotFound(LookupError):
    pass


class WorkstationConflict(Exception):
    pass


def _name_key(profile: dict) -> str:
    return "\n".join(profile[key].casefold() for key in ("customer", "project", "name"))


def _profile(row: sqlite3.Row) -> dict:
    return {
        "customer": row["customer"], "project": row["project"], "name": row["name"],
        "deviceId": row["device_id"], "archived": bool(row["archived"]), "notes": row["notes"],
    }


def _read_current(db: sqlite3.Connection, station_id: str, expected_revision: int | None = None):
    row = db.execute("SELECT * FROM workstations WHERE id = ?", (station_id,)).fetchone()
    if row is None:
        raise WorkstationNotFound("未找到工位档案")
    if expected_revision is not None and row["revision"] != expected_revision:
        raise WorkstationConflict("工位档案已变更，请保留草稿并刷新后核对")
    return row


def needs_device_confirmation(cache: CacheManager, station_id: str | None, device_id: str) -> bool:
    """Check before opening the write transaction; a feedback-only device may require a directory read."""
    with closing(cache.get_read_db()) as db:
        return db.execute("""
            SELECT 1 FROM workstations WHERE id = ? AND device_id = ? AND archived = 0
            UNION ALL SELECT 1 FROM update_request_log WHERE device_id = ?
            UNION ALL SELECT 1 FROM update_install_history WHERE device_id = ?
            UNION ALL SELECT 1 FROM update_history WHERE device_id = ?
            LIMIT 1
        """, (station_id, device_id, device_id, device_id, device_id)).fetchone() is None


def _record(db: sqlite3.Connection, station_id: str, revision: int, profile: dict, actor: Actor,
            action: str, recorded_at: str, baseline: dict | None = None) -> dict:
    db.execute("""
        INSERT INTO workstation_revisions
            (workstation_id, revision, action, profile_json, baseline_json, actor_type, actor_id, recorded_at)
        VALUES (?,?,?,?,?,?,?,?)
    """, (station_id, revision, action, json.dumps(profile, ensure_ascii=False),
          json.dumps(baseline, ensure_ascii=False) if baseline else None,
          actor.actor_type, actor.actor_id, recorded_at))
    return {"id": station_id, "revision": revision, "action": action}


def save_profile(cache: CacheManager, actor: Actor, profile: dict, *, station_id: str | None, revision: int) -> dict:
    """Preserve all previous snapshots on edits, reassignment, retirement and reactivation."""
    with closing(cache.get_db()) as db, db:
        db.execute("BEGIN IMMEDIATE")
        baseline = None
        bound_at = None
        action = "create"
        if station_id:
            old = _read_current(db, station_id, revision)
            previous = _profile(old)
            if previous == profile:
                return {"id": station_id, "revision": revision, "action": "unchanged"}
            if previous["archived"] and profile["archived"]:
                raise WorkstationConflict("已归档工位须恢复后才能编辑")
            if profile["archived"] and {**previous, "archived": True} != profile:
                raise ValueError("归档操作不能同时修改档案")
            action = "archive" if profile["archived"] else "restore" if previous["archived"] else "edit"
            if (action == "edit" and previous["deviceId"] == profile["deviceId"]
                    and all(previous[k].casefold() == profile[k].casefold() for k in ("customer", "project"))):
                baseline = old["baseline_revision"]
                bound_at = old["bound_at"]
        else:
            station_id = uuid4().hex
        revision += 1
        now = now_iso()
        if profile["deviceId"] and not profile["archived"] and not bound_at:
            bound_at = now
        try:
            db.execute("""
                INSERT INTO workstations
                    (id, customer, project, name, name_key, device_id, bound_at, notes, archived, revision, baseline_revision, updated_at)
                VALUES (?,?,?,?,?,?,?,?,?,?,?,?)
                ON CONFLICT(id) DO UPDATE SET
                    customer = excluded.customer, project = excluded.project, name = excluded.name,
                    name_key = excluded.name_key, device_id = excluded.device_id, bound_at = excluded.bound_at, notes = excluded.notes,
                    archived = excluded.archived, revision = excluded.revision,
                    baseline_revision = excluded.baseline_revision, updated_at = excluded.updated_at
            """, (station_id, profile["customer"], profile["project"], profile["name"], _name_key(profile),
                  profile["deviceId"], bound_at, profile["notes"], profile["archived"], revision, baseline, now))
        except sqlite3.IntegrityError as error:
            if "workstations.device_id" in str(error):
                raise WorkstationConflict("该设备号已绑定其他在用工位，请先核对原档案") from error
            if "workstations.name_key" in str(error):
                raise WorkstationConflict("客户、项目和工位名称组合已存在") from error
            raise
        return _record(db, station_id, revision, profile, actor, action, now)


def accept_baseline(cache: CacheManager, actor: Actor, station_id: str, revision: int, baseline: dict) -> dict:
    with closing(cache.get_db()) as db, db:
        db.execute("BEGIN IMMEDIATE")
        current = _read_current(db, station_id, revision)
        if current["archived"]:
            raise WorkstationConflict("无法为已归档工位登记验收")
        revision += 1
        now = now_iso()
        db.execute("""
            UPDATE workstations SET revision = ?, baseline_revision = ?, updated_at = ? WHERE id = ?
        """, (revision, revision, now, station_id))
        return _record(db, station_id, revision, _profile(current), actor, "accept", now, baseline)


# Use only the latest successful main-program check. Never substitute a downloaded,
# installed or recommended version, or a report from a similarly named machine.
_OBSERVATIONS = """
    LEFT JOIN update_request_log AS checkin ON checkin.id = (
        SELECT id FROM update_request_log
        WHERE device_id = w.device_id AND w.archived = 0
          AND likely(component_type = 'app') AND request_kind = 'check'
          AND TRIM(client_version) > '' AND (status BETWEEN 200 AND 299 OR status = 304)
        ORDER BY requested_at DESC, id DESC LIMIT 1
    )
"""
_CHECK_COLUMNS = """
    checkin.client_version AS reportedVersion, checkin.requested_at AS reportedAt,
    checkin.machine_name AS reportedMachine, w.bound_at AS boundAt, b.recorded_at AS baselineRecordedAt
"""
_BASELINES = """
    FROM workstations AS w
    LEFT JOIN workstation_revisions AS b
        ON b.workstation_id = w.id AND b.revision = w.baseline_revision
"""


def station_page(db: sqlite3.Connection, filters: dict, *, page: int, page_size: int,
                 component_id: str = "", impact: bool = False) -> dict:
    conditions = ["w.archived = :archived"]
    for key, predicate in (
        ("customer", "w.customer = :customer"),
        ("project", "w.project = :project"),
        ("query", "(INSTR(w.name_key, :query) OR INSTR(w.device_id, :query))"),
        ("deviceId", "w.device_id = :deviceId"),
        ("id", "w.id = :id"),
    ):
        if filters.get(key):
            conditions.append(predicate)
    where = " WHERE " + " AND ".join(conditions)
    params = {**filters, "limit": page_size, "offset": (page - 1) * page_size, "componentId": component_id}
    membership = """EXISTS (
        SELECT 1 FROM json_each(b.baseline_json, '$.components') AS component
        WHERE json_extract(component.value, '$.id') = :componentId COLLATE NOCASE
    )""" if component_id else "b.baseline_json IS NOT NULL"
    stats = db.execute(f"""
        SELECT COUNT(*) AS total, COUNT(b.baseline_json) AS accepted,
               COUNT(CASE WHEN {membership} THEN 1 END) AS registered
        {_BASELINES} {where}
    """, params).fetchone()
    if component_id:
        where += " AND " + membership
    extra = "b.baseline_json" if impact else """
        json_extract(b.baseline_json, '$.appVersion') AS baselineVersion,
        json_extract(b.baseline_json, '$.acceptedOn') AS acceptedOn,
        json_array_length(b.baseline_json, '$.components') AS componentCount
    """
    rows = db.execute(f"""
        SELECT w.id, w.customer, w.project, w.name, w.device_id AS deviceId, w.updated_at AS updatedAt,
               w.revision, {_CHECK_COLUMNS}, {extra}
        {_BASELINES} {_OBSERVATIONS} {where}
        ORDER BY w.updated_at DESC, w.id
        LIMIT :limit OFFSET :offset
    """, params)
    items = [dict(row) for row in rows]
    for item in items:
        item["reportedPeriod"] = observation_period(item["reportedAt"], item["boundAt"], item["baselineRecordedAt"])
    result = {
        "items": items,
        "page": page, "pageSize": page_size, "total": stats["registered"] if component_id else stats["total"],
        "scopeTotal": stats["total"], "accepted": stats["accepted"], "registered": stats["registered"],
    }
    return result


def station_groups(db: sqlite3.Connection, *, archived: bool = False) -> dict:
    groups = db.execute("""
        SELECT customer, project, COUNT(*) AS count FROM workstations
        WHERE archived = ? GROUP BY customer, project ORDER BY customer, project LIMIT 301
    """, (archived,)).fetchall()
    return {"groups": [dict(row) for row in groups[:300]], "moreGroups": len(groups) > 300}


def list_stations(cache: CacheManager, filters: dict, *, page: int, page_size: int) -> dict:
    with closing(cache.get_read_db()) as db:
        db.execute("BEGIN")
        result = station_page(db, filters, page=page, page_size=page_size)
        result.update(station_groups(db, archived=filters["archived"]))
        return result


def _last_installs(db, device_id):
    return [dict(item) for item in db.execute("""
        WITH events AS (
            SELECT json_extract(c.value, '$.componentType') AS kind,
                   json_extract(c.value, '$.componentId') AS componentId,
                   json_extract(c.value, '$.toVersion') AS version,
                   h.completed_at AS completedAt, h.received_at AS receivedAt, h.operation_id
            FROM update_install_history AS h, json_each(h.components_json) AS c
            WHERE h.device_id = ?
        ), ranked AS (
            SELECT *, ROW_NUMBER() OVER (
                PARTITION BY kind, componentId COLLATE NOCASE ORDER BY completedAt DESC, operation_id DESC
            ) AS position
            FROM events
        )
        SELECT kind, componentId, version, completedAt, receivedAt FROM ranked WHERE position = 1
        ORDER BY kind, completedAt DESC, componentId LIMIT 66
    """, (device_id,))]


def station_detail(cache: CacheManager, station_id: str, *, page: int, page_size: int) -> dict:
    with closing(cache.get_read_db()) as db:
        db.execute("BEGIN")
        station = _read_current(db, station_id)
        latest = db.execute(f"""
            SELECT b.baseline_json, b.actor_id, {_CHECK_COLUMNS}
            {_BASELINES} {_OBSERVATIONS} WHERE w.id = ?
        """, (station_id,)).fetchone()
        baseline = None
        if latest["baseline_json"] is not None:
            baseline = {
                **json.loads(latest["baseline_json"]), "revision": station["baseline_revision"],
                "recordedAt": latest["baselineRecordedAt"], "actor": latest["actor_id"],
            }
        history = db.execute("""
            SELECT revision, action, actor_id, recorded_at, profile_json, baseline_json
            FROM workstation_revisions WHERE workstation_id = ?
            ORDER BY revision DESC LIMIT ? OFFSET ?
        """, (station_id, page_size, (page - 1) * page_size))
        revisions = [
            {
                "revision": row["revision"], "action": row["action"], "actor": row["actor_id"],
                "recordedAt": row["recorded_at"], "profile": json.loads(row["profile_json"]),
                "baseline": json.loads(row["baseline_json"]) if row["baseline_json"] else None,
            } for row in history
        ]
        installs = _last_installs(db, station["device_id"]) if station["device_id"] and not station["archived"] else []
        bound, accepted = latest["boundAt"], latest["baselineRecordedAt"]
        for event in installs:
            event["period"] = observation_period(event["completedAt"], bound, accepted, received_at=event["receivedAt"])
        return {
            **_profile(station), "id": station["id"], "revision": station["revision"], "updatedAt": station["updated_at"],
            "boundAt": bound, "baselineRecordedAt": accepted,
            "reportedPeriod": observation_period(latest["reportedAt"], bound, accepted),
            "baseline": baseline, "reportedVersion": latest["reportedVersion"], "reportedAt": latest["reportedAt"],
            "reportedMachine": latest["reportedMachine"], "installs": installs[:65], "moreInstalls": len(installs) > 65,
            "history": revisions, "page": page, "pageSize": page_size,
        }
