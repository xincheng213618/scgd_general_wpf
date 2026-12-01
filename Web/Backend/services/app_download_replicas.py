"""Publish and deliver opt-in local replicas of the desktop update packages."""

from __future__ import annotations

import hashlib
import logging
import os
import re
import sqlite3
import stat
import tempfile
import threading
from contextlib import closing
from dataclasses import dataclass
from pathlib import Path

from db_cache import CacheManager, now_ts
from services.app_package_lookup import find_app_installer_path, find_app_update_path
from services.app_publication import get_published_app_version


_PATH_FLAGS = re.IGNORECASE if os.name == "nt" else 0
_INSTALLER = re.compile(r"ColorVision-([0-9]+(?:\.[0-9]+)+)\.exe", _PATH_FLAGS)
_UPDATE = re.compile(r"Update/ColorVision-Update-\[([0-9]+(?:\.[0-9]+){3})\]\.cvx", _PATH_FLAGS)
_DIGEST = re.compile(r"[a-f0-9]{64}")
_REPLICA_GRACE_SECONDS = 7 * 24 * 60 * 60
_publication_lock = threading.Lock()
_logger = logging.getLogger(__name__)


@dataclass(frozen=True)
class AppDownloadReplica:
    path: Path
    etag: str
    size: int
    source_modified_ns: int


def configured_app_download_replica_root(config: dict) -> Path | None:
    configured = config.get("app_download_replica_path")
    if configured is None or configured == "":
        return None
    if not isinstance(configured, str) or not Path(configured).is_absolute():
        raise ValueError("app_download_replica_path must be an absolute directory")
    return Path(os.path.abspath(configured))


def _artifact_version(relative_path: str) -> str | None:
    match = _INSTALLER.fullmatch(relative_path) or _UPDATE.fullmatch(relative_path)
    return match[1] if match else None


def is_app_download_replica_path(relative_path: str) -> bool:
    return _artifact_version(relative_path) is not None


def _root_key(path: Path) -> str:
    return os.path.normcase(os.path.abspath(path))


def _keys(storage: Path, root: Path, relative_path: str) -> tuple[str, str, str]:
    return _root_key(storage), _root_key(root), relative_path.casefold() if os.name == "nt" else relative_path


def _read_record(cache: CacheManager, keys: tuple[str, str, str]) -> sqlite3.Row | None:
    with closing(cache.get_read_db()) as db:
        return db.execute(
            """SELECT sha256, size, modified_ns, source_modified_ns FROM app_download_replicas
               WHERE storage_key = ? AND replica_key = ? AND relative_path = ?""",
            keys,
        ).fetchone()


def _object_path(root: Path, digest: str) -> Path:
    if not _DIGEST.fullmatch(digest):
        raise ValueError("Invalid download replica digest")
    return root / f"{digest}.package"


def _read_blob_record(cache: CacheManager, root: Path, digest: str) -> sqlite3.Row | None:
    with closing(cache.get_read_db()) as db:
        return db.execute(
            """SELECT sha256, size, modified_ns, source_modified_ns FROM app_download_replicas
               WHERE replica_key = ? AND sha256 = ? LIMIT 1""",
            (_root_key(root), digest),
        ).fetchone()


def _verified_replica(root: Path, record: sqlite3.Row | None) -> AppDownloadReplica | None:
    if record is None:
        return None
    digest = record["sha256"]
    target = _object_path(root, digest)
    try:
        metadata = target.lstat()
        if (
            not stat.S_ISREG(metadata.st_mode)
            or metadata.st_nlink > 1
            or metadata.st_size != record["size"]
            or metadata.st_mtime_ns != record["modified_ns"]
            or target.resolve(strict=True) != target
        ):
            return None
    except OSError:
        return None
    return AppDownloadReplica(target, digest, record["size"], record["source_modified_ns"])


def find_app_download_replica(
    cache: CacheManager, storage: Path, config: dict, relative_path: str,
) -> AppDownloadReplica | None:
    """Check the exact SQLite record and the local replica without touching storage."""
    if not is_app_download_replica_path(relative_path):
        return None
    try:
        root = configured_app_download_replica_root(config)
        if root is None:
            return None
        return _verified_replica(root, _read_record(cache, _keys(storage, root, relative_path)))
    except (OSError, ValueError, sqlite3.Error):
        return None


def register_app_download_replica(
    cache: CacheManager, storage: Path, config: dict, relative_path: str, source: Path, expected_size: int,
) -> bool:
    """Commit a cold file copied at publication time to the verified local store."""
    root = configured_app_download_replica_root(config)
    if root is None or not is_app_download_replica_path(relative_path):
        return False
    with _publication_lock:
        _copy_and_register(cache, storage, root, relative_path, source, expected_size)
    return True


def _copy_and_register(
    cache: CacheManager, storage: Path, root: Path, relative_path: str, source: Path,
    expected_size: int, *, expected_sha256: str | None = None,
) -> None:
    cold_root = storage.resolve(strict=True)
    source_path = cold_root / relative_path
    if source.resolve(strict=True) != source_path or source_path.resolve(strict=True) != source_path:
        raise ValueError("Only the canonical package can be replicated")
    resolved_root = root.resolve(strict=True)
    if resolved_root != root or root.is_relative_to(cold_root) or cold_root.is_relative_to(root):
        raise ValueError("The replica directory must be separate from primary storage")

    keys = _keys(storage, root, relative_path)
    previous = _read_record(cache, keys)
    before = source_path.stat()
    if not stat.S_ISREG(before.st_mode) or before.st_size != expected_size or expected_size <= 0:
        raise ValueError("Package size changed before replication")

    hash_value = hashlib.sha256()
    with tempfile.NamedTemporaryFile(dir=root, prefix=".copy-", suffix=".tmp", delete=False) as output:
        staged = Path(output.name)
        try:
            with source_path.open("rb") as input_file:
                while chunk := input_file.read(1024 * 1024):
                    if output.tell() + len(chunk) > expected_size:
                        raise ValueError("Package grew during replication")
                    output.write(chunk)
                    hash_value.update(chunk)
            total = output.tell()
            output.flush()
            os.fsync(output.fileno())
        except BaseException:
            output.close()
            staged.unlink(missing_ok=True)
            raise

    try:
        digest = hash_value.hexdigest()
        after = source_path.stat()
        if total != expected_size or not os.path.samestat(before, after) or before.st_mtime_ns != after.st_mtime_ns:
            raise ValueError("Package changed during replication")
        if expected_sha256 is not None and digest != expected_sha256:
            raise ValueError("Primary package differs from its registered replica")

        target = _object_path(root, digest)
        # Identical retries can reuse the registered object even while it is being downloaded.
        if _verified_replica(root, _read_blob_record(cache, root, digest)) is None:
            os.utime(staged, ns=(before.st_atime_ns, before.st_mtime_ns))
            os.replace(staged, target)
        metadata = target.stat()
        with closing(cache.get_db()) as db, db:
            db.execute(
                "UPDATE app_download_replicas SET modified_ns = ? WHERE replica_key = ? AND sha256 = ?",
                (metadata.st_mtime_ns, keys[1], digest),
            )
            db.execute(
                """INSERT INTO app_download_replicas
                   (storage_key, replica_key, relative_path, sha256, size, modified_ns, source_modified_ns, updated_at)
                   VALUES (?, ?, ?, ?, ?, ?, ?, ?)
                   ON CONFLICT(storage_key, replica_key, relative_path) DO UPDATE SET
                       sha256 = excluded.sha256, size = excluded.size,
                       modified_ns = excluded.modified_ns, source_modified_ns = excluded.source_modified_ns,
                       updated_at = excluded.updated_at""",
                (*keys, digest, metadata.st_size, metadata.st_mtime_ns, before.st_mtime_ns, now_ts()),
            )
        if previous is not None and previous["sha256"] != digest:
            try:
                if _read_blob_record(cache, root, previous["sha256"]) is None:
                    _object_path(root, previous["sha256"]).unlink(missing_ok=True)
            except (OSError, ValueError, sqlite3.Error):
                _logger.warning("Could not discard superseded download replica", exc_info=True)
    finally:
        staged.unlink(missing_ok=True)


def maintain_app_download_replicas(cache: CacheManager, storage: Path, config: dict) -> str:
    """Seed or repair the published pair and expire sufficiently old replicas."""
    root = configured_app_download_replica_root(config)
    if root is None:
        return "Desktop package replicas are disabled"
    version = get_published_app_version(cache, storage)
    if not version:
        return "No published desktop version to replicate"

    prepared = 0
    with _publication_lock:
        for lookup in (find_app_installer_path, find_app_update_path):
            relative_path = lookup(cache, version)
            if relative_path is None or not is_app_download_replica_path(relative_path):
                continue
            keys = _keys(storage, root, relative_path)
            record = _read_record(cache, keys)
            if _verified_replica(root, record) is not None:
                continue
            source = storage / relative_path
            _copy_and_register(
                cache, storage, root, relative_path, source,
                record["size"] if record else source.stat().st_size,
                expected_sha256=record["sha256"] if record else None,
            )
            prepared += 1

        if root.resolve(strict=True) != root:
            raise ValueError("The replica directory must not be an alias")
        expired = _expire_replicas(cache, storage, root, version)
    return f"Prepared {prepared} desktop replicas; expired {expired} old registrations"


def _expire_replicas(cache: CacheManager, storage: Path, root: Path, current_version: str) -> int:
    storage_key, replica_key, _ = _keys(storage, root, "")
    cutoff = now_ts() - _REPLICA_GRACE_SECONDS
    count = 0
    with closing(cache.get_db()) as db, db:
        rows = db.execute(
            """SELECT relative_path, sha256 FROM app_download_replicas
               WHERE storage_key = ? AND replica_key = ? AND updated_at < ?""",
            (storage_key, replica_key, cutoff),
        ).fetchall()
        for row in rows:
            if _artifact_version(row["relative_path"]) == current_version:
                continue
            references = db.execute(
                "SELECT COUNT(*) FROM app_download_replicas WHERE replica_key = ? AND sha256 = ?",
                (replica_key, row["sha256"]),
            ).fetchone()[0]
            if references == 1:
                try:
                    _object_path(root, row["sha256"]).unlink(missing_ok=True)
                except OSError:
                    # An in-flight Windows download may still have the file open.
                    continue
            db.execute(
                "DELETE FROM app_download_replicas WHERE storage_key = ? AND replica_key = ? AND relative_path = ?",
                (storage_key, replica_key, row["relative_path"]),
            )
            count += 1
    return count
