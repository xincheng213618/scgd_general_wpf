"""Persist package-specific host requirements outside public request handling."""

from __future__ import annotations

import json
import os
import sqlite3
import stat
import zipfile
import zlib
from contextlib import closing
from dataclasses import dataclass
from itertools import groupby
from pathlib import Path, PurePosixPath
from typing import Any

from db_cache import CacheManager
from plugin_marketplace import is_safe_plugin_id, read_package_manifest_requirement


@dataclass(frozen=True)
class PackageRequirement:
    file_signature: str
    requires_text: str | None


def package_requirement_storage_key(storage: Path) -> str:
    return os.path.normcase(os.path.abspath(storage))


def is_plugin_package_requirement_path(plugin_id: str, relative_path: str | None) -> bool:
    """Match the package locations used by the legacy requirement reader."""
    if not is_safe_plugin_id(plugin_id) or not relative_path or any(c in relative_path for c in "\\:\0"):
        return False
    path = PurePosixPath(relative_path)
    parents = {PurePosixPath("Plugins") / plugin_id, PurePosixPath("History", "Plugins") / plugin_id}
    return path.as_posix() == relative_path and path.parent in parents and path.suffix.lower() == ".cvxp"


def _signature(info: os.stat_result) -> str:
    return f"{info.st_mtime_ns}:{info.st_size}"


def _confirmed_package_absent(root: Path, path: Path) -> bool:
    """A cold or unreachable storage tree is not evidence of package absence."""
    parent = root
    try:
        if not stat.S_ISDIR(root.stat().st_mode):
            return False
        for part in path.relative_to(root).parts:
            candidate = parent / part
            try:
                metadata = candidate.lstat()
            except FileNotFoundError:
                return stat.S_ISDIR(parent.stat().st_mode)
            if stat.S_ISLNK(metadata.st_mode) or (
                getattr(metadata, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
            ):
                return True  # The legacy reader excluded aliases.
            if candidate != path and not stat.S_ISDIR(metadata.st_mode):
                return True
            parent = candidate
    except OSError:
        return False
    return False


def _capture_package_requirement(
    root: Path, relative_path: str, signature: str, *, require_present: bool = False,
) -> PackageRequirement | None:
    path = root / relative_path
    try:
        try:
            if path.resolve(strict=True) != path:
                return None if require_present else PackageRequirement(signature, None)
        except FileNotFoundError:
            if not require_present and _confirmed_package_absent(root, path):
                return PackageRequirement(signature, None)
            return None
        named_before = path.lstat()
        if not stat.S_ISREG(named_before.st_mode) or _signature(named_before) != signature:
            return None
        with path.open("rb") as stream:
            before = os.fstat(stream.fileno())
            if not os.path.samestat(named_before, before) or _signature(before) != signature:
                return None
            try:
                with zipfile.ZipFile(stream) as archive:
                    requires_text = read_package_manifest_requirement(archive)
            except (zipfile.BadZipFile, RuntimeError, json.JSONDecodeError, EOFError, zlib.error):
                # A stable legacy package without a readable manifest uses the sidecar.
                requires_text = None
            after = os.fstat(stream.fileno())
        named_after = path.lstat()
        if (
            path.resolve(strict=True) != path
            or not os.path.samestat(before, after) or _signature(after) != signature
            or not os.path.samestat(before, named_after) or _signature(named_after) != signature
        ):
            return None
    except (OSError, RuntimeError):
        return None
    return PackageRequirement(signature, requires_text)


_REQUIREMENT_UPSERT = """
    INSERT INTO plugin_package_requirements (storage_key, relative_path, file_signature, requires_text)
    VALUES (?, ?, ?, ?)
    ON CONFLICT(storage_key, relative_path) DO UPDATE SET file_signature = excluded.file_signature,
        requires_text = excluded.requires_text
"""


def prepare_package_requirements(
    cache: CacheManager, storage: Path, plugin_id: str, packages: list[dict[str, Any]],
    *, force_path: str | None = None,
) -> dict[str, PackageRequirement]:
    """Inspect changed, missing or explicitly published packages before the write transaction."""
    if not packages:
        return {}
    with closing(cache.get_read_db()) as db:
        existing = dict(db.execute(
            """SELECT r.relative_path, r.file_signature FROM plugin_package_requirements AS r
               JOIN package_index AS p ON p.relative_path = r.relative_path
               WHERE r.storage_key = ? AND p.plugin_id = ?""",
            (package_requirement_storage_key(storage), plugin_id),
        ).fetchall())
    try:
        root = storage.resolve(strict=True)
    except (OSError, RuntimeError):
        return {}
    prepared = {}
    for package in packages:
        relative_path = package.get("relative_path")
        signature = package.get("fileSignature")
        if (
            not signature or not is_plugin_package_requirement_path(plugin_id, relative_path)
            or (relative_path != force_path and existing.get(relative_path) == signature)
        ):
            continue
        captured = _capture_package_requirement(root, relative_path, signature, require_present=relative_path == force_path)
        if captured is not None:
            prepared[relative_path] = captured
    return prepared


def write_package_requirements(
    db: sqlite3.Connection, storage: Path, packages: list[dict[str, Any]], prepared: dict[str, PackageRequirement],
) -> None:
    storage_key = package_requirement_storage_key(storage)
    # The legacy package row can retain its old signature when an input stat fails.
    # In that case its former host requirement must not be mistaken for a fresh capture.
    db.executemany(
        "DELETE FROM plugin_package_requirements WHERE storage_key = ? AND relative_path = ?",
        ((storage_key, package["relative_path"]) for package in packages
         if package.get("relative_path") and not package.get("fileSignature")),
    )
    db.executemany(_REQUIREMENT_UPSERT, (
        (storage_key, path, snapshot.file_signature, snapshot.requires_text) for path, snapshot in prepared.items()
    ))


def _pending_package_rows(db: sqlite3.Connection, storage_key: str) -> sqlite3.Cursor:
    return db.execute(
        """SELECT p.plugin_id, p.relative_path, p.file_signature, p.indexed_at,
                  i.file_signature AS plugin_signature, i.indexed_at AS plugin_indexed_at
           FROM package_index AS p JOIN plugin_index AS i ON i.plugin_id = p.plugin_id
           LEFT JOIN plugin_package_requirements AS r ON r.storage_key = ? AND r.relative_path = p.relative_path
               AND r.file_signature = p.file_signature AND p.file_signature != ''
           WHERE NOT p.is_deleted AND NOT i.is_deleted AND r.relative_path IS NULL
               AND (p.version IS NOT i.latest_version OR COALESCE(i.requires_version, '') = '')
           ORDER BY p.plugin_id, p.relative_path""",
        (storage_key,),
    )


def has_pending_package_requirements(cache: CacheManager, storage: Path) -> bool:
    with closing(cache.get_read_db()) as db:
        return any(is_plugin_package_requirement_path(row["plugin_id"], row["relative_path"])
                   for row in _pending_package_rows(db, package_requirement_storage_key(storage)))


def _store_backfilled_requirement(
    db: sqlite3.Connection, storage_key: str, row: sqlite3.Row, captured: PackageRequirement,
) -> int:
    # A concurrent publication can replace either active generation during capture.
    return db.execute(
        """INSERT INTO plugin_package_requirements (storage_key, relative_path, file_signature, requires_text)
           SELECT ?, p.relative_path, p.file_signature, ?
           FROM package_index AS p JOIN plugin_index AS i ON i.plugin_id = p.plugin_id
           WHERE p.relative_path = ? AND p.plugin_id = ? AND NOT p.is_deleted AND NOT i.is_deleted
               AND p.file_signature = ? AND p.indexed_at IS ?
               AND i.file_signature IS ? AND i.indexed_at IS ?
           ON CONFLICT(storage_key, relative_path) DO UPDATE SET file_signature = excluded.file_signature,
               requires_text = excluded.requires_text
           WHERE plugin_package_requirements.file_signature != excluded.file_signature""",
        (
            storage_key, captured.requires_text, row["relative_path"], row["plugin_id"], captured.file_signature,
            row["indexed_at"], row["plugin_signature"], row["plugin_indexed_at"],
        ),
    ).rowcount


def backfill_package_requirements(cache: CacheManager, storage: Path) -> int:
    """Backfill existing active package rows from their exact indexed versions."""
    from services.plugin_icon_snapshot import plugin_index_write_lock
    from services.plugin_publication_recovery import has_pending_plugin_publication

    storage_key = package_requirement_storage_key(storage)
    with closing(cache.get_read_db()) as db:
        pending = [row for row in _pending_package_rows(db, storage_key)
                   if row["file_signature"] and is_plugin_package_requirement_path(row["plugin_id"], row["relative_path"])]
    if not pending:
        return 0
    try:
        root = storage.resolve(strict=True)
    except (OSError, RuntimeError):
        return 0

    completed = 0
    for plugin_id, rows in groupby(pending, key=lambda row: row["plugin_id"]):
        with plugin_index_write_lock(plugin_id):
            if has_pending_plugin_publication(cache, storage, plugin_id):
                continue
            captured = []
            for row in rows:
                snapshot = _capture_package_requirement(root, row["relative_path"], row["file_signature"])
                if snapshot is not None:
                    captured.append((row, snapshot))
            if captured:
                with closing(cache.get_db()) as db, db:
                    completed += sum(_store_backfilled_requirement(db, storage_key, row, snapshot)
                                     for row, snapshot in captured)
    return completed
