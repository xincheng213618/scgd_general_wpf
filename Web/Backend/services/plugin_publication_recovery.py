"""SQLite journal and recovery for multipart plugin publications."""

from __future__ import annotations

import json
import logging
import re
import sqlite3
import threading
import uuid
from contextlib import closing
from dataclasses import dataclass
from pathlib import Path

from db_cache import CacheManager
from services.plugin_package_requirements import package_requirement_storage_key


_OWNER = uuid.uuid4().hex
_logger = logging.getLogger(__name__)
_TRANSACTION_ID = re.compile(r"[0-9a-f]{32}")
_RECOVERY_PASS_LOCK = threading.Lock()


class PluginPublicationRecoveryError(RuntimeError):
    """A plugin publication still needs recovery before it may be changed."""


@dataclass(frozen=True)
class PluginPublicationJournal:
    cache: CacheManager
    storage_key: str
    plugin_id: str
    transaction_id: str

    @classmethod
    def begin(cls, cache: CacheManager, storage: Path, plugin_id: str) -> PluginPublicationJournal:
        journal = cls(cache, package_requirement_storage_key(storage), plugin_id, uuid.uuid4().hex)
        with closing(cache.get_db()) as db, db:
            db.execute(
                """INSERT INTO plugin_publication_recovery (transaction_id, storage_key, plugin_id, owner, state)
                   VALUES (?, ?, ?, ?, 'staging')""",
                (journal.transaction_id, journal.storage_key, plugin_id, _OWNER),
            )
        return journal

    def claim(self) -> None:
        with closing(self.cache.get_db()) as db, db:
            db.execute("BEGIN IMMEDIATE")
            if _pending_plugin(db, self.storage_key, self.plugin_id):
                raise PluginPublicationRecoveryError("A previous publication still needs recovery")
            changed = db.execute(
                """UPDATE plugin_publication_recovery SET state = 'pending'
                   WHERE transaction_id = ? AND owner = ? AND state = 'staging'""",
                (self.transaction_id, _OWNER),
            ).rowcount
            if changed != 1:
                raise PluginPublicationRecoveryError("Plugin publication could not claim its journal")

    def _read(self, db: sqlite3.Connection) -> tuple[str, list[dict[str, str | None]]]:
        row = db.execute(
            "SELECT state, undo_json FROM plugin_publication_recovery WHERE transaction_id = ?",
            (self.transaction_id,),
        ).fetchone()
        if row is None:
            raise PluginPublicationRecoveryError("Plugin publication journal is missing")
        try:
            operations = json.loads(row["undo_json"])
        except ValueError as exc:
            raise PluginPublicationRecoveryError("Plugin publication journal is invalid") from exc
        if not isinstance(operations, list) or any(not isinstance(op, dict) for op in operations):
            raise PluginPublicationRecoveryError("Plugin publication journal is invalid")
        return row["state"], operations

    def snapshot(self) -> tuple[str, list[dict[str, str | None]]]:
        with closing(self.cache.get_read_db()) as db:
            return self._read(db)

    def _save(self, db: sqlite3.Connection, operations: list[dict[str, str | None]]) -> None:
        db.execute(
            "UPDATE plugin_publication_recovery SET undo_json = ? WHERE transaction_id = ? AND state = 'pending'",
            (json.dumps(operations, separators=(",", ":")), self.transaction_id),
        )

    def record_undo(self, operation: dict[str, str | None]) -> None:
        with closing(self.cache.get_db()) as db, db:
            db.execute("BEGIN IMMEDIATE")
            state, operations = self._read(db)
            if state != "pending":
                raise PluginPublicationRecoveryError("Plugin publication journal is not pending")
            operations.append(operation)
            self._save(db, operations)

    def undo_completed(self) -> None:
        with closing(self.cache.get_db()) as db, db:
            db.execute("BEGIN IMMEDIATE")
            state, operations = self._read(db)
            if state != "pending" or not operations:
                raise PluginPublicationRecoveryError("Plugin publication undo state is invalid")
            self._save(db, operations[:-1])

    def mark_rolled_back(self) -> None:
        with closing(self.cache.get_db()) as db, db:
            changed = db.execute(
                """UPDATE plugin_publication_recovery SET state = 'rolled_back'
                   WHERE transaction_id = ? AND state = 'pending' AND undo_json = '[]'""",
                (self.transaction_id,),
            ).rowcount
            if changed != 1:
                raise PluginPublicationRecoveryError("Plugin publication rollback is incomplete")

    def remove(self) -> None:
        with closing(self.cache.get_db()) as db, db:
            db.execute(
                "DELETE FROM plugin_publication_recovery WHERE transaction_id = ? AND state != 'pending'",
                (self.transaction_id,),
            )

    def release_owner(self) -> None:
        with closing(self.cache.get_db()) as db, db:
            db.execute(
                "UPDATE plugin_publication_recovery SET owner = '' WHERE transaction_id = ? AND owner = ?",
                (self.transaction_id, _OWNER),
            )


def _pending_plugin(
    db: sqlite3.Connection, storage_key: str, plugin_id: str, excluding: str = "",
) -> bool:
    return db.execute(
        """SELECT 1 FROM plugin_publication_recovery
           WHERE storage_key = ? AND plugin_id = ? AND state = 'pending' AND transaction_id != ? LIMIT 1""",
        (storage_key, plugin_id, excluding),
    ).fetchone() is not None


def has_pending_plugin_publication(
    cache: CacheManager, storage: Path, plugin_id: str, *, excluding: str = "",
) -> bool:
    with closing(cache.get_read_db()) as db:
        return _pending_plugin(db, package_requirement_storage_key(storage), plugin_id, excluding)


def require_plugin_publication_clear(cache: CacheManager, storage: Path, plugin_id: str) -> None:
    try:
        pending = has_pending_plugin_publication(cache, storage, plugin_id)
    except (OSError, sqlite3.Error) as exc:
        raise PluginPublicationRecoveryError("Plugin publication status is temporarily unavailable") from exc
    if pending:
        raise PluginPublicationRecoveryError("Plugin publication is being recovered")


def has_unrecovered_plugin_publications(cache: CacheManager, storage: Path) -> bool:
    with closing(cache.get_read_db()) as db:
        return db.execute(
            """SELECT 1 FROM plugin_publication_recovery
               WHERE storage_key = ? AND state = 'pending' AND owner != ? LIMIT 1""",
            (package_requirement_storage_key(storage), _OWNER),
        ).fetchone() is not None


def mark_plugin_publication_committed(
    db: sqlite3.Connection, storage: Path, plugin_id: str, transaction_id: str,
) -> None:
    changed = db.execute(
        """UPDATE plugin_publication_recovery SET state = 'committed'
           WHERE storage_key = ? AND plugin_id = ? AND transaction_id = ? AND owner = ? AND state = 'pending'""",
        (package_requirement_storage_key(storage), plugin_id, transaction_id, _OWNER),
    ).rowcount
    if changed != 1:
        raise PluginPublicationRecoveryError("Plugin publication could not commit its journal")


def recover_plugin_publications(cache: CacheManager, storage: Path) -> tuple[int, int]:
    """Recover interrupted work from earlier instances of the packaged server."""
    if not _RECOVERY_PASS_LOCK.acquire(blocking=False):
        return 0, 0
    try:
        return _recover_plugin_publications(cache, storage)
    finally:
        _RECOVERY_PASS_LOCK.release()


def _recover_plugin_publications(cache: CacheManager, storage: Path) -> tuple[int, int]:
    from plugin_marketplace import is_safe_plugin_id
    from storage_uploads import recover_plugin_publication_files

    storage_key = package_requirement_storage_key(storage)
    with closing(cache.get_read_db()) as db:
        rows = db.execute(
            """SELECT transaction_id, plugin_id FROM plugin_publication_recovery
               WHERE storage_key = ? AND owner != ?""",
            (storage_key, _OWNER),
        ).fetchall()
    recovered = failed = 0
    for row in rows:
        transaction_id, plugin_id = row
        if not _TRANSACTION_ID.fullmatch(transaction_id) or not is_safe_plugin_id(plugin_id):
            _logger.error("Invalid plugin publication identity in the recovery journal")
            failed += 1
            continue
        try:
            recover_plugin_publication_files(
                storage, PluginPublicationJournal(cache, storage_key, plugin_id, transaction_id),
            )
        except (OSError, sqlite3.Error, PluginPublicationRecoveryError) as exc:
            _logger.warning("Plugin publication recovery deferred for %s: %s", plugin_id, exc)
            failed += 1
        else:
            recovered += 1
    return recovered, failed


class PluginPublicationRecoveryWorker(threading.Thread):
    """Recover durable plugin journals independently of scheduled maintenance."""

    def __init__(self, cache: CacheManager, storage: Path, *, poll_interval: float = 30):
        super().__init__(daemon=True, name="plugin-publication-recovery")
        self._cache = cache
        self._storage = storage
        self._poll_interval = poll_interval
        self._stop_event = threading.Event()

    def stop(self) -> None:
        self._stop_event.set()

    def run(self) -> None:
        while not self._stop_event.is_set():
            try:
                recovered, deferred = recover_plugin_publications(self._cache, self._storage)
                if recovered or deferred:
                    _logger.info("Plugin publication recovery: %d recovered, %d deferred", recovered, deferred)
            except (OSError, sqlite3.Error) as exc:
                _logger.warning("Plugin publication recovery deferred: %s", exc)
            self._stop_event.wait(self._poll_interval)
