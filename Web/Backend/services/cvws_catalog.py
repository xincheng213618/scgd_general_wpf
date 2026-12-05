"""Committed CVWindowsService release metadata and exact package lookup."""

from __future__ import annotations

import os
import sqlite3
import stat
from contextlib import closing
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path

from cvwindowsservice_publish import CVWS_PACKAGE_RE
from db_cache import CacheManager


_CVWS_DIRECTORIES = ("Tool", "CVWindowsService")
_LATEST_RELEASE = "LATEST_RELEASE"
_MAX_MARKER_BYTES = 4096


class CVWSCatalogUnavailable(OSError):
    pass


@dataclass(frozen=True)
class CVWSPackage:
    file_name: str
    version: str
    suffix: str
    size: int
    modified: str
    modified_display: str


@dataclass(frozen=True)
class CVWSCatalog:
    latest_version: str
    packages: tuple[CVWSPackage, ...]
    direct_file_count: int
    directory_exists: bool


def _is_reparse_point(metadata: os.stat_result) -> bool:
    return bool(getattr(metadata, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT)


def _read_marker(path: Path, expected: os.stat_result) -> str:
    if not stat.S_ISREG(expected.st_mode) or _is_reparse_point(expected) or expected.st_nlink > 1:
        raise OSError("CVWindowsService release marker is not a regular, unlinked file")
    with path.open("rb") as marker:
        actual = os.fstat(marker.fileno())
        if not os.path.samestat(actual, expected) or (
            actual.st_size, actual.st_mtime_ns
        ) != (expected.st_size, expected.st_mtime_ns):
            raise OSError("CVWindowsService release marker changed during catalog scan")
        payload = marker.read(_MAX_MARKER_BYTES + 1)
        after = os.fstat(marker.fileno())
        if (after.st_size, after.st_mtime_ns) != (actual.st_size, actual.st_mtime_ns):
            raise OSError("CVWindowsService release marker changed during catalog scan")
    if len(payload) > _MAX_MARKER_BYTES:
        raise OSError("CVWindowsService release marker is too large")
    try:
        return payload.decode("utf-8").strip()
    except UnicodeError as exc:
        raise OSError("CVWindowsService release marker is not valid UTF-8") from exc


def scan_cvws_catalog(storage: Path) -> CVWSCatalog:
    """Observe the marker and direct package metadata in one directory enumeration."""
    directory = storage.resolve(strict=True)
    if not stat.S_ISDIR(directory.stat().st_mode):
        raise NotADirectoryError(storage)
    for component in _CVWS_DIRECTORIES:
        directory /= component
        try:
            metadata = directory.lstat()
        except FileNotFoundError:
            return CVWSCatalog("", (), 0, False)
        if not stat.S_ISDIR(metadata.st_mode) or _is_reparse_point(metadata):
            raise OSError(f"CVWindowsService directory is not a regular directory: {directory}")

    latest_version = ""
    direct_file_count = 0
    packages: list[CVWSPackage] = []
    with os.scandir(directory) as entries:
        for entry in entries:
            path = Path(entry.path)
            metadata = path.lstat()
            if os.path.normcase(entry.name) == os.path.normcase(_LATEST_RELEASE):
                latest_version = _read_marker(path, metadata)
            if not stat.S_ISREG(metadata.st_mode) or _is_reparse_point(metadata):
                continue
            direct_file_count += 1
            match = CVWS_PACKAGE_RE.fullmatch(entry.name)
            if match is None or metadata.st_nlink > 1:
                continue
            modified = datetime.fromtimestamp(metadata.st_mtime, timezone.utc)
            packages.append(CVWSPackage(
                entry.name,
                match["version"],
                match["suffix"] or "",
                metadata.st_size,
                modified.isoformat(),
                modified.strftime("%Y-%m-%d %H:%M"),
            ))
    # Sorting remains stable for equally versioned files. Exact downloads
    # prefer the largest numeric suffix and then use this observation order.
    packages.sort(key=lambda package: tuple(int(part) for part in package.version.split(".")), reverse=True)
    return CVWSCatalog(latest_version, tuple(packages), direct_file_count, True)


def _storage_key(storage: Path) -> str:
    return os.path.normcase(os.path.abspath(storage))


def _read_state(db: sqlite3.Connection, storage_key: str) -> sqlite3.Row | None:
    return db.execute(
        """SELECT latest_version, direct_file_count, directory_exists
           FROM cvws_catalog_state WHERE storage_key = ?""",
        (storage_key,),
    ).fetchone()


def _read_catalog(db: sqlite3.Connection, storage_key: str) -> CVWSCatalog | None:
    state = _read_state(db, storage_key)
    if state is None:
        return None
    latest_version, direct_file_count, directory_exists = state
    packages = db.execute(
        """SELECT file_name, version, suffix, size, modified, modified_display
           FROM cvws_package_index WHERE storage_key = ? ORDER BY ordinal""",
        (storage_key,),
    ).fetchall()
    return CVWSCatalog(
        latest_version,
        tuple(CVWSPackage(*row) for row in packages),
        direct_file_count,
        bool(directory_exists),
    )


def store_cvws_catalog(db: sqlite3.Connection, storage: Path, catalog: CVWSCatalog) -> None:
    """Stage a new or changed snapshot in the caller's SQLite transaction."""
    key = _storage_key(storage)
    previous = _read_catalog(db, key)
    if previous == catalog:
        return
    db.execute(
        """INSERT INTO cvws_catalog_state (storage_key, latest_version, direct_file_count, directory_exists)
           VALUES (?, ?, ?, ?)
           ON CONFLICT(storage_key) DO UPDATE SET latest_version = excluded.latest_version,
               direct_file_count = excluded.direct_file_count, directory_exists = excluded.directory_exists""",
        (key, catalog.latest_version, catalog.direct_file_count, int(catalog.directory_exists)),
    )
    if previous is not None and previous.packages == catalog.packages:
        return
    db.execute("DELETE FROM cvws_package_index WHERE storage_key = ?", (key,))
    db.executemany(
        """INSERT INTO cvws_package_index (storage_key, file_name, version, suffix, suffix_rank, size,
                                           modified, modified_display, ordinal)
           VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)""",
        (
            (key, package.file_name, package.version, package.suffix, str(int(package.suffix or "0")), package.size,
             package.modified, package.modified_display, ordinal)
            for ordinal, package in enumerate(catalog.packages)
        ),
    )


def read_cvws_catalog(cache: CacheManager, storage: Path) -> CVWSCatalog | None:
    try:
        with closing(cache.get_read_db()) as db:
            db.execute("BEGIN")
            return _read_catalog(db, _storage_key(storage))
    except sqlite3.Error as exc:
        raise CVWSCatalogUnavailable("CVWindowsService catalog is temporarily unavailable") from exc


def has_cvws_catalog(cache: CacheManager, storage: Path) -> bool:
    try:
        with closing(cache.get_read_db()) as db:
            return _read_state(db, _storage_key(storage)) is not None
    except sqlite3.Error as exc:
        raise CVWSCatalogUnavailable("CVWindowsService catalog is temporarily unavailable") from exc


def read_cvws_latest_version(cache: CacheManager, storage: Path) -> str:
    try:
        with closing(cache.get_read_db()) as db:
            state = _read_state(db, _storage_key(storage))
    except sqlite3.Error as exc:
        raise CVWSCatalogUnavailable("CVWindowsService catalog is temporarily unavailable") from exc
    if state is None:
        raise CVWSCatalogUnavailable("CVWindowsService catalog has not been initialized")
    return state[0]


def read_cvws_download_filename(cache: CacheManager, storage: Path, version: str) -> str | None:
    key = _storage_key(storage)
    try:
        with closing(cache.get_read_db()) as db:
            db.execute("BEGIN")
            if _read_state(db, key) is None:
                raise CVWSCatalogUnavailable("CVWindowsService catalog has not been initialized")
            package = db.execute(
                """SELECT file_name FROM cvws_package_index WHERE storage_key = ? AND version = ?
                   ORDER BY length(suffix_rank) DESC, suffix_rank DESC, ordinal LIMIT 1""",
                (key, version),
            ).fetchone()
            return package[0] if package is not None else None
    except sqlite3.Error as exc:
        raise CVWSCatalogUnavailable("CVWindowsService catalog is temporarily unavailable") from exc
