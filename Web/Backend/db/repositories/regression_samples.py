"""Queries and atomic writes for the regression register, independent of sample file storage."""
from __future__ import annotations

import json
import sqlite3
from contextlib import closing
from uuid import uuid4

from db_cache import CacheManager, now_iso
from services.regression_samples import OUTCOMES, SampleQuery
from services.request_context import RequestContext


class SampleConflict(Exception):
    """The operator acted on an old revision, or the sample is already registered."""


_COLUMNS = """
    s.id, s.feedback_id AS feedbackId, s.algorithm, s.sample_ref AS sampleRef, s.expected,
    s.fixed_version AS fixedVersion, s.archived, s.revision, s.definition_revision AS definitionRevision,
    s.updated_at AS updatedAt
"""


def _sample(row: sqlite3.Row) -> dict:
    result = dict(row)
    result["archived"] = bool(result["archived"])
    return result


def search_samples(cache: CacheManager, query: SampleQuery) -> dict:
    clauses = ["s.archived = :archived"]
    if query.feedback_id:
        clauses.append("s.feedback_id = :feedback")
    if query.algorithm:
        clauses.append("s.algorithm = :algorithm")
    if query.text:
        clauses.append("(" + " OR ".join(
            f"instr(lower(s.{column}), lower(:text)) > 0"
            for column in ("sample_ref", "feedback_id", "algorithm", "fixed_version", "expected")
        ) + ")")
    version = "AND e.tested_version = :target" if query.target else ""
    # A previous definition or a different tested version must never satisfy a rerun.
    source = f"""
        FROM regression_samples s
        LEFT JOIN regression_events r ON r.sample_id=s.id AND r.revision=(
            SELECT e.revision FROM regression_events e
            WHERE e.sample_id=s.id AND e.definition_revision=s.definition_revision
              AND e.action='result' {version}
            ORDER BY e.revision DESC LIMIT 1
        )
        WHERE {" AND ".join(clauses)}
    """
    params = {"archived": query.archived, "feedback": query.feedback_id, "algorithm": query.algorithm,
              "target": query.target, "text": query.text, "outcome": query.outcome,
              "limit": query.limit, "offset": query.offset}
    with closing(cache.get_read_db()) as db:
        db.execute("BEGIN")
        counts = dict.fromkeys(("pending", *OUTCOMES), 0)
        for outcome, count in db.execute(f"SELECT r.outcome, count(*) {source} GROUP BY r.outcome", params):
            counts[outcome or "pending"] = count
        if query.outcome:
            source += " AND COALESCE(r.outcome, 'pending') = :outcome"
        rows = db.execute(f"""
            SELECT {_COLUMNS}, COALESCE(r.outcome, 'pending') AS outcome,
                   r.tested_version AS testedVersion, r.recorded_at AS testedAt, r.observed, r.actor_id AS testedBy
            {source} ORDER BY s.updated_at DESC, s.id LIMIT :limit OFFSET :offset
        """, params)
        items = [_sample(row) for row in rows]
        choices = db.execute("""
            SELECT DISTINCT algorithm FROM regression_samples WHERE archived=:archived
              AND (:feedback='' OR feedback_id=:feedback) ORDER BY algorithm LIMIT 101
        """, params).fetchall()
        return {"items": items, "counts": counts,
                "total": counts[query.outcome] if query.outcome else sum(counts.values()),
                "algorithms": [row[0] for row in choices[:100]], "moreAlgorithms": len(choices) > 100}


def sample_history(cache: CacheManager, sample_id: str, limit: int, offset: int) -> dict:
    with closing(cache.get_read_db()) as db:
        db.execute("BEGIN")
        row = db.execute(f"SELECT {_COLUMNS} FROM regression_samples s WHERE s.id=?", (sample_id,)).fetchone()
        if not row:
            raise LookupError("未找到样本。")
        events = db.execute("""
            SELECT e.revision, e.definition_revision AS definitionRevision, e.action,
                   e.actor_id AS actor, e.recorded_at AS recordedAt, e.tested_version AS testedVersion,
                   e.outcome, e.observed, d.definition_json AS definition
            FROM regression_events e JOIN regression_events d
              ON d.sample_id=e.sample_id AND d.revision=e.definition_revision
            WHERE e.sample_id=? ORDER BY e.revision DESC LIMIT ? OFFSET ?
        """, (sample_id, limit, offset))
        items = [{**dict(event), "definition": json.loads(event["definition"])} for event in events]
        return {"sample": _sample(row), "items": items, "total": row["revision"]}


def save_sample(cache: CacheManager, context: RequestContext, change: dict, *, sample_id: str | None = None) -> dict:
    actor = context.actor
    with closing(cache.get_db()) as db, db:
        db.execute("BEGIN IMMEDIATE")
        stamp = now_iso()
        definition_json = None
        if sample_id is None:
            sample_id = uuid4().hex
            revision = definition = 1
            action = "create"
        else:
            previous = db.execute(f"SELECT {_COLUMNS} FROM regression_samples s WHERE id=?", (sample_id,)).fetchone()
            if previous is None:
                raise LookupError("未找到样本。")
            if previous["revision"] != change["revision"]:
                raise SampleConflict("此样本已有新记录，请查看最新内容后再操作。")
            revision, definition = previous["revision"] + 1, previous["definitionRevision"]
            if "archived" in change:
                action = "archive" if change["archived"] else "restore"
            elif previous["archived"]:
                raise SampleConflict("请先恢复已归档的样本。")
            elif "outcome" in change:
                action = "result"
            else:
                action, definition = "edit", revision
            if action != "result" and all(previous[k] == v for k, v in change.items()):
                return {"id": sample_id, "revision": revision - 1, "changed": False}

        if action in ("create", "edit"):
            # BEGIN IMMEDIATE holds the writer lock until both the sample and
            # event are saved. Only a duplicate identity is a user conflict.
            feedback_id = change["feedbackId"] if action == "create" else previous["feedbackId"]
            if db.execute("""
                SELECT 1 FROM regression_samples
                WHERE feedback_id=? AND algorithm=? AND sample_ref=? AND id<>?
            """, (feedback_id, change["algorithm"], change["sampleRef"], sample_id)).fetchone():
                raise SampleConflict("此反馈已登记过相同算法和编号的样本，请同时检查归档记录。")
            definition_json = json.dumps(
                {field: change[field] for field in ("algorithm", "sampleRef", "expected", "fixedVersion")},
                ensure_ascii=False,
            )
        values = {**change, "id": sample_id, "revision": revision, "definition": definition, "updated": stamp}
        if action == "create":
            db.execute("""
                INSERT INTO regression_samples
                    (id,feedback_id,algorithm,sample_ref,expected,fixed_version,revision,definition_revision,updated_at)
                VALUES (:id,:feedbackId,:algorithm,:sampleRef,:expected,:fixedVersion,:revision,:definition,:updated)
            """, values)
        else:
            fields = ["revision=:revision", "definition_revision=:definition", "updated_at=:updated"]
            if action == "edit":
                fields.extend(["algorithm=:algorithm", "sample_ref=:sampleRef", "expected=:expected",
                               "fixed_version=:fixedVersion"])
            elif "archived" in change:
                fields.append("archived=:archived")
            db.execute(f"UPDATE regression_samples SET {', '.join(fields)} WHERE id=:id", values)

        db.execute("""
            INSERT INTO regression_events (sample_id, revision, definition_revision, action, definition_json,
                tested_version, outcome, observed, actor_type, actor_id, recorded_at) VALUES (?,?,?,?,?,?,?,?,?,?,?)
        """, (sample_id, revision, definition, action, definition_json, change.get("testedVersion"),
              change.get("outcome"), change.get("observed"), actor.actor_type, actor.actor_id, stamp))
        db.execute("""
            INSERT INTO audit_log (actor_type,actor_id,action,target_type,target_id,ip,user_agent,detail,created_at)
            VALUES (?,?,?,'regression_sample',?,?,?,?,?)
        """, (actor.actor_type, actor.actor_id, f"regression_{action}", sample_id, context.remote_addr or "",
              context.user_agent, f"revision={revision}", stamp))
        return {"id": sample_id, "revision": revision, "changed": True}
