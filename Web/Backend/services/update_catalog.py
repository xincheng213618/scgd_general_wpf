"""The committed public Update catalog and verification of its registered files."""

from __future__ import annotations

import logging
import os
import sqlite3
import stat
from contextlib import closing
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from db_cache import CacheManager, now_iso, now_ts
from services.app_publication import read_published_app_version
from update_retention import determine_retained_update_filenames, parse_published_update_version, parse_update_filename


VERIFY_INTERVAL_SECONDS = 86400
CATALOG_SIGNATURE_PREFIX = "update-catalog-v1:"
_logger = logging.getLogger(__name__)


def is_direct_update_catalog_path(relative_path: str) -> bool:
    if not isinstance(relative_path, str):
        return False
    directory, separator, name = relative_path.partition("/")
    expected = directory.casefold() == "update" if os.name == "nt" else directory == "Update"
    return bool(
        separator and expected and name and not name.startswith(".")
        and not name.endswith((".", " ")) and not any(character in name for character in "/\\:\0")
    )


def _storage_key(storage: Path) -> str:
    return os.path.normcase(os.path.abspath(storage))


def _catalog_state(db: sqlite3.Connection, storage: Path) -> sqlite3.Row | None:
    return db.execute(
        """SELECT catalog.checked_at FROM update_catalog_state AS catalog
           JOIN index_state AS state ON state.scope = 'updates'
           WHERE catalog.id = 1 AND catalog.storage_key = ? AND state.signature LIKE ?""",
        (_storage_key(storage), CATALOG_SIGNATURE_PREFIX + "%"),
    ).fetchone()


def has_update_catalog(cache: CacheManager, storage: Path) -> bool:
    with closing(cache.get_read_db()) as db:
        return _catalog_state(db, storage) is not None


def _known_directory(storage: Path) -> Path:
    if not stat.S_ISDIR(storage.stat().st_mode):
        raise NotADirectoryError(storage)
    directory = storage / "Update"
    metadata = directory.lstat()
    if not stat.S_ISDIR(metadata.st_mode) or _is_reparse_point(metadata):
        raise OSError(f"Update directory is unavailable or an alias: {directory}")
    return directory


def _is_reparse_point(metadata: os.stat_result) -> bool:
    return bool(getattr(metadata, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT)


def _inspect_file(path: Path) -> dict[str, Any] | None:
    metadata = path.lstat()
    if not stat.S_ISREG(metadata.st_mode) or _is_reparse_point(metadata):
        return None
    return {
        "filename": path.name,
        "relative_path": f"Update/{path.name}",
        "size": metadata.st_size,
        "modified": datetime.fromtimestamp(metadata.st_mtime, tz=timezone.utc).isoformat(),
        "file_signature": f"{metadata.st_size}:{metadata.st_mtime_ns}",
    }


def _inspect_registered_file(storage: Path, path: Path) -> dict[str, Any] | None:
    for _ in range(2):
        try:
            return _inspect_file(path)
        except FileNotFoundError:
            # An unavailable share can report a missing leaf. Confirm both parents before trusting it.
            _known_directory(storage)
    return None


def scan_update_catalog(storage: Path) -> tuple[list[dict[str, Any]], list[dict[str, Any]]]:
    """Discover top-level files for the initial import or an explicit rebuild."""
    packages: list[dict[str, Any]] = []
    other: list[dict[str, Any]] = []
    try:
        directory = _known_directory(storage)
    except FileNotFoundError:
        if not stat.S_ISDIR(storage.stat().st_mode):
            raise NotADirectoryError(storage)
        return packages, other
    for entry in directory.iterdir():
        if not is_direct_update_catalog_path(f"Update/{entry.name}"):
            continue
        item = _inspect_file(entry)
        if item is None:
            continue
        parsed = parse_update_filename(entry.name)
        if parsed:
            packages.append({**item, **parsed})
        else:
            other.append(item)
    return packages, other


def _upsert_update_file(db: sqlite3.Connection, item: dict[str, Any], indexed_at: str) -> None:
    if "version" not in item:
        db.execute(
            """INSERT INTO update_other_file_index
               (relative_path, filename, size, modified, file_signature, is_deleted)
               VALUES (:relative_path, :filename, :size, :modified, :file_signature, 0)
               ON CONFLICT(relative_path) DO UPDATE SET size = excluded.size, modified = excluded.modified,
                   file_signature = excluded.file_signature, is_deleted = 0""",
            item,
        )
        return
    db.execute(
        """INSERT INTO update_index
           (filename, version, branch, fix, size, modified, relative_path, file_signature, indexed_at, is_deleted)
           VALUES (:filename, :version, :branch, :fix, :size, :modified, :relative_path, :file_signature, :indexed_at, 0)
           ON CONFLICT(filename) DO UPDATE SET version = excluded.version, branch = excluded.branch,
               fix = excluded.fix, size = excluded.size, modified = excluded.modified,
               relative_path = excluded.relative_path, file_signature = excluded.file_signature,
               indexed_at = excluded.indexed_at, is_deleted = 0""",
        {**item, "indexed_at": indexed_at},
    )


def replace_update_catalog(
    cache: CacheManager, storage: Path, packages: list[dict[str, Any]], other: list[dict[str, Any]], indexed_at: str,
) -> None:
    with closing(cache.get_db()) as db, db:
        db.execute("DELETE FROM update_index")
        db.execute("DELETE FROM update_other_file_index")
        for item in (*packages, *other):
            _upsert_update_file(db, item, indexed_at)
        db.execute(
            """INSERT INTO update_catalog_state (id, storage_key, checked_at) VALUES (1, ?, ?)
               ON CONFLICT(id) DO UPDATE SET storage_key = excluded.storage_key, checked_at = excluded.checked_at""",
            (_storage_key(storage), now_ts()),
        )


def _active_packages(db: sqlite3.Connection) -> list[dict[str, Any]]:
    from services.artifact_index import _update_sort_key

    return sorted(
        (dict(row) for row in db.execute("SELECT * FROM update_index WHERE is_deleted = 0")),
        key=_update_sort_key, reverse=True,
    )


def read_update_catalog(
    cache: CacheManager, storage: Path,
) -> tuple[list[dict[str, Any]], list[dict[str, Any]], str | None] | None:
    """Read one coherent SQLite snapshot with no storage probes or repair."""
    try:
        with closing(cache.get_read_db()) as db:
            db.execute("BEGIN")
            if _catalog_state(db, storage) is None:
                return None
            canonical = _active_packages(db)
            other = [dict(row) for row in db.execute(
                "SELECT filename, relative_path, size, modified FROM update_other_file_index WHERE is_deleted = 0"
            )]
            other.sort(key=lambda item: item["filename"].lower())
            other.sort(key=lambda item: item["modified"], reverse=True)
            return canonical, other, read_published_app_version(db, storage)
    except sqlite3.Error:
        _logger.warning("Unable to read incremental update catalog", exc_info=True)
        return None


def publish_update_catalog_file(cache: CacheManager, storage: Path, relative_path: str, expected_size: int) -> None:
    """Register one authoritative PUT and apply retention to known packages only."""
    from services.artifact_index import _REFRESH_LOCKS

    if not is_direct_update_catalog_path(relative_path):
        raise ValueError("Expected a direct Update file")
    lock = _REFRESH_LOCKS["updates"]
    if not lock.acquire(timeout=5):
        raise OSError("Incremental update catalog is busy")
    try:
        _require_update_catalog(cache, storage)
        directory = _known_directory(storage)
        target = directory / relative_path.partition("/")[2]
        item = _inspect_file(target)
        if item is None or item["size"] != expected_size:
            raise ValueError("The uploaded Update file changed before registration")
        if os.name == "nt":
            # Store the actual on-disk spelling so case-only retries address the same row.
            physical_name = target.resolve(strict=True).name
            item.update(filename=physical_name, relative_path=f"Update/{physical_name}")
        parsed = parse_update_filename(item["filename"])
        with closing(cache.get_db()) as db, db:
            _upsert_update_file(db, {**item, **(parsed or {})}, now_iso())
        if parsed:
            _prune_registered_packages(cache, directory, storage)
        _record_ready_state(cache)
    finally:
        lock.release()


def _require_update_catalog(cache: CacheManager, storage: Path) -> None:
    from services.artifact_index import _refresh_update_index_unlocked

    if not has_update_catalog(cache, storage):
        imported = _refresh_update_index_unlocked(cache, storage)
        if imported["errors"]:
            raise OSError("Unable to initialize the incremental update catalog")


def _record_ready_state(cache: CacheManager) -> None:
    with closing(cache.get_read_db()) as db:
        active_count = db.execute("SELECT COUNT(*) FROM update_index WHERE is_deleted = 0").fetchone()[0]
    cache.index_states.update("updates", status="ready", item_count=active_count, error="")


def prune_registered_updates(cache: CacheManager, storage: Path) -> dict[str, Any]:
    """Run explicit maintenance with the same registered retention rules as publication."""
    from services.artifact_index import _REFRESH_LOCKS

    with _REFRESH_LOCKS["updates"]:
        _require_update_catalog(cache, storage)
        with closing(cache.get_read_db()) as db:
            if not db.execute("SELECT 1 FROM update_index WHERE is_deleted = 0 LIMIT 1").fetchone():
                return {"retained": [], "deleted": []}
        result = _prune_registered_packages(cache, _known_directory(storage), storage)
        _record_ready_state(cache)
        return result


def _prune_registered_packages(cache: CacheManager, directory: Path, storage: Path) -> dict[str, Any]:
    with closing(cache.get_read_db()) as db:
        db.execute("BEGIN")
        packages = _active_packages(db)
        published = parse_published_update_version(read_published_app_version(db, storage))
    retained = determine_retained_update_filenames(packages, published_version=published)
    removed = []
    deleted = []
    for item in packages:
        if item["filename"] in retained or not is_direct_update_catalog_path(item["relative_path"]):
            continue
        filename = item["relative_path"].partition("/")[2]
        target = directory / filename
        try:
            current = _inspect_file(target)
            # Report a changed file through verification; never delete unregistered bytes.
            if current is None or current["file_signature"] != item["file_signature"]:
                continue
            target.unlink()
            deleted.append(item["filename"])
        except FileNotFoundError:
            pass
        except OSError:
            continue
        removed.append((item["filename"],))
    if removed:
        with closing(cache.get_db()) as db, db:
            db.executemany("DELETE FROM update_index WHERE filename = ?", removed)
    return {"retained": [item for item in packages if item["filename"] in retained], "deleted": deleted}


def verify_update_catalog(cache: CacheManager, storage: Path, *, minimum_interval: int = 0) -> int | None:
    """Check registered paths, keeping the last good snapshot if storage is inaccessible."""
    from services.artifact_index import _REFRESH_LOCKS

    with _REFRESH_LOCKS["updates"]:
        with closing(cache.get_db()) as db, db:
            state = _catalog_state(db, storage)
            if state is None or now_ts() - state["checked_at"] < minimum_interval:
                return None
            registered = {
                table: db.execute(f"SELECT relative_path, file_signature, is_deleted FROM {table}").fetchall()
                for table in ("update_index", "update_other_file_index")
            }
            db.execute("UPDATE update_catalog_state SET checked_at = ? WHERE id = 1", (now_ts(),))
        if not any(registered.values()):
            _record_ready_state(cache)
            return 0

        directory = _known_directory(storage)
        changes = []
        for table, items in registered.items():
            for item in items:
                relative_path = item["relative_path"]
                available = False
                if is_direct_update_catalog_path(relative_path):
                    current = _inspect_registered_file(storage, directory / relative_path.partition("/")[2])
                    available = current is not None and current["file_signature"] == item["file_signature"]
                if int(not available) != item["is_deleted"]:
                    changes.append((table, relative_path, int(not available)))

        if changes:
            _known_directory(storage)
            with closing(cache.get_db()) as db, db:
                for table, relative_path, deleted in changes:
                    db.execute(f"UPDATE {table} SET is_deleted = ? WHERE relative_path = ?", (deleted, relative_path))
        _record_ready_state(cache)
        return len(changes)
