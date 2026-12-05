"""Store the published application version independently of release files."""

from __future__ import annotations

import os
import sqlite3
import stat
from contextlib import closing
from pathlib import Path

from db_cache import CacheManager
from storage_paths import is_safe_version


def _storage_key(storage: Path) -> str:
    return os.path.normcase(os.path.abspath(storage))


def _normalize_version(version: str) -> str:
    version = version.strip()
    if not is_safe_version(version):
        raise ValueError("Invalid application release version")
    return version


def _create_table(db: sqlite3.Connection) -> None:
    # An additive table keeps existing databases readable by schema-31 releases.
    db.execute(
        """CREATE TABLE IF NOT EXISTS app_publication (
               storage_key TEXT PRIMARY KEY NOT NULL,
               version TEXT NOT NULL
           )"""
    )


def _select_version(db: sqlite3.Connection, storage_key: str) -> str | None:
    row = db.execute(
        "SELECT version FROM app_publication WHERE storage_key = ?", (storage_key,)
    ).fetchone()
    return row[0] if row is not None else None


def initialize_app_publication(cache: CacheManager, storage: Path) -> str:
    """Import the pre-catalog marker once for an existing storage directory."""
    storage_key = _storage_key(storage)
    with closing(cache.get_db()) as db:
        _create_table(db)
        current = _select_version(db, storage_key)
        if current is not None:
            return current

        marker = storage / "LATEST_RELEASE"
        try:
            marker.lstat()
        except FileNotFoundError:
            if not stat.S_ISDIR(storage.stat().st_mode):
                raise NotADirectoryError(storage)
            version = ""
        else:
            version = _normalize_version(marker.read_text(encoding="utf-8"))

        with db:
            # An official publication racing the initial import takes precedence.
            db.execute(
                """INSERT INTO app_publication (storage_key, version) VALUES (?, ?)
                   ON CONFLICT(storage_key) DO NOTHING""",
                (storage_key, version),
            )
            current = _select_version(db, storage_key)
            assert current is not None
            return current


def read_published_app_version(db: sqlite3.Connection, storage: Path) -> str | None:
    """Read the committed version in the caller's snapshot."""
    try:
        return _select_version(db, _storage_key(storage))
    except sqlite3.OperationalError as exc:
        if str(exc) == "no such table: app_publication":
            return None
        raise


def get_published_app_version(cache: CacheManager, storage: Path) -> str | None:
    """Read the committed version or return None until the storage is initialized."""
    with closing(cache.get_read_db()) as db:
        return read_published_app_version(db, storage)


def set_published_app_version(cache: CacheManager, storage: Path, version: str) -> str:
    """Commit the version from an authorized publish operation."""
    version = _normalize_version(version)
    with closing(cache.get_db()) as db, db:
        _create_table(db)
        db.execute(
            """INSERT INTO app_publication (storage_key, version) VALUES (?, ?)
               ON CONFLICT(storage_key) DO UPDATE SET version = excluded.version""",
            (_storage_key(storage), version),
        )
    return version
