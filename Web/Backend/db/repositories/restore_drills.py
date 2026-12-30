"""Short, path-free recovery reports. No rows from the restored database are exposed."""
from __future__ import annotations

import json
from contextlib import closing

from db_cache import CacheManager
from services.request_context import RequestContext


def recent_drills(cache: CacheManager, limit: int = 20) -> list[dict]:
    with closing(cache.get_read_db()) as db:
        rows = db.execute("""
            SELECT id, backup_name, file_stamp, checked_at, actor_id, duration_ms,
                   source_version, target_version, status, checks_json
            FROM db_restore_drills ORDER BY id DESC LIMIT ?
        """, (limit,))
        results = []
        for row in rows:
            result = dict(row)
            result["checks"] = json.loads(result.pop("checks_json"))
            results.append(result)
        return results


def record_drill(cache: CacheManager, context: RequestContext, report: dict) -> dict:
    actor = context.actor
    with closing(cache.get_db()) as db, db:
        cursor = db.execute("""
            INSERT INTO db_restore_drills
                (backup_name, file_stamp, checked_at, actor_type, actor_id, duration_ms,
                 source_version, target_version, status, checks_json)
            VALUES (:backup_name, :file_stamp, :checked_at, :actor_type, :actor_id, :duration_ms,
                    :source_version, :target_version, :status, :checks_json)
        """, {**report, "actor_type": actor.actor_type, "actor_id": actor.actor_id,
              "checks_json": json.dumps(report["checks"], ensure_ascii=False)})
        db.execute("""
            INSERT INTO audit_log (actor_type,actor_id,action,target_type,target_id,ip,user_agent,detail,created_at)
            VALUES (?,?,'db_restore_drill','database',?,?,?,?,?)
        """, (actor.actor_type, actor.actor_id, report["backup_name"], context.remote_addr or "", context.user_agent,
              f"status={report['status']}; duration_ms={report['duration_ms']}", report["checked_at"]))
        return {**report, "id": cursor.lastrowid, "actor_id": actor.actor_id}
