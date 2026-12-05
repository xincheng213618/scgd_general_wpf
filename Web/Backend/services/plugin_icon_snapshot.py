"""Persist the public icon representation alongside the plugin read model."""

from __future__ import annotations

import hashlib
import os
import sqlite3
import stat
import zipfile
import zlib
from contextlib import closing
from dataclasses import dataclass
from pathlib import Path, PurePosixPath
from threading import RLock
from typing import Any, BinaryIO

from db_cache import CacheManager
from plugin_marketplace import _archive_member_map, is_safe_plugin_id, package_sort_key


MAX_SNAPSHOT_BYTES = 2 * 1024 * 1024
_WRITE_LOCKS = tuple(RLock() for _ in range(32))


@dataclass(frozen=True)
class PluginIconSnapshot:
    payload: bytes | None = None
    etag: str = ""
    last_modified: int = 0
    oversized: bool = False

    @property
    def has_icon(self) -> bool:
        return self.payload is not None or self.oversized


def plugin_index_write_lock(plugin_id: str):
    return _WRITE_LOCKS[hash(plugin_id.casefold()) % len(_WRITE_LOCKS)]


def _storage_key(storage: Path) -> str:
    return os.path.normcase(os.path.abspath(storage))


def _read_icon(stream: BinaryIO, modified: int) -> PluginIconSnapshot:
    payload = stream.read(MAX_SNAPSHOT_BYTES + 1)
    if len(payload) > MAX_SNAPSHOT_BYTES:
        return PluginIconSnapshot(oversized=True)
    return PluginIconSnapshot(payload, hashlib.md5(payload).hexdigest(), modified)


def _file_unchanged(path: Path, before: os.stat_result, after: os.stat_result) -> bool:
    current = path.stat()
    return (
        os.path.samestat(before, current)
        and before.st_size == after.st_size == current.st_size
        and before.st_mtime_ns == after.st_mtime_ns == current.st_mtime_ns
    )


def _preferred_package(plugin_id: str, version: str, packages: list[dict[str, Any]]) -> PurePosixPath | None:
    candidates: list[tuple[bool, dict[str, Any], PurePosixPath]] = []
    preferred_name = f"{plugin_id}-{version}.cvxp" if version else ""
    for package in packages:
        path = PurePosixPath(package.get("relative_path") or "")
        if path.suffix.lower() != ".cvxp" or any(character in path.name for character in "\\:\0"):
            continue
        if path.parts[:-1] == ("Plugins", plugin_id):
            if path.name == preferred_name or (os.name == "nt" and path.name.casefold() == preferred_name.casefold()):
                return path
            candidates.append((True, package, path))
        elif path.parts[:-1] == ("History", "Plugins", plugin_id):
            candidates.append((False, package, path))
    return max(candidates, key=lambda candidate: (candidate[0], package_sort_key(candidate[1])))[2] if candidates else None


def capture_plugin_icon(
    storage: Path, plugin_id: str, version: str, packages: list[dict[str, Any]],
) -> PluginIconSnapshot | None:
    """Read the loose icon or indexed CVXP. An incomplete read leaves the prior snapshot intact."""
    plugin_dir = storage / "Plugins" / plugin_id
    try:
        if not is_safe_plugin_id(plugin_id) or not stat.S_ISDIR(plugin_dir.stat().st_mode):
            return None
        path = plugin_dir / "PackageIcon.png"
        try:
            metadata = path.stat()
        except FileNotFoundError:
            metadata = None
        if metadata is not None and stat.S_ISREG(metadata.st_mode):
            if metadata.st_size > MAX_SNAPSHOT_BYTES:
                return PluginIconSnapshot(oversized=True)
            with path.open("rb") as stream:
                before = os.fstat(stream.fileno())
                snapshot = _read_icon(stream, int(before.st_mtime))
                after = os.fstat(stream.fileno())
            return snapshot if _file_unchanged(path, before, after) else None

        package = _preferred_package(plugin_id, version, packages)
        if package is None:
            # A published marker without any matching indexed package may reflect an incomplete scan.
            return None if version else PluginIconSnapshot()
        path = storage / package
        with path.open("rb") as stream:
            before = os.fstat(stream.fileno())
            with zipfile.ZipFile(stream) as archive:
                member = _archive_member_map(archive).get("packageicon.png")
                if member is None:
                    snapshot = PluginIconSnapshot()
                elif archive.getinfo(member).file_size > MAX_SNAPSHOT_BYTES:
                    snapshot = PluginIconSnapshot(oversized=True)
                else:
                    with archive.open(member) as image:
                        snapshot = _read_icon(image, 0)
            after = os.fstat(stream.fileno())
        return snapshot if _file_unchanged(path, before, after) else None
    except (OSError, KeyError, RuntimeError, zipfile.BadZipFile, zlib.error):
        return None


def read_plugin_icon_snapshot(cache: CacheManager, storage: Path, plugin_id: str) -> PluginIconSnapshot | None:
    try:
        with closing(cache.get_read_db()) as db:
            row = db.execute(
                """SELECT payload, etag, last_modified, oversized FROM plugin_icon_snapshot
                   WHERE storage_key = ? AND plugin_id = ?""",
                (_storage_key(storage), plugin_id),
            ).fetchone()
    except (OSError, sqlite3.Error):
        return None
    return PluginIconSnapshot(row["payload"], row["etag"], row["last_modified"], bool(row["oversized"])) if row else None


def write_plugin_icon_snapshot(
    db: sqlite3.Connection, storage: Path, plugin_id: str, signature: str, snapshot: PluginIconSnapshot,
) -> None:
    db.execute(
        """INSERT INTO plugin_icon_snapshot
           (storage_key, plugin_id, file_signature, payload, etag, last_modified, oversized)
           VALUES (?, ?, ?, ?, ?, ?, ?)
           ON CONFLICT(storage_key, plugin_id) DO UPDATE SET file_signature = excluded.file_signature,
               payload = excluded.payload, etag = excluded.etag, last_modified = excluded.last_modified,
               oversized = excluded.oversized""",
        (_storage_key(storage), plugin_id, signature, snapshot.payload, snapshot.etag,
         snapshot.last_modified, int(snapshot.oversized)),
    )


def delete_plugin_icon_snapshot(db: sqlite3.Connection, storage: Path, plugin_id: str) -> None:
    db.execute("DELETE FROM plugin_icon_snapshot WHERE storage_key = ? AND plugin_id = ?", (_storage_key(storage), plugin_id))


def backfill_plugin_icons(cache: CacheManager, storage: Path) -> int:
    """Seed old catalog rows and retry rows whose most recent capture was incomplete."""
    from services.plugin_publication_recovery import has_pending_plugin_publication

    key = _storage_key(storage)
    with closing(cache.get_read_db()) as db:
        candidates = db.execute(
            """SELECT p.plugin_id, p.latest_version, p.file_signature, p.indexed_at
               FROM plugin_index AS p LEFT JOIN plugin_icon_snapshot AS i
                 ON i.storage_key = ? AND i.plugin_id = p.plugin_id
               WHERE NOT p.is_deleted AND (i.plugin_id IS NULL OR i.file_signature != COALESCE(p.file_signature, ''))""",
            (key,),
        ).fetchall()

    completed = 0
    for row in candidates:
        plugin_id = row["plugin_id"]
        with plugin_index_write_lock(plugin_id):
            if has_pending_plugin_publication(cache, storage, plugin_id):
                continue
            with closing(cache.get_read_db()) as db:
                packages = [dict(package) for package in db.execute(
                    """SELECT version, filename, relative_path, modified FROM package_index
                       WHERE plugin_id = ? AND NOT is_deleted""", (plugin_id,),
                )]
            snapshot = capture_plugin_icon(storage, plugin_id, row["latest_version"] or "", packages)
            if snapshot is None:
                continue
            with closing(cache.get_db()) as db, db:
                db.execute("BEGIN IMMEDIATE")
                updated = db.execute(
                    """UPDATE plugin_index SET has_icon = ? WHERE plugin_id = ? AND NOT is_deleted
                       AND file_signature IS ? AND indexed_at IS ? AND NOT EXISTS (
                           SELECT 1 FROM plugin_icon_snapshot WHERE storage_key = ? AND plugin_id = ?
                             AND file_signature = COALESCE(?, '')
                       )""",
                    (int(snapshot.has_icon), plugin_id, row["file_signature"], row["indexed_at"],
                     key, plugin_id, row["file_signature"]),
                ).rowcount
                if updated:
                    write_plugin_icon_snapshot(db, storage, plugin_id, row["file_signature"] or "", snapshot)
                    completed += 1
    return completed
