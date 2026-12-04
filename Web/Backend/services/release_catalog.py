"""Publication and verification of registered current and historical releases."""

from __future__ import annotations

import hashlib
import os
import re
import sqlite3
import stat
from contextlib import closing
from pathlib import Path
from typing import Any

from app_releases import build_release_artifact, extract_release_version, is_app_release_history_bucket, release_sort_key
from db_cache import CacheManager, now_iso, now_ts
from services.public_storage import is_public_storage_root_file


CATALOG_SIGNATURE_PREFIX = "release-catalog-v1:"
VERIFY_INTERVAL_SECONDS = 86400


def _catalog_key(storage: Path) -> str:
    return os.path.normcase(os.path.abspath(storage))


def _safe_parts(relative_path: str) -> list[str]:
    parts = relative_path.split("/")
    if any(not part or part.startswith(".") or part.endswith((".", " ")) or any(c in part for c in "\\:\0") for part in parts):
        return []
    return parts


def _history_release_path(parts: list[str]) -> bool:
    return len(parts) >= 3 and os.path.normcase(parts[0]) == os.path.normcase("History") and is_app_release_history_bucket(parts[1])


def is_release_catalog_path(relative_path: str) -> bool:
    parts = _safe_parts(relative_path)
    if not parts or not extract_release_version(parts[-1]):
        return False
    return (len(parts) == 1 and is_public_storage_root_file(parts[0])) or _history_release_path(parts)


def release_catalog_state(db: sqlite3.Connection, storage: Path) -> sqlite3.Row | None:
    return db.execute(
        "SELECT checked_at FROM release_catalog_state WHERE id = 1 AND storage_key = ?",
        (_catalog_key(storage),),
    ).fetchone()


def has_release_catalog(cache: CacheManager, storage: Path) -> bool:
    state = cache.index_states.get("releases")
    if not state or not str(state["signature"] or "").startswith(CATALOG_SIGNATURE_PREFIX):
        return False
    with closing(cache.get_read_db()) as db:
        return release_catalog_state(db, storage) is not None


def _regular_entry(metadata: os.stat_result, want_directory: bool = False) -> bool:
    expected_mode = stat.S_ISDIR if want_directory else stat.S_ISREG
    return expected_mode(metadata.st_mode) and not getattr(metadata, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT


def _release_file_signature(metadata: os.stat_result) -> str:
    return f"{metadata.st_size}:{metadata.st_mtime_ns}"


def _artifact(storage: Path, path: Path, source: str, metadata: os.stat_result) -> dict[str, Any] | None:
    if not _regular_entry(metadata) or not _safe_parts(path.relative_to(storage).as_posix()):
        return None
    item = build_release_artifact(storage, path, source, file_stat=metadata)
    if item is not None:
        item["file_signature"] = _release_file_signature(metadata)
    return item


def scan_release_catalog(storage: Path) -> list[dict[str, Any]]:
    """Explicitly import current files and all ordinary files in historical version buckets."""
    from services.android_update import is_canonical_android_apk

    if not stat.S_ISDIR(storage.stat().st_mode):
        raise NotADirectoryError(storage)
    items = []
    with os.scandir(storage) as entries:
        for entry in entries:
            version = extract_release_version(entry.name)
            if not version:
                continue
            path = Path(entry.path)
            # Windows directory enumeration can report metadata from before a completed overwrite.
            metadata = path.lstat() if is_canonical_android_apk(entry.name, version) else entry.stat(follow_symlinks=False)
            item = _artifact(storage, path, "current", metadata)
            if item is not None:
                items.append(item)

    history = storage / "History"
    try:
        metadata = history.lstat()
    except FileNotFoundError:
        return sorted(items, key=release_sort_key, reverse=True)
    if not _regular_entry(metadata, want_directory=True):
        raise OSError(f"History directory is unavailable or an alias: {history}")

    with os.scandir(history) as entries:
        remaining = [
            Path(entry.path) for entry in entries
            if is_app_release_history_bucket(entry.name) and _regular_entry(entry.stat(follow_symlinks=False), want_directory=True)
        ]
    while remaining:
        with os.scandir(remaining.pop()) as children:
            for entry in children:
                if not _safe_parts(entry.name):
                    continue
                metadata = entry.stat(follow_symlinks=False)
                if _regular_entry(metadata, want_directory=True):
                    remaining.append(Path(entry.path))
                else:
                    item = _artifact(storage, Path(entry.path), "archive", metadata)
                    if item is not None:
                        items.append(item)
    return sorted(items, key=release_sort_key, reverse=True)


def _upsert_release(db: sqlite3.Connection, item: dict[str, Any], indexed_at: str) -> None:
    db.execute(
        """INSERT INTO release_index
           (relative_path, version, filename, size, kind, kind_label, era, era_label, source,
            major_minor, branch, modified, modified_display, display_title, file_signature, indexed_at, is_deleted)
           VALUES (:relative_path, :version, :filename, :size, :kind, :kind_label, :era, :era_label, :source,
            :major_minor, :branch, :modified, :modified_display, :display_title, :file_signature, :indexed_at, 0)
           ON CONFLICT(relative_path) DO UPDATE SET version = excluded.version, filename = excluded.filename,
               size = excluded.size, kind = excluded.kind, kind_label = excluded.kind_label, era = excluded.era,
               era_label = excluded.era_label, source = excluded.source, major_minor = excluded.major_minor,
               branch = excluded.branch, modified = excluded.modified, modified_display = excluded.modified_display,
               display_title = excluded.display_title, file_signature = excluded.file_signature,
               indexed_at = excluded.indexed_at, is_deleted = 0""",
        {**item, "indexed_at": indexed_at},
    )


def _has_canonical_android_path(item: dict[str, Any]) -> bool:
    from services.android_update import is_canonical_android_apk

    relative_path = item["relative_path"]
    return (
        item["source"].lower() == "current" and item["filename"] == relative_path
        and is_canonical_android_apk(relative_path, item["version"])
    )


def _require_android_identity(path: Path, actual: os.stat_result, expected: os.stat_result) -> None:
    if (
        not _regular_entry(actual) or not os.path.samestat(actual, expected)
        or _release_file_signature(actual) != _release_file_signature(expected)
    ):
        raise OSError(f"Android release changed while verifying: {path}")


def _hash_stable_android_file(path: Path, expected: os.stat_result) -> str:
    digest = hashlib.sha256()
    total = 0
    with path.open("rb") as stream:
        _require_android_identity(path, os.fstat(stream.fileno()), expected)
        while chunk := stream.read(1024 * 1024):
            total += len(chunk)
            digest.update(chunk)
        _require_android_identity(path, os.fstat(stream.fileno()), expected)
    _require_android_identity(path, path.lstat(), expected)
    if total != expected.st_size:
        raise OSError(f"Android release size changed while verifying: {path}")
    return digest.hexdigest()


def _prepare_android_integrity(storage: Path, item: dict[str, Any]) -> tuple[os.stat_result, str]:
    path = storage / item["relative_path"]
    metadata = path.lstat()
    if (
        not _regular_entry(metadata) or metadata.st_size != item["size"]
        or _release_file_signature(metadata) != item["file_signature"]
    ):
        raise OSError(f"Android release no longer matches its indexed file signature: {path}")
    return metadata, _hash_stable_android_file(path, metadata)


def _record_android_integrity(
    db: sqlite3.Connection, storage: Path, item: dict[str, Any], proof: tuple[os.stat_result, str],
) -> None:
    expected, sha256 = proof
    path = storage / item["relative_path"]
    _require_android_identity(path, path.lstat(), expected)
    db.execute(
        """INSERT INTO android_release_integrity (storage_key, relative_path, file_signature, sha256)
           VALUES (?, ?, ?, ?)
           ON CONFLICT(storage_key, relative_path) DO UPDATE SET
               file_signature = excluded.file_signature, sha256 = excluded.sha256""",
        (_catalog_key(storage), item["relative_path"], item["file_signature"], sha256),
    )


def _prune_android_integrity(db: sqlite3.Connection, storage: Path) -> None:
    db.execute(
        """DELETE FROM android_release_integrity
           WHERE storage_key != ? OR NOT EXISTS (
               SELECT 1 FROM release_index AS r WHERE r.relative_path = android_release_integrity.relative_path
                 AND r.file_signature = android_release_integrity.file_signature
                 AND r.is_deleted = 0 AND LOWER(r.source) = 'current' AND UPPER(r.kind) = 'APK'
           )""",
        (_catalog_key(storage),),
    )


def replace_release_catalog(cache: CacheManager, storage: Path, items: list[dict[str, Any]], indexed_at: str) -> None:
    from services.android_update import select_latest_android_release

    android = select_latest_android_release(items)
    proof = _prepare_android_integrity(storage, android) if android is not None and _has_canonical_android_path(android) else None
    with closing(cache.get_db()) as db, db:
        db.execute("DELETE FROM release_index")
        for item in items:
            _upsert_release(db, item, indexed_at)
        _prune_android_integrity(db, storage)
        db.execute(
            """INSERT INTO release_catalog_state (id, storage_key, checked_at) VALUES (1, ?, ?)
               ON CONFLICT(id) DO UPDATE SET storage_key = excluded.storage_key, checked_at = excluded.checked_at""",
            (_catalog_key(storage), now_ts()),
        )
        db.execute("DELETE FROM release_archive_move WHERE storage_key = ?", (_catalog_key(storage),))
        if android is not None and proof is not None:
            _record_android_integrity(db, storage, android, proof)


def _known_path(storage: Path, relative_path: str, checked: set[Path]) -> Path:
    parts = _safe_parts(relative_path)
    if not parts or (len(parts) > 1 and not _history_release_path(parts)):
        raise ValueError("Invalid registered release path")
    directory = storage
    for part in parts[:-1]:
        directory = directory / part
        if directory not in checked:
            if not _regular_entry(directory.lstat(), want_directory=True):
                raise OSError(f"Release directory is unavailable or an alias: {directory}")
            checked.add(directory)
    return directory / parts[-1]


def _ensure_storage(storage: Path) -> None:
    if not stat.S_ISDIR(storage.stat().st_mode):
        raise NotADirectoryError(storage)


def _record_index_status(cache: CacheManager) -> None:
    with closing(cache.get_read_db()) as db:
        count = db.execute("SELECT COUNT(*) FROM release_index WHERE is_deleted = 0").fetchone()[0]
    cache.index_states.update("releases", status="ready", item_count=count, error="")


def _record_archive_move(cache: CacheManager, storage: Path, source: Path, target: Path) -> None:
    _known_path(storage, target.relative_to(storage).as_posix(), set())
    try:
        metadata = target.lstat()
    except FileNotFoundError:
        metadata = source.lstat()
    if not _regular_entry(metadata):
        raise OSError("Cannot archive a release alias")
    with closing(cache.get_db()) as db, db:
        db.execute(
            """INSERT INTO release_archive_move VALUES (?, ?, ?, ?)
               ON CONFLICT(storage_key, source_path) DO UPDATE SET
                   destination_path = excluded.destination_path, destination_signature = excluded.destination_signature""",
            (_catalog_key(storage), source.relative_to(storage).as_posix(), target.relative_to(storage).as_posix(),
             f"{metadata.st_size}:{metadata.st_mtime_ns}"),
        )


def _finish_archive_move(cache: CacheManager, storage: Path, source: str, target: dict[str, Any]) -> None:
    with closing(cache.get_db()) as db, db:
        _upsert_release(db, target, now_iso())
        db.execute("DELETE FROM release_index WHERE relative_path = ?", (source,))
        db.execute("DELETE FROM android_release_integrity WHERE storage_key = ? AND relative_path = ?", (_catalog_key(storage), source))
        db.execute("DELETE FROM release_archive_move WHERE storage_key = ? AND source_path = ?", (_catalog_key(storage), source))


def _recover_archive_moves(cache: CacheManager, storage: Path) -> set[str]:
    with closing(cache.get_read_db()) as db:
        moves = db.execute("SELECT * FROM release_archive_move WHERE storage_key = ?", (_catalog_key(storage),)).fetchall()
    if not moves:
        return set()
    _ensure_storage(storage)
    pending = set()
    checked: set[Path] = set()
    for move in moves:
        source = move["source_path"]
        try:
            _known_path(storage, source, checked).lstat()
        except FileNotFoundError:
            pending.add(source)
            try:
                target = _known_path(storage, move["destination_path"], checked)
                item = _artifact(storage, target, "archive", target.lstat())
            except FileNotFoundError:
                continue
            if item is not None and item["file_signature"] == move["destination_signature"]:
                _finish_archive_move(cache, storage, source, item)
                pending.discard(source)
    return pending


def publish_release_catalog_file(
    cache: CacheManager, storage: Path, relative_path: str, expected_size: int, *, keep_latest: int,
) -> str:
    """Register an authorized exact file and maintain current release retention."""
    from app_releases import is_root_release_file
    from services.artifact_index import _REFRESH_LOCKS, _refresh_release_index_unlocked

    if not is_release_catalog_path(relative_path):
        raise ValueError("Expected a publishable release file")
    lock = _REFRESH_LOCKS["releases"]
    if not lock.acquire(timeout=5):
        raise OSError("Release catalog is busy")
    try:
        _ensure_storage(storage)
        path = _known_path(storage, relative_path, set())
        metadata = path.lstat()
        if os.name == "nt" and _regular_entry(metadata):
            path = storage / path.resolve(strict=True).relative_to(storage.resolve(strict=True))
        item = _artifact(storage, path, "archive" if "/" in relative_path else "current", metadata)
        if item is None or item["size"] != expected_size:
            raise ValueError("The uploaded release file changed before registration")
        proof = (metadata, _hash_stable_android_file(path, metadata)) if _has_canonical_android_path(item) else None
        if not has_release_catalog(cache, storage):
            # The approved APK belongs to its own registration transaction, not to legacy discovery.
            excluded = item["relative_path"] if proof is not None else None
            if _refresh_release_index_unlocked(cache, storage, exclude_relative_path=excluded)["errors"]:
                raise OSError("Unable to initialize the release catalog")
        _recover_archive_moves(cache, storage)
        with closing(cache.get_db()) as db, db:
            _upsert_release(db, item, now_iso())
            if proof is not None:
                _record_android_integrity(db, storage, item, proof)
            else:
                db.execute(
                    "DELETE FROM android_release_integrity WHERE storage_key = ? AND relative_path = ?",
                    (_catalog_key(storage), item["relative_path"]),
                )
        committed_path = item["relative_path"]
        if is_root_release_file(storage, path):
            moved = _archive_registered_releases(cache, storage, keep_latest)
            committed_path = moved.get(committed_path, committed_path)
        _record_index_status(cache)
        return committed_path
    finally:
        lock.release()


def backfill_android_release_integrity(cache: CacheManager, storage: Path) -> bool:
    """Verify one legacy current APK if its exact indexed identity has no digest."""
    from services.android_update import read_android_release
    from services.artifact_index import _REFRESH_LOCKS

    with _REFRESH_LOCKS["releases"]:
        android = read_android_release(cache, storage)
        if android is None or re.fullmatch(r"[0-9a-fA-F]{64}", str(android.get("sha256") or "")):
            return False
        proof = _prepare_android_integrity(storage, android)
        with closing(cache.get_db()) as db, db:
            db.execute("BEGIN IMMEDIATE")
            row = db.execute(
                """SELECT 1 FROM release_index WHERE relative_path = ? AND file_signature = ? AND size = ?
                   AND filename = ? AND version = ? AND LOWER(source) = 'current' AND UPPER(kind) = 'APK' AND is_deleted = 0""",
                (android["relative_path"], android["file_signature"], android["size"], android["filename"], android["version"]),
            ).fetchone()
            if row is None or release_catalog_state(db, storage) is None:
                raise OSError("The selected Android release changed before integrity registration")
            _record_android_integrity(db, storage, android, proof)
        return True


def _archive_registered_releases(cache: CacheManager, storage: Path, keep_latest: int) -> dict[str, str]:
    from app_releases import reconcile_app_release_history

    with closing(cache.get_read_db()) as db:
        registered = db.execute(
            "SELECT relative_path, file_signature FROM release_index WHERE source = 'current' AND is_deleted = 0 ORDER BY rowid"
        ).fetchall()
    filenames = []
    for row in registered:
        name = row["relative_path"]
        if "/" in name or not is_release_catalog_path(name):
            continue
        try:
            metadata = (storage / name).lstat()
        except FileNotFoundError:
            continue
        if _regular_entry(metadata) and row["file_signature"] == f"{metadata.st_size}:{metadata.st_mtime_ns}":
            filenames.append(name)

    def completed(source: Path, target: Path) -> None:
        item = _artifact(storage, target, "archive", target.lstat())
        if item is None:
            raise OSError("Archival destination unavailable after the move")
        _finish_archive_move(cache, storage, source.relative_to(storage).as_posix(), item)

    moves = reconcile_app_release_history(
        storage, keep_latest=keep_latest, registered_filenames=filenames,
        before_move=lambda source, target: _record_archive_move(cache, storage, source, target), after_move=completed,
    )
    return {move["from"]: move["to"] for move in moves}


def reconcile_release_catalog_history(cache: CacheManager, storage: Path, *, keep_latest: int) -> list[dict[str, str]]:
    """Explicit maintenance imports existing files before applying recorded archive moves."""
    from services.artifact_index import _REFRESH_LOCKS, _refresh_release_index_unlocked

    with _REFRESH_LOCKS["releases"]:
        result = _refresh_release_index_unlocked(cache, storage)
        if result["errors"]:
            raise OSError("; ".join(result["errors"]))
        moved = _archive_registered_releases(cache, storage, keep_latest)
        _record_index_status(cache)
        return [{"from": source, "to": destination} for source, destination in moved.items()]


def recover_recorded_release_archives(cache: CacheManager, storage: Path) -> None:
    """Resume interrupted moves during startup without probing an ordinary ready storage root."""
    from services.artifact_index import _REFRESH_LOCKS

    with _REFRESH_LOCKS["releases"]:
        _recover_archive_moves(cache, storage)


def verify_release_catalog(cache: CacheManager, storage: Path, *, minimum_interval: int = 0) -> int | None:
    """Check registered files and exact pending moves without discovering new paths."""
    from services.artifact_index import _REFRESH_LOCKS

    with _REFRESH_LOCKS["releases"]:
        with closing(cache.get_db()) as db, db:
            state = release_catalog_state(db, storage)
            if state is None or now_ts() - state["checked_at"] < minimum_interval:
                return None
            db.execute("UPDATE release_catalog_state SET checked_at = ? WHERE id = 1", (now_ts(),))
        pending = _recover_archive_moves(cache, storage)
        with closing(cache.get_read_db()) as db:
            items = db.execute("SELECT relative_path, file_signature, is_deleted FROM release_index").fetchall()
        if items:
            _ensure_storage(storage)

        changes = []
        checked: set[Path] = set()
        for item in items:
            path = item["relative_path"]
            if path in pending:
                continue
            try:
                target = _known_path(storage, path, checked)
                metadata = target.lstat()
            except FileNotFoundError:
                available = False
            else:
                available = _regular_entry(metadata) and item["file_signature"] == f"{metadata.st_size}:{metadata.st_mtime_ns}"
            if int(not available) != item["is_deleted"]:
                changes.append((int(not available), path))
        if changes:
            _ensure_storage(storage)
            with closing(cache.get_db()) as db, db:
                db.executemany("UPDATE release_index SET is_deleted = ? WHERE relative_path = ?", changes)
                _prune_android_integrity(db, storage)
        _record_index_status(cache)
        return len(changes)
