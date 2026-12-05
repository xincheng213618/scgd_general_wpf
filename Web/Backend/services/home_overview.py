"""Persist the public root-directory summary consumed by legacy Home clients."""

from __future__ import annotations

import json
import os
import sqlite3
import stat
import threading
from contextlib import closing
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from db_cache import CacheManager, now_ts
from services.public_storage import is_public_storage_path


VERIFY_INTERVAL_SECONDS = 86400
_refresh_lock = threading.Lock()


def _storage_key(storage: Path) -> str:
    return os.path.normcase(os.path.abspath(storage))


def _collect_overview(storage: Path) -> list[dict[str, Any]]:
    items = []
    with os.scandir(storage) as entries:
        public_entries = sorted(
            (entry for entry in entries if not entry.name.startswith(".") and is_public_storage_path(entry.name)),
            key=lambda entry: Path(entry.name),
        )
    for entry in public_entries:
        path = Path(entry.path)
        metadata = path.lstat()
        if getattr(metadata, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            continue
        modified = datetime.fromtimestamp(metadata.st_mtime, tz=timezone.utc).isoformat()
        if stat.S_ISDIR(metadata.st_mode):
            with os.scandir(path) as children:
                file_count = sum(1 for child in children if child.is_file(follow_symlinks=False))
            items.append({
                "name": entry.name, "type": "dir", "file_count": file_count,
                "file_count_estimated": True, "modified": modified,
            })
        elif stat.S_ISREG(metadata.st_mode):
            items.append({
                "name": entry.name, "type": "file", "size": metadata.st_size, "modified": modified,
            })
    return items


def has_home_overview(cache: CacheManager, storage: Path) -> bool:
    try:
        with closing(cache.get_read_db()) as db:
            return db.execute(
                "SELECT 1 FROM home_overview_snapshot WHERE storage_key = ?", (_storage_key(storage),),
            ).fetchone() is not None
    except sqlite3.Error:
        return False


def read_home_overview(cache: CacheManager, storage: Path) -> tuple[list[dict[str, Any]], dict[str, Any]]:
    """Return the most recent committed snapshot without visiting storage."""
    with closing(cache.get_read_db()) as db:
        row = db.execute(
            "SELECT items_json, checked_at FROM home_overview_snapshot WHERE storage_key = ?", (_storage_key(storage),),
        ).fetchone()
    checked = datetime.fromtimestamp(row["checked_at"], tz=timezone.utc) if row else None
    return (json.loads(row["items_json"]) if row else []), {
        "cache_hit": row is not None,
        "updated_at": checked.isoformat() if checked else None,
        "updated_at_display": checked.strftime("%Y-%m-%d %H:%M:%S") if checked else "",
        "ttl_seconds": VERIFY_INTERVAL_SECONDS,
    }


def refresh_home_overview(cache: CacheManager, storage: Path, *, minimum_interval: int = 0) -> bool:
    key = _storage_key(storage)
    with _refresh_lock:
        with closing(cache.get_read_db()) as db:
            prior = db.execute(
                "SELECT checked_at FROM home_overview_snapshot WHERE storage_key = ?", (key,),
            ).fetchone()
        if prior is not None and minimum_interval and now_ts() - prior["checked_at"] < minimum_interval:
            return False
        items_json = json.dumps(_collect_overview(storage), ensure_ascii=False, separators=(",", ":"))
        with closing(cache.get_db()) as db, db:
            db.execute(
                """INSERT INTO home_overview_snapshot (storage_key, items_json, checked_at)
                   VALUES (?, ?, ?) ON CONFLICT(storage_key) DO UPDATE SET
                       items_json = excluded.items_json, checked_at = excluded.checked_at""",
                (key, items_json, now_ts()),
            )
        return True
