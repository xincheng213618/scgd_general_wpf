from __future__ import annotations

import hashlib
import os
import sqlite3
import threading
from contextlib import closing
from pathlib import Path
from typing import TYPE_CHECKING

if TYPE_CHECKING:
    from db_cache import CacheManager

_lock = threading.RLock()
_latest_cache: dict[str, str] = {}
_PLUGIN_LOOKUP_BATCH_SIZE = 500


def _key(storage: Path) -> str:
    return os.path.normcase(os.path.abspath(os.fspath(storage)))


def _read_latest_version(storage: Path) -> str:
    try:
        return (storage / "LATEST_RELEASE").read_text(encoding="utf-8").strip()
    except (OSError, UnicodeDecodeError):
        return ""


def warm_latest_version_cache(storage: Path) -> str:
    version = _read_latest_version(storage)
    with _lock:
        _latest_cache[_key(storage)] = version
    return version


def set_latest_version_cache(storage: Path, version: str) -> str:
    clean = (version or "").strip()
    with _lock:
        _latest_cache[_key(storage)] = clean
    return clean


def refresh_latest_version_cache(storage: Path) -> str:
    return warm_latest_version_cache(storage)


def get_latest_version_cached(storage: Path) -> str:
    cache_key = _key(storage)
    with _lock:
        if cache_key in _latest_cache:
            return _latest_cache[cache_key]
    return warm_latest_version_cache(storage)


def latest_version_etag(storage: Path, version: str) -> str:
    raw = f"{_key(storage)}:{version}".encode("utf-8")
    return hashlib.sha1(raw).hexdigest()


def read_plugin_latest_versions(
    storage: Path,
    plugin_ids: list[str],
    cache: CacheManager,
) -> dict[str, str]:
    """Read requested plugin versions from a completed catalog in one SQLite snapshot."""
    if not plugin_ids:
        return {}

    from services.plugin_index import PluginCatalogUnavailable, _has_plugin_catalog_snapshot

    versions: dict[str, str] = {}
    try:
        with closing(cache.get_read_db()) as db:
            db.execute("BEGIN")
            if not _has_plugin_catalog_snapshot(db, storage):
                raise PluginCatalogUnavailable("Plugin catalog is being initialized")

            # Keep the endpoint compatible with large batches on SQLite builds with low variable limits.
            for start in range(0, len(plugin_ids), _PLUGIN_LOOKUP_BATCH_SIZE):
                batch = plugin_ids[start:start + _PLUGIN_LOOKUP_BATCH_SIZE]
                placeholders = ",".join("?" for _ in batch)
                rows = db.execute(
                    f"""SELECT plugin_id, latest_version FROM plugin_index
                        WHERE is_deleted = 0 AND plugin_id IN ({placeholders})""",
                    batch,
                )
                for row in rows:
                    version = (row["latest_version"] or "").strip()
                    if version:
                        versions[row["plugin_id"]] = version
    except (OSError, sqlite3.Error) as exc:
        raise PluginCatalogUnavailable("Plugin catalog is temporarily unavailable") from exc
    return versions
