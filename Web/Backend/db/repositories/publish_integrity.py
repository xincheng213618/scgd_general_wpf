"""Read only the indexed fields needed by the publish completeness report."""

from __future__ import annotations

import sqlite3
from contextlib import closing
from typing import Any

from db_cache import CacheManager


def get_current_releases(cache: CacheManager) -> list[dict[str, Any]] | None:
    with closing(cache.get_read_db()) as db:
        db.execute("BEGIN")
        rows = db.execute(
            """SELECT * FROM release_index
               WHERE is_deleted = 0 AND source = 'current'
               ORDER BY version DESC, modified DESC"""
        ).fetchall()
        if not rows and not db.execute("SELECT 1 FROM release_index WHERE is_deleted = 0 LIMIT 1").fetchone():
            return None
        return [dict(row) for row in rows]


def get_update_counts(cache: CacheManager, latest_version: str) -> tuple[int, int] | None:
    with closing(cache.get_read_db()) as db:
        total, matching = db.execute(
            """SELECT COUNT(*), COUNT(CASE WHEN version = ? THEN 1 END)
               FROM update_index WHERE is_deleted = 0""",
            (latest_version,),
        ).fetchone()
        return (total, matching) if total else None


def get_plugin_completeness(cache: CacheManager) -> list[sqlite3.Row]:
    with closing(cache.get_read_db()) as db:
        # Check one document at a time and keep the same Unicode whitespace
        # handling as the filesystem fallback.
        db.create_function("has_document", 1, lambda value: bool(str(value or "").strip()), deterministic=True)
        return db.execute(
            """SELECT plugin_id, name, latest_version, current_package_count,
                      has_document(readme) AS has_readme,
                      has_document(changelog) AS has_changelog
               FROM plugin_index WHERE is_deleted = 0 ORDER BY plugin_id"""
        ).fetchall()
