from __future__ import annotations

import json
import os
import re
import stat
import threading
from collections import Counter
from copy import deepcopy
from dataclasses import dataclass
from itertools import islice
from pathlib import Path
from typing import Any, BinaryIO


DEFAULT_RETENTION_LIMIT = 500
MAX_CACHED_HISTORY_BYTES = 4 * 1024 * 1024
RELEASE_ID = re.compile(r"[A-Za-z0-9][A-Za-z0-9._-]{0,127}")


def _text(value: Any) -> str | None:
    if value is None:
        return None
    result = str(value).strip()
    return result or None


def _integer(value: Any) -> int | None:
    if isinstance(value, bool):
        return None
    try:
        return int(value)
    except (TypeError, ValueError):
        return None


def _filename(value: Any) -> str | None:
    text = _text(value)
    if not text:
        return None
    return text.replace("\\", "/").rstrip("/").rsplit("/", 1)[-1] or None


def _release_id(value: Any) -> str | None:
    if isinstance(value, str) and RELEASE_ID.fullmatch(value) and not value.endswith("."):
        return value
    return None


def _record_commit(record: dict[str, Any]) -> str | None:
    return _text(record.get("deployed_commit")) or _text(record.get("commit")) or _text(record.get("target_commit"))


def _retention_summary(value: Any) -> dict[str, Any] | None:
    if not isinstance(value, dict):
        return None
    allowed = (
        "status",
        "keep_records",
        "before_count",
        "after_count",
        "removed_count",
        "removed_successful",
        "removed_failed",
        "removed_bytes",
        "preserved_unclassified",
        "preserved_invalid",
    )
    result = {key: deepcopy(value[key]) for key in allowed if key in value}
    return result or None


def _failure_reason(error: Any) -> str | None:
    text = (_text(error) or "").lower()
    if not text:
        return None
    categories = (
        (("git", "commit", "repository", "branch", "bundle"), "source_control"),
        (("npm", "node", "vite", "tsc", "frontend"), "frontend_build"),
        (("test", "unittest", "pytest"), "tests"),
        (("health", "ready", "port", "service", "process", "runtime log"), "service_health"),
        (("backup", "sqlite", "database"), "backup"),
    )
    for terms, category in categories:
        if any(term in text for term in terms):
            return category
    return "deployment"


def _public_entry(record: dict[str, Any], sequence: int) -> dict[str, Any]:
    status = _text(record.get("status")) or "unknown"
    recovery = []
    if isinstance(record.get("recovery"), list):
        for item in record["recovery"]:
            value = _text(item)
            if value:
                recovery.append(value.split(":", 1)[0])

    return {
        "sequence": sequence,
        "timestamp": _text(record.get("timestamp")),
        "status": status,
        "source": _text(record.get("source")),
        "release_id": _release_id(record.get("release_id")),
        "previous_release_id": _release_id(record.get("previous_release_id")),
        "commit": _record_commit(record),
        "previous_commit": _text(record.get("previous_commit")),
        "backup_name": _filename(record.get("backup_path")),
        "frontend_build": _text(record.get("frontend_build")),
        "backend_targeted_tests": _text(record.get("backend_targeted_tests")),
        "health": _text(record.get("health")),
        "ready": record.get("ready") if isinstance(record.get("ready"), bool) else None,
        "runtime_log_verified": (
            record.get("runtime_log_verified")
            if isinstance(record.get("runtime_log_verified"), bool)
            else None
        ),
        "old_pid": _integer(record.get("old_pid")),
        "new_pid": _integer(record.get("new_pid")),
        "failure_reason": _failure_reason(record.get("error")) if status == "failed" else None,
        "recovery": recovery,
        "history_retention": _retention_summary(record.get("history_retention")),
        "backup_retention": _retention_summary(record.get("backup_retention")),
        "git_bundle_retention": _retention_summary(record.get("git_bundle_retention")),
    }


@dataclass(frozen=True)
class _HistorySnapshot:
    records: tuple[tuple[int, dict[str, Any]], ...]
    malformed: int
    retention_limit: int
    statuses: dict[str, int]
    sources: dict[str, int]


_EMPTY_SNAPSHOT = _HistorySnapshot((), 0, DEFAULT_RETENTION_LIMIT, {}, {})


def _read_history(stream: BinaryIO) -> _HistorySnapshot:
    malformed = 0
    records = []
    statuses: Counter[str] = Counter()
    sources: Counter[str] = Counter()
    for sequence, line in enumerate(stream, start=1):
        try:
            record = json.loads(line.decode("utf-8-sig" if sequence == 1 else "utf-8"))
        except (json.JSONDecodeError, UnicodeDecodeError):
            malformed += 1
            continue
        if not isinstance(record, dict):
            malformed += 1
            continue
        records.append((sequence, record))
        statuses[_text(record.get("status")) or "unknown"] += 1
        sources[_text(record.get("source")) or "legacy"] += 1

    latest_retention = records[-1][1].get("history_retention") if records else None
    keep_records = _integer(latest_retention.get("keep_records")) if isinstance(latest_retention, dict) else None
    return _HistorySnapshot(
        tuple(records), malformed, keep_records if keep_records and keep_records > 0 else DEFAULT_RETENTION_LIMIT,
        dict(sorted(statuses.items())), dict(sorted(sources.items())),
    )


def _file_signature(info: os.stat_result) -> tuple[int, int, int, int, int]:
    return info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns, info.st_ctime_ns


class DeploymentHistoryReader:
    """Keep one parsed history per application, checking the file on every read."""

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._key: tuple[Path, tuple[int, ...]] | None = None
        self._snapshot = _EMPTY_SNAPSHOT

    def read(self, history_path: Path) -> _HistorySnapshot:
        with self._lock:
            try:
                info = history_path.stat()
            except (FileNotFoundError, NotADirectoryError):
                info = None
            if info is None or not stat.S_ISREG(info.st_mode):
                self._key = None
                self._snapshot = _EMPTY_SNAPSHOT
                return _EMPTY_SNAPSHOT
            key = (history_path, _file_signature(info))
            if self._key == key:
                return self._snapshot

            # Check descriptor and path independently. Windows can report
            # different ctime conventions for stat() and fstat().
            self._key = None
            self._snapshot = _EMPTY_SNAPSHOT
            try:
                with history_path.open("rb") as stream:
                    opened = os.fstat(stream.fileno())
                    result = _read_history(stream)
                    final = os.fstat(stream.fileno())
            except (FileNotFoundError, NotADirectoryError):
                return _EMPTY_SNAPSHOT
            same_file = (
                not (info.st_ino and opened.st_ino)
                or (info.st_dev, info.st_ino) == (opened.st_dev, opened.st_ino)
            )
            try:
                current = history_path.stat()
            except (FileNotFoundError, NotADirectoryError):
                return result
            if (
                same_file and opened.st_size <= MAX_CACHED_HISTORY_BYTES
                and _file_signature(opened) == _file_signature(final)
                and key[1] == _file_signature(current)
            ):
                self._key = key
                self._snapshot = result
            return result


def query_deployment_history(
    storage_path: Path,
    *,
    status: str | None = None,
    source: str | None = None,
    commit: str | None = None,
    limit: int = 20,
    offset: int = 0,
    reader: DeploymentHistoryReader | None = None,
) -> dict[str, Any]:
    if not 1 <= limit <= 100:
        raise ValueError("limit must be between 1 and 100")
    if offset < 0:
        raise ValueError("offset must be zero or greater")

    history_path = Path(storage_path) / "web-deploy-history.jsonl"
    snapshot = (reader if reader is not None else DeploymentHistoryReader()).read(history_path)

    normalized_status = (_text(status) or "").lower()
    normalized_source = (_text(source) or "").lower()
    normalized_commit = (_text(commit) or "").lower()
    if normalized_status or normalized_source or normalized_commit:
        total = 0
        page = []
        for sequence, record in reversed(snapshot.records):
            if normalized_status and (_text(record.get("status")) or "unknown").lower() != normalized_status:
                continue
            if normalized_source and (_text(record.get("source")) or "legacy").lower() != normalized_source:
                continue
            if normalized_commit and normalized_commit not in (_record_commit(record) or "").lower():
                continue
            if offset <= total < offset + limit:
                page.append((sequence, record))
            total += 1
    else:
        total = len(snapshot.records)
        page = islice(reversed(snapshot.records), min(total, offset), min(total, offset + limit))
    return {
        "entries": [_public_entry(record, sequence) for sequence, record in page],
        "total": total,
        "limit": limit,
        "offset": offset,
        "summary": {
            "records": len(snapshot.records),
            "malformed_records": snapshot.malformed,
            "retention_limit": snapshot.retention_limit,
            "statuses": dict(snapshot.statuses),
            "sources": dict(snapshot.sources),
        },
    }
