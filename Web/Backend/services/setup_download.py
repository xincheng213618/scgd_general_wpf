"""Discover and index the independently published Windows download assistant."""

import os
import sqlite3
import stat
import threading
from contextlib import closing
from pathlib import Path

from db_cache import CacheManager


SETUP_RELATIVE_PATH = "Tool/ColorVisionSetup/ColorVisionSetup.exe"
download_assistant_publication_lock = threading.RLock()


class DownloadAssistantInvalid(ValueError):
    pass


def _probe_download_assistant(storage: Path) -> tuple[int, int] | None:
    root = storage.resolve(strict=True)
    target = root / SETUP_RELATIVE_PATH
    try:
        if target.resolve(strict=True) != target:
            return None
        metadata = target.lstat()
    except (FileNotFoundError, NotADirectoryError):
        # A missing leaf can be recorded only if storage is still reachable.
        if not stat.S_ISDIR(root.stat().st_mode):
            raise NotADirectoryError(root)
        return None
    if not stat.S_ISREG(metadata.st_mode) or metadata.st_size <= 0 or metadata.st_nlink > 1:
        return None
    return metadata.st_size, metadata.st_mtime_ns


def _storage_key(storage: Path) -> str:
    return os.path.normcase(os.path.abspath(storage))


def _read_snapshot(db: sqlite3.Connection, storage: Path) -> sqlite3.Row | None:
    return db.execute(
        "SELECT size, modified_ns, available FROM setup_download_snapshot WHERE storage_key = ?",
        (_storage_key(storage),),
    ).fetchone()


def get_indexed_download_assistant(db: sqlite3.Connection, storage: Path) -> dict | None:
    snapshot = _read_snapshot(db, storage)
    if snapshot is None or not snapshot["available"]:
        return None
    return {"relative_path": SETUP_RELATIVE_PATH, "size": snapshot["size"]}


def _write_snapshot(cache: CacheManager, storage: Path, size: int, modified_ns: int, available: bool) -> None:
    with closing(cache.get_db()) as db, db:
        db.execute(
            """INSERT INTO setup_download_snapshot (storage_key, size, modified_ns, available)
               VALUES (?, ?, ?, ?)
               ON CONFLICT(storage_key) DO UPDATE SET
                   size = excluded.size, modified_ns = excluded.modified_ns, available = excluded.available""",
            (_storage_key(storage), size, modified_ns, int(available)),
        )


def verify_download_assistant(cache: CacheManager, storage: Path) -> bool:
    """Import the legacy assistant once, then verify only the known publication."""
    with download_assistant_publication_lock:
        with closing(cache.get_read_db()) as db:
            snapshot = _read_snapshot(db, storage)
        if snapshot is not None and not snapshot["size"]:
            return False

        fingerprint = _probe_download_assistant(storage)
        if snapshot is None:
            size, modified_ns = fingerprint or (0, 0)
            _write_snapshot(cache, storage, size, modified_ns, fingerprint is not None)
            return fingerprint is not None

        size, modified_ns = snapshot["size"], snapshot["modified_ns"]
        available = fingerprint == (size, modified_ns)
        if available != bool(snapshot["available"]):
            _write_snapshot(cache, storage, size, modified_ns, available)
        return available


def record_download_assistant(cache: CacheManager, storage: Path, expected_size: int) -> None:
    """Commit the exact assistant written by the authorized upload."""
    with download_assistant_publication_lock:
        fingerprint = _probe_download_assistant(storage)
        if fingerprint is None or fingerprint[0] != expected_size:
            raise DownloadAssistantInvalid("Download assistant is missing, empty, or invalid")
        _write_snapshot(cache, storage, *fingerprint, available=True)


def get_download_assistant(storage: Path) -> dict | None:
    root = storage.resolve()
    target = root / SETUP_RELATIVE_PATH
    try:
        # Never advertise an alias to private storage or a file outside storage.
        if target.resolve() != target or not target.is_file():
            return None
        size = target.stat().st_size
        if size == 0:
            return None
    except OSError:
        return None
    return {"relative_path": SETUP_RELATIVE_PATH, "size": size}
