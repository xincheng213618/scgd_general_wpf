"""Administrator-facing feedback inventory backed by the Feedback directory."""

from __future__ import annotations

import json
import hashlib
import html
import os
import re
import stat
import threading
import time
import uuid
from collections import Counter
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
from functools import cached_property
from pathlib import Path
from types import MappingProxyType
from typing import Any, Iterator, Literal, Mapping, Sequence
from urllib.parse import quote

from services.feedback_followup import RETEST_LIMIT, fixed_target, retest_for_target, retest_history, validate_retest
from services.feedback_queue import (
    FOCUS_FILTERS, FeedbackQueueFilters, FeedbackSearchText, focus_filters, group_descriptions,
    project_feedback_item, queue_breakdown,
)
from services.request_context import Actor
from services.update_history import MAX_MACHINE_LENGTH, is_update_device_id, normalize_update_timestamp


FEEDBACK_STATUSES = ("new", "in_progress", "resolved")
FEEDBACK_FILTERS = ("open", *FEEDBACK_STATUSES)
MAX_FEEDBACK_SELECTION = 500
_METADATA_NAME = "feedback.json"
_STATE_NAME = ".admin.json"
_MAX_JSON_BYTES = 1024 * 1024
_MAX_QUERY_LENGTH = 200
_write_lock = threading.Lock()


class FeedbackDeviceFilterForbidden(PermissionError):
    """Device association filters require access to the full inbox."""


class FeedbackInventoryUnavailable(OSError):
    """The feedback directory cannot be enumerated."""


def has_full_feedback_access(actor: Actor, session_user_id: Any = None) -> bool:
    if not actor.authenticated:
        return False
    if actor.is_admin or actor.auth_method == "basic":
        return True
    if not {"feedback:read", "feedback:manage"}.intersection(actor.scopes):
        return False
    if actor.auth_method == "bearer":
        return True
    if actor.auth_method != "session" or actor.role != "developer":
        return False
    try:
        return int(session_user_id) > 0
    except (ValueError, TypeError):
        return False


def can_manage_feedback(actor: Actor) -> bool:
    return (
        actor.is_admin or actor.auth_method == "basic" or "feedback:manage" in actor.scopes
        or (actor.auth_method == "bearer" and "admin:*" in actor.scopes)
    )


@dataclass(frozen=True)
class _FeedbackInventorySnapshot:
    records: tuple[Mapping[str, Any], ...]

    @cached_property
    def descriptions(self):
        return group_descriptions(self.records)

    @cached_property
    def _summary(self) -> dict[str, Any]:
        return _summarize_feedback(self.records)

    def copy_summary(self) -> dict[str, Any]:
        return {**self._summary, "status_counts": dict(self._summary["status_counts"])}

    @cached_property
    def device_counts(self) -> tuple[Counter[str], Counter[str]]:
        return _count_feedback_by_device(self.records)

    @cached_property
    def devices(self) -> dict[str, tuple[str | None, str | None]]:
        """One row per real ID, most recent receipt and most recent usable name independently."""
        devices = {}
        for record in self.records:  # Already ordered by receipt time and feedback ID, newest first.
            device_id = record.get("update_device_id")
            if not device_id:
                continue
            if device_id not in devices:
                received = _parse_timestamp(record["created_at"])
                # Use the same sortable UTC precision as the update history.
                timestamp = received.strftime("%Y-%m-%dT%H:%M:%S.%f0Z") if received else None
                devices[device_id] = (None, timestamp)
            name, timestamp = devices[device_id]
            candidate = record["machine_name"].strip()
            if not name and candidate and candidate.isprintable() and len(candidate) <= MAX_MACHINE_LENGTH:
                devices[device_id] = (candidate, timestamp)
        return devices


class FeedbackInventoryIndex:
    """Rebuildable, per-application read model; files remain authoritative."""
    def __init__(self, *, clock=time.monotonic, ttl_seconds=15):
        self._clock = clock
        self._ttl = ttl_seconds
        self._lock = threading.Lock()
        self._storage = None
        self._expires = 0
        self._snapshot = _FeedbackInventorySnapshot(())

    def invalidate(self):
        with self._lock:
            self._expires = 0
            self._storage = None
            self._snapshot = _FeedbackInventorySnapshot(())

    def snapshot(self, storage: Path, *, require_available: bool = False) -> _FeedbackInventorySnapshot:
        key = Path(storage).resolve()
        with self._lock:
            if key != self._storage or self._clock() >= self._expires:
                try:
                    records = _all_feedback(storage, require_available=True)
                except FeedbackInventoryUnavailable:
                    if require_available:
                        raise
                    return _FeedbackInventorySnapshot(())
                self._snapshot = _FeedbackInventorySnapshot(tuple(MappingProxyType(record) for record in records))
                self._storage = key
                self._expires = self._clock() + self._ttl
            elif require_available:
                root = _available_feedback_directory(storage)
                if root is None:
                    return _FeedbackInventorySnapshot(())
                # Open the directory to validate a warm cache without reading
                # every feedback record again.
                with os.scandir(root):
                    pass
            return self._snapshot


def _is_internal_name(filename: str) -> bool:
    normalized = filename.casefold()
    return (
        normalized in {_METADATA_NAME, _STATE_NAME}
        or normalized.startswith(".feedback.json.")
        or normalized.startswith(".admin.")
    )


def _utc_iso(timestamp: float) -> str:
    return datetime.fromtimestamp(timestamp, timezone.utc).isoformat()


def _parse_timestamp(value: str) -> datetime | None:
    try:
        try:
            parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
        except ValueError:
            # Older Python runtimes reject variable-width .NET fractions. Convert
            # the writer's fixed UTC form to the six digits datetime can retain.
            utc = normalize_update_timestamp(value, field="timestamp")
            parsed = datetime.fromisoformat(utc[:-2] + "+00:00")
        if parsed.tzinfo is None:
            parsed = parsed.replace(tzinfo=timezone.utc)
        return parsed.astimezone(timezone.utc)
    except (AttributeError, TypeError, ValueError, OverflowError):
        return None


def _bounded_text(value: Any, maximum: int = 4000) -> str:
    return value[:maximum] if isinstance(value, str) else ""


def _received_at(metadata: Mapping[str, Any], directory_name: str) -> str:
    # File timestamps change during copying, synchronization and status updates.
    for field in ("serverReceivedAt", "createdAt"):
        timestamp = _parse_timestamp(metadata.get(field))
        if timestamp is not None:
            return timestamp.isoformat()
    match = re.match(r"^(\d{8}_\d{6})(_BJT_)?", directory_name)
    if match:
        try:
            zone = timezone(timedelta(hours=8)) if match[2] else timezone.utc
            timestamp = datetime.strptime(match[1], "%Y%m%d_%H%M%S").replace(tzinfo=zone)
            return timestamp.astimezone(timezone.utc).isoformat()
        except (ValueError, OverflowError):
            pass
    return ""


def _read_json_object(path: Path) -> tuple[dict[str, Any] | None, bool]:
    try:
        info = path.lstat()
        if not stat.S_ISREG(info.st_mode) or info.st_size > _MAX_JSON_BYTES:
            return None, False
        with path.open(encoding="utf-8") as stream:
            value = json.load(stream)
        return (value, True) if isinstance(value, dict) else (None, False)
    except (OSError, ValueError, RecursionError):
        return None, False


def _feedback_root(storage: Path) -> Path:
    return Path(storage) / "Feedback"


def _valid_feedback_id(value: Any) -> bool:
    return isinstance(value, str) and value not in {".", ".."} and re.fullmatch(r"[A-Za-z0-9_.-]{1,128}", value) is not None


def _is_reparse_point(info: os.stat_result) -> bool:
    return bool(getattr(info, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT)


def _is_link(path: Path) -> bool:
    info = path.lstat()
    return stat.S_ISLNK(info.st_mode) or _is_reparse_point(info)


def _available_feedback_directory(storage: Path) -> Path | None:
    root = _feedback_root(storage)
    try:
        info = root.lstat()
        if not stat.S_ISDIR(info.st_mode) or _is_reparse_point(info):
            raise OSError("Feedback directory is unavailable")
    except FileNotFoundError:
        # A readable artifact root may have received no feedback yet.
        with os.scandir(storage):
            pass
        return None
    return root


def _child_directories(directory: Path) -> list[Path]:
    with os.scandir(directory) as children:
        return [
            Path(child.path)
            for child in children
            if child.is_dir(follow_symlinks=False)
            # Windows junctions can still report as directories.
            and (os.name != "nt" or not _is_reparse_point(child.stat(follow_symlinks=False)))
        ]


def _dated_feedback_record(directory: Path) -> bool:
    if not re.match(r"^\d{8}_\d{6}_", directory.name):
        return False
    try:
        info = (directory / _METADATA_NAME).lstat()
    except FileNotFoundError:
        return False
    return stat.S_ISREG(info.st_mode) and not _is_reparse_point(info)


def _feedback_directories(storage: Path, *, require_available: bool = False) -> list[Path]:
    """Read both historical flat records and machine/record directories, at most two levels."""
    try:
        root = _available_feedback_directory(storage)
        if root is None:
            return []
        result = []
        for parent in _child_directories(root):
            groups = _child_directories(parent)
            # Some historical machine slugs look like old flat IDs. A dated child with
            # feedback.json distinguishes these from a flat record's diagnostic folders.
            if (not groups or (parent / _METADATA_NAME).exists()
                    or (re.match(r"^\d{8}_\d{6}_", parent.name) and not any(map(_dated_feedback_record, groups)))):
                result.append(parent)
            else:
                result.extend(groups)
        return result
    except OSError as exc:
        if require_available:
            raise FeedbackInventoryUnavailable("Feedback directory is unavailable") from exc
        return []


def _feedback_identifier(metadata: Mapping[str, Any], directory_name: str) -> str:
    identifier = metadata.get("feedbackId")
    return identifier if _valid_feedback_id(identifier) else directory_name


def _locate_feedback(storage: Path, feedback_id: str) -> tuple[Path, tuple[dict[str, Any] | None, bool]]:
    if not _valid_feedback_id(feedback_id):
        raise FileNotFoundError("Feedback not found")
    match = None
    for directory in _feedback_directories(storage):
        metadata = _read_json_object(directory / _METADATA_NAME)
        if _feedback_identifier(metadata[0] or {}, directory.name) != feedback_id:
            continue
        if match is not None:
            raise FileNotFoundError("Feedback not found or identifier is ambiguous")
        match = (directory, metadata)
    if match is None:
        raise FileNotFoundError("Feedback not found or identifier is ambiguous")
    return match


def _owner_id(metadata: Mapping[str, Any] | None) -> int | None:
    owner_id = metadata.get("ownerUserId") if metadata is not None else None
    return owner_id if type(owner_id) is int and owner_id > 0 else None


def _sha256(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as stream:
        for chunk in iter(lambda: stream.read(1024 * 1024), b""):
            digest.update(chunk)
    return digest.hexdigest()


def _attachments(directory: Path, *, include_hashes: bool = False) -> list[dict[str, Any]]:
    items: list[dict[str, Any]] = []
    try:
        with os.scandir(directory) as entries:
            children = list(entries)
    except OSError:
        return items
    resolved_directory = None
    for child in children:
        if _is_internal_name(child.name):
            continue
        try:
            if not child.is_file(follow_symlinks=False):
                continue
            # A listing only needs the direct child's directory entry. Resolve the actual
            # destination for reparse points and before opening any file for hashing.
            info = child.stat(follow_symlinks=False)
            if not stat.S_ISREG(info.st_mode):
                continue
            if include_hashes or _is_reparse_point(info):
                path = Path(child.path)
                if resolved_directory is None:
                    resolved_directory = directory.resolve(strict=True)
                if path.resolve(strict=True).parent != resolved_directory:
                    continue
                info = path.lstat()
                if not stat.S_ISREG(info.st_mode):
                    continue
                if _is_reparse_point(info):
                    info = path.stat()
            item = {
                "name": child.name,
                "size_bytes": info.st_size,
                "modified_at": _utc_iso(info.st_mtime),
            }
            if include_hashes:
                item["sha256"] = _sha256(path)
        except OSError:
            continue
        items.append(item)
    return sorted(items, key=lambda item: item["name"].casefold())


def _record_from_directory(
    directory: Path, *, include_details: bool, include_hashes: bool = True,
    loaded_metadata: tuple[dict[str, Any] | None, bool] | None = None,
    loaded_state: tuple[dict[str, Any] | None, bool] | None = None,
) -> dict[str, Any]:
    state_path = directory / _STATE_NAME
    metadata, metadata_valid = loaded_metadata if loaded_metadata is not None else _read_json_object(directory / _METADATA_NAME)
    state, state_valid = loaded_state if loaded_state is not None else _read_json_object(state_path)
    metadata = metadata or {}
    state = state or {}
    status = state.get("status")
    if status not in FEEDBACK_STATUSES:
        status = "new"

    created_at = _received_at(metadata, directory.name)
    message = _bounded_text(metadata.get("message"))
    attachments = _attachments(directory, include_hashes=include_details and include_hashes)
    owner_user_id = _owner_id(metadata)
    machine_name = _bounded_text(metadata.get("machineName"), 255)
    if not machine_name:
        legacy_machine_info = _bounded_text(metadata.get("machineInfo"))
        machine_name = legacy_machine_info.split(" / ", 1)[0].strip() if " / " in legacy_machine_info else ""
    record: dict[str, Any] = {
        "feedback_id": _feedback_identifier(metadata, directory.name),
        "status": status,
        "created_at": created_at,
        "updated_at": _bounded_text(state.get("updatedAt"), 100) or None,
        "user_name": _bounded_text(metadata.get("userName")),
        "owner_user_id": owner_user_id,
        "owner_username": _bounded_text(metadata.get("ownerUsername"), 128),
        "ownership": "account" if owner_user_id is not None else "legacy_unbound",
        "machine_name": machine_name,
        "app_version": _bounded_text(metadata.get("appVersion")),
        "message_preview": message[:160],
        "attachment_count": len(attachments),
        "attachment_bytes": sum(item["size_bytes"] for item in attachments),
        "metadata_valid": metadata_valid,
        "state_valid": state_valid if loaded_state is not None or state_path.exists() else True,
    }
    update_device_id = metadata.get("updateDeviceId")
    if is_update_device_id(update_device_id):
        record["update_device_id"] = update_device_id
    if include_details:
        record.update({
            "message": message,
            "machine_info": _bounded_text(metadata.get("machineInfo")),
            "client_ip": _bounded_text(metadata.get("clientIp"), 200),
            "client_submitted_at": _bounded_text(metadata.get("clientSubmittedAt"), 100) or None,
            "diagnostics_collected_at": _bounded_text(metadata.get("diagnosticsCollectedAt"), 100) or None,
            "attachments": attachments,
        })
    else:
        # A damaged handling section must not appear verified or match an internal search.
        # Its independently readable status is still usable.
        try:
            _, handling = _parse_handling_state(state, record["state_valid"])
            handling_valid = True
        except OSError:
            handling = {}
            handling_valid = False
        try:
            retest = retest_for_target(retest_history(state), fixed_target(handling.get("fixed_version")),
                                       record.get("update_device_id"))
        except OSError:
            retest = "invalid"
        record["_search"] = FeedbackSearchText(
            message, tuple(file["name"] for file in attachments),
            _bounded_text(handling.get("conclusion")).strip(),
            _bounded_text(handling.get("fixed_version"), 100).strip(),
            _bounded_text(handling.get("verification")).strip(),
            _bounded_text(handling.get("actor_id"), 200).strip(),
            handling_valid, retest,
        )
    return record


def _record_sort_key(record: Mapping[str, Any]) -> tuple[datetime, str]:
    return (
        _parse_timestamp(record["created_at"]) or datetime.min.replace(tzinfo=timezone.utc),
        record["feedback_id"],
    )


def _inventory_rows(
    storage: Path, *, for_share_index: bool = False, require_available: bool = False,
) -> Iterator[tuple[Path, dict[str, Any]]]:
    directories = _feedback_directories(storage, require_available=require_available)

    def read(directory: Path) -> tuple[Path, dict[str, Any]]:
        return directory, _record_from_directory(directory, include_details=for_share_index, include_hashes=False)

    if len(directories) < 64:
        yield from map(read, directories)
        return

    # Overlap cold metadata reads without queuing a future for every record on a large share.
    # Each scan keeps the directory paired with its own row, including duplicate legacy IDs.
    with ThreadPoolExecutor(max_workers=4, thread_name_prefix="feedback-inventory") as pool:
        for start in range(0, len(directories), 128):
            yield from pool.map(read, directories[start:start + 128])


def _all_feedback(storage: Path, *, require_available: bool = False) -> list[dict[str, Any]]:
    records = [record for _, record in _inventory_rows(storage, require_available=require_available)]
    records.sort(key=_record_sort_key, reverse=True)
    return records


def write_feedback_index(storage: Path) -> Path:
    """Write a local share index; original feedback IDs and attachments stay intact."""
    root = _feedback_root(storage)
    if root.is_symlink() or not root.is_dir():
        raise FileNotFoundError("Feedback directory not found")
    with _write_lock:
        rows = []
        beijing = timezone(timedelta(hours=8))
        for directory, record in _inventory_rows(storage, for_share_index=True, require_available=True):
            sort_key = _record_sort_key(record)
            try:
                received = sort_key[0].astimezone(beijing).strftime("%Y-%m-%d %H:%M:%S") if record["created_at"] else "未知"
            except OverflowError:
                # A legacy UTC instant near year 9999 can exceed datetime's range in Beijing.
                received = sort_key[0].strftime("%Y-%m-%d %H:%M:%S UTC")
            relative = quote(directory.relative_to(root).as_posix())
            links = "<br>".join(
                f'<a href="{relative}/{quote(item["name"])}">{html.escape(item["name"])}</a>'
                for item in record["attachments"]
            )
            cells = "".join(f"<td>{html.escape(value)}</td>" for value in (
                received, record["machine_name"] or "未知机器", record["app_version"], record["feedback_id"],
            ))
            rows.append((sort_key, f"<tr>{cells}<td>{links}</td></tr>"))
        rows.sort(key=lambda row: row[0], reverse=True)
        document = ('<!doctype html><html lang="zh-CN"><meta charset="utf-8">'
                    '<meta name="viewport" content="width=device-width,initial-scale=1">'
                    '<title>ColorVision 反馈索引</title><style>'
                    'body{font:15px system-ui;margin:28px;color:#202b3b;background:#f6f8fb}'
                    'table{border-collapse:collapse;background:white;width:100%}'
                    'th,td{text-align:left;padding:12px;border-bottom:1px solid #dde3eb;vertical-align:top}'
                    'th{background:#e9eef5;position:sticky;top:0}a{color:#165ab6}'
                    '</style><h1>ColorVision 反馈索引</h1>'
                    '<p>按接收时间从新到旧排列（北京时间），不使用文件或目录修改时间。'
                    '可用 Ctrl+F 查找机器名；附件保持原目录。版本为客户端提交值。</p>'
                    '<table><thead><tr><th>接收时间（北京时间）</th><th>机器</th><th>提交版本</th>'
                    '<th>反馈编号</th><th>附件</th></tr></thead><tbody>'
                    + "".join(row for _, row in rows) + '</tbody></table></html>')
        target = root / "index.html"
        temporary = root / f".index.{uuid.uuid4().hex}.tmp"
        try:
            temporary.write_text(document, encoding="utf-8")
            os.replace(temporary, target)
        finally:
            temporary.unlink(missing_ok=True)
    return target


def _summarize_feedback(records: Sequence[Mapping[str, Any]]) -> dict[str, Any]:
    status_counts = dict.fromkeys(FEEDBACK_STATUSES, 0)
    attachment_count = attachment_bytes = invalid_metadata = invalid_state = 0
    for item in records:
        status_counts[item["status"]] += 1
        attachment_count += item["attachment_count"]
        attachment_bytes += item["attachment_bytes"]
        invalid_metadata += not item["metadata_valid"]
        invalid_state += not item["state_valid"]
    # The snapshot is sorted newest first, with unknown times last.
    oldest_open = next((item["created_at"] for item in reversed(records)
                        if item["status"] != "resolved" and item["created_at"]), None)
    return {
        "records": len(records),
        "status_counts": status_counts,
        "attachment_count": attachment_count,
        "attachment_bytes": attachment_bytes,
        "invalid_metadata": invalid_metadata,
        "invalid_state": invalid_state,
        "oldest_open_at": oldest_open,
    }


def _validate_pagination(limit: int, offset: int) -> None:
    if limit < 1 or limit > 100:
        raise ValueError("limit must be between 1 and 100")
    if offset < 0:
        raise ValueError("offset must be non-negative")


def query_account_feedback_devices(
    storage: Path, *, owner_user_id: int, inventory_index: FeedbackInventoryIndex | None, limit: int, offset: int,
    include_device_id: bool = False,
) -> dict[str, Any]:
    """Group one account's submissions. Only authorized admin queries opt into device IDs."""
    if type(owner_user_id) is not int or owner_user_id <= 0:
        raise ValueError("Database account required")
    _validate_pagination(limit, offset)
    records = (
        inventory_index.snapshot(storage, require_available=True).records
        if inventory_index is not None else _all_feedback(storage, require_available=True)
    )
    devices: dict[str, dict[str, Any]] = {}
    unidentified = 0
    # Inventory is newest first. Keep the latest observation and the original order per device.
    for item in records:
        if item["owner_user_id"] != owner_user_id:
            continue
        device_id = item.get("update_device_id")
        if device_id is None:
            unidentified += 1
            continue
        if device_id not in devices:
            devices[device_id] = {
                "machine_name": item["machine_name"],
                "app_version": item["app_version"],
                "latest_feedback_id": item["feedback_id"],
                "latest_at": item["created_at"],
                "feedback_count": 0,
            }
            if include_device_id:
                devices[device_id]["update_device_id"] = device_id
        devices[device_id]["feedback_count"] += 1
    return {
        "items": list(devices.values())[offset:offset + limit],
        "total": len(devices),
        "unidentified_count": unidentified,
        "limit": limit,
        "offset": offset,
    }


def query_feedback(
    storage: Path,
    *,
    status: str | None = None,
    query: str | None = None,
    limit: int = 20,
    offset: int = 0,
    owner_user_id: int | None = None,
    machine: str | None = None,
    device_id: str | None = None,
    device_ids: list[str] | None = None,
    legacy_machine: str | None = None,
    app_version: str | None = None,
    created_from: str | None = None,
    created_to: str | None = None,
    inventory_index: FeedbackInventoryIndex | None = None,
    view: Literal["page", "summary", "selection"] = "page",
    full_text: bool = False,
    queue: FeedbackQueueFilters | None = None,
) -> dict[str, Any]:
    if owner_user_id is not None and (device_id is not None or device_ids is not None or legacy_machine is not None or queue is not None):
        raise FeedbackDeviceFilterForbidden("Full feedback access required for device filters")
    if device_id is not None and not is_update_device_id(device_id):
        raise ValueError("device_id must be a complete lowercase update device ID")
    legacy_name = (legacy_machine or "").strip()
    if legacy_machine is not None and (
        not legacy_name or len(legacy_name) > MAX_MACHINE_LENGTH or not legacy_name.isprintable()
    ):
        raise ValueError(f"legacy_machine must contain 1 to {MAX_MACHINE_LENGTH} printable characters")
    if status and status not in FEEDBACK_FILTERS:
        raise ValueError("status must be open, new, in_progress, or resolved")
    normalized_query = (query or "").strip()
    if len(normalized_query) > _MAX_QUERY_LENGTH:
        raise ValueError(f"query must not exceed {_MAX_QUERY_LENGTH} characters")
    _validate_pagination(limit, offset)

    normalized_machine = (machine or "").strip()
    normalized_version = (app_version or "").strip()
    machine_limit = MAX_MACHINE_LENGTH if queue else _MAX_QUERY_LENGTH
    if queue and ((queue.exact_machine and not normalized_machine) or (queue.exact_version and not normalized_version)):
        raise ValueError("Exact matching requires a non-empty machine or version")
    if len(normalized_machine) > machine_limit:
        raise ValueError(f"machine must not exceed {machine_limit} characters")
    if len(normalized_version) > _MAX_QUERY_LENGTH:
        raise ValueError(f"app_version must not exceed {_MAX_QUERY_LENGTH} characters")
    from_timestamp = _parse_timestamp(created_from) if created_from else None
    to_timestamp = _parse_timestamp(created_to) if created_to else None
    if created_from and from_timestamp is None:
        raise ValueError("created_from must be an ISO 8601 timestamp")
    if created_to and to_timestamp is None:
        raise ValueError("created_to must be an ISO 8601 timestamp")
    if from_timestamp and to_timestamp and from_timestamp >= to_timestamp:
        raise ValueError("created_from must be earlier than created_to")

    enhanced = full_text or queue is not None
    snapshot = inventory_index.snapshot(storage, require_available=enhanced) if inventory_index is not None else None
    records = snapshot.records if snapshot is not None else _all_feedback(storage, require_available=enhanced)
    labels = _machine_display_names(storage) if queue and queue.show_display_names else {}
    descriptions = {}
    if queue:
        descriptions = snapshot.descriptions if snapshot else group_descriptions(records)
        source = queue.same_description
        if source is not None:
            if not _valid_feedback_id(source) or sum(item["feedback_id"] == source for item in records) != 1:
                raise ValueError("无法唯一定位原反馈，请刷新后重试")
            group = descriptions.get(source)
            records = [item for item in group.records if item["feedback_id"] != source] if group else []

    def display_name(item):
        return labels.get(item["machine_name"].strip().casefold(), "")

    if owner_user_id is not None:
        records = [item for item in records if item["owner_user_id"] == owner_user_id]
    if device_id is not None:
        records = [item for item in records if item.get("update_device_id") == device_id]
    if device_ids is not None:
        allowed_ids = set(device_ids)
        records = [item for item in records if item.get("update_device_id") in allowed_ids]
    if legacy_name:
        needle = legacy_name.casefold()
        records = [
            item for item in records
            if "update_device_id" not in item and item["machine_name"].strip().casefold() == needle
        ]
    if normalized_machine:
        needle = normalized_machine.casefold()
        if queue and queue.exact_machine:
            records = [item for item in records if needle == item["machine_name"].strip().casefold()]
        else:
            records = [item for item in records
                       if needle in item["machine_name"].casefold() or needle in display_name(item).casefold()]
    if normalized_version:
        if queue and queue.exact_version:
            records = [item for item in records if normalized_version == item["app_version"].strip()]
        else:
            needle = normalized_version.casefold()
            records = [item for item in records if needle in item["app_version"].casefold()]
    if from_timestamp or to_timestamp:
        filtered_by_time = []
        for item in records:
            timestamp = _parse_timestamp(item["created_at"])
            if timestamp is None:
                continue
            if from_timestamp and timestamp < from_timestamp:
                continue
            if to_timestamp and timestamp >= to_timestamp:
                continue
            filtered_by_time.append(item)
        records = filtered_by_time

    def matches_status(item):
        if status == "open":
            return item["status"] != "resolved"
        return not status or item["status"] == status

    search = normalized_query.casefold()
    if enhanced and search:
        records = [item for item in records if item["_search"].match(
            item, search, internal=queue is not None, display_name=display_name(item),
        )]

    if queue:
        now = datetime.now(timezone.utc)
        week_ago = now - timedelta(days=7)
        counts = dict.fromkeys(FOCUS_FILTERS, 0)
        focused = []
        for item in records:
            choices = tuple(focus_filters(item, week_ago, item["feedback_id"] in descriptions))
            if view == "page" and matches_status(item):
                for choice in choices:
                    counts[choice] += 1
            if not queue.focus or queue.focus in choices:
                focused.append(item)
        if queue.focus:
            records = focused

    summary = None
    if view != "selection":
        summary = (
            snapshot.copy_summary() if snapshot is not None and records is snapshot.records
            else _summarize_feedback(records)
        )
    if view == "summary":
        return {"summary": summary}

    filtered = [item for item in records if matches_status(item)] if status else records
    if search and not enhanced:
        filtered = [
            item for item in filtered
            if search in "\n".join((
                item["feedback_id"],
                item["user_name"],
                item["app_version"],
                item["message_preview"],
            )).casefold()
        ]
    if view == "selection":
        return {"feedback_ids": [item["feedback_id"] for item in filtered[:MAX_FEEDBACK_SELECTION]], "total": len(filtered)}

    extras = {}
    if queue:
        extras = {"focus_counts": counts, "breakdown": queue_breakdown(filtered, labels, now)}
        if queue.sort == "oldest":
            # Ascending receipt time must still leave undated legacy submissions at the end.
            filtered = sorted(filtered, key=lambda item: (not item["created_at"], _record_sort_key(item)))
        elif queue.sort == "largest":
            filtered = sorted(filtered, key=lambda item: item["attachment_bytes"], reverse=True)
    items = [project_feedback_item(item, search if enhanced else "", internal=queue is not None,
                                   display_name=display_name(item), same_description=descriptions.get(item["feedback_id"]))
             for item in filtered[offset:offset + limit]]
    if owner_user_id is not None:
        for item in items:
            item.pop("update_device_id", None)
    return {
        "items": items,
        "total": len(filtered),
        "limit": limit,
        "offset": offset,
        "summary": summary,
        **extras,
    }


def _count_feedback_by_device(records: Sequence[Mapping[str, Any]]) -> tuple[Counter[str], Counter[str]]:
    exact_counts: Counter[str] = Counter()
    legacy_counts: Counter[str] = Counter()
    for item in records:
        device_id = item.get("update_device_id")
        if device_id is not None:
            exact_counts[device_id] += 1
        elif name := item["machine_name"].strip().casefold():
            legacy_counts[name] += 1
    return exact_counts, legacy_counts


class MachineNameConflict(Exception):
    """The shared Markdown file cannot be safely changed from this snapshot."""


@dataclass
class _MachineNameTable:
    path: Path
    original: bytes
    lines: list[str]
    rows: dict[str, tuple[int, str]]
    end: int
    malformed: bool


_MAX_NOTES_BYTES = 1024 * 1024
_MACHINE_HEADER = ["机器名", "客户", "远程软件", "远程设备代码", "备注", "信息记录日期", "设备显示名"]


def _read_machine_table(storage: Path) -> _MachineNameTable:
    """Keep the original bytes, including BOM and line endings. Only the last cell is public to this view."""
    root = _available_feedback_directory(storage)
    if root is None:
        raise FileNotFoundError()
    path = root / "机器备注.md"
    info = path.lstat()
    if not stat.S_ISREG(info.st_mode) or _is_reparse_point(info) or info.st_size > _MAX_NOTES_BYTES:
        raise OSError("Machine notes unavailable")
    original = path.read_bytes()
    lines = original.decode("utf-8").splitlines(keepends=True)

    def cells(line: str) -> list[str]:
        line = line.lstrip("\ufeff").strip()
        if not line.startswith("|") or not line.endswith("|"):
            return []
        return [cell.strip() for cell in line[1:-1].split("|")]

    headers = [i for i, line in enumerate(lines) if cells(line) == _MACHINE_HEADER]
    if len(headers) != 1 or headers[0] + 1 >= len(lines):
        raise MachineNameConflict("请检查机器备注表的表头和设备显示名列")
    separator = cells(lines[headers[0] + 1])
    if len(separator) != len(_MACHINE_HEADER) or not all(re.fullmatch(r":?-{3,}:?", cell) for cell in separator):
        raise MachineNameConflict("请检查机器备注表的分隔行")

    rows: dict[str, tuple[int, str]] = {}
    malformed = False
    end = headers[0] + 2
    while end < len(lines) and lines[end].lstrip().startswith("|"):
        row = cells(lines[end])
        if len(row) != len(_MACHINE_HEADER) or not row[0]:
            malformed = True
        else:
            key, label = row[0].casefold(), row[-1]
            if key in rows or len(label) > 80 or not label.isprintable():
                rows[key] = (-1, "")
            else:
                rows[key] = (end, label)
        end += 1
    return _MachineNameTable(path, original, lines, rows, end, malformed)


def _machine_display_names(storage: Path) -> dict[str, str]:
    try:
        table = _read_machine_table(storage)
    except (OSError, UnicodeError, MachineNameConflict):
        return {}
    return {key: label for key, (_, label) in table.rows.items() if label}


def update_machine_display_name(storage: Path, machine: str, payload: Any) -> dict:
    if not isinstance(payload, dict) or set(payload) != {"machineName", "previousDisplayName", "displayName"}:
        raise ValueError("请提供机器名、原显示名和新显示名")
    if not machine or machine != payload["machineName"]:
        raise MachineNameConflict("设备的机器名已变化，请刷新页面后核对")
    label = payload["displayName"]
    if (not isinstance(label, str) or not label.strip() or len(label) > 80 or not label.isprintable()
            or any(c in label for c in "|<>[]\\")):
        raise ValueError("请输入 1 至 80 个可打印字符，不支持竖线、尖括号、方括号或反斜杠")
    label = label.strip()
    with _write_lock:
        table = _read_machine_table(storage)
        index, current = table.rows.get(machine.strip().casefold(), (None, ""))
        if index == -1 or table.malformed:
            raise MachineNameConflict("机器备注表中有重复机器名或格式异常，请核对原表")
        if (current or None) != payload["previousDisplayName"]:
            raise MachineNameConflict("显示名已被其他人修改，请核对最新名称后再保存")
        if current == label:
            return {"changed": False, "machineDisplayName": current}
        if index is None:
            if not re.fullmatch(r"[\w. -]+", machine) or len(machine) > MAX_MACHINE_LENGTH:
                raise ValueError("机器名含不支持的字符，无法添加到备注表")
            last = table.lines[table.end - 1]
            newline = "\r\n" if last.endswith("\r\n") else "\n"
            if not last.endswith("\n"):
                table.lines[table.end - 1] += newline
            table.lines.insert(table.end, f"| {machine} |  |  |  |  |  | {label} |{newline}")
        else:
            prefix, _, suffix = table.lines[index].rsplit("|", 2)
            table.lines[index] = f"{prefix}| {label} |{suffix}"

        encoded = "".join(table.lines).encode("utf-8")
        if len(encoded) > _MAX_NOTES_BYTES:
            raise ValueError("机器备注文件超过大小限制")
        temporary = table.path.with_name(f".machine-names.{uuid.uuid4().hex}.tmp")
        try:
            with temporary.open("xb") as stream:
                stream.write(encoded)
                stream.flush()
                os.fsync(stream.fileno())
            if _is_link(table.path) or table.path.read_bytes() != table.original:
                raise MachineNameConflict("机器备注文件刚被修改，请刷新核对后重试")
            os.replace(temporary, table.path)
        finally:
            temporary.unlink(missing_ok=True)
    return {"changed": True, "machineDisplayName": label}


@dataclass(frozen=True)
class FeedbackDeviceDirectory:
    inventory: _FeedbackInventorySnapshot
    display_names: dict[str, str]

    @classmethod
    def read(cls, storage: Path, index: FeedbackInventoryIndex):
        return cls(index.snapshot(storage, require_available=True), _machine_display_names(storage))

    def summary(self, device_id: str, machine: str | None) -> dict[str, int | str]:
        exact, legacy = self.inventory.device_counts
        name = (machine or "").strip().casefold()
        result: dict[str, int | str] = {"count": exact[device_id], "legacyCount": legacy[name]}
        if label := self.display_names.get(name):
            result["machineDisplayName"] = label
        return result

    def legacy_page(
        self, machine: str, page: int, page_size: int, candidates: Mapping[str, int] | None = None,
    ) -> dict:
        """A single matching overview row already links to this history, regardless of its age."""
        _, counts = self.inventory.device_counts
        groups = {}
        needle = machine.casefold()
        for row in self.inventory.records:
            if row.get("update_device_id"):
                continue
            name = row["machine_name"].strip()
            key = name.casefold()
            if not name or key in groups or len(name) > MAX_MACHINE_LENGTH or not name.isprintable():
                continue
            matches = candidates.get(key, 0) if candidates is not None else None
            if matches == 1:
                continue
            label = self.display_names.get(key)
            if needle in key or needle in (label or "").casefold():
                groups[key] = {"machineName": name, "machineDisplayName": label, "count": counts[key],
                               "lastFeedbackAt": row["created_at"] or None}
                if matches is not None:
                    groups[key]["candidateCount"] = matches
        offset = (page - 1) * page_size
        return {"items": list(groups.values())[offset:offset + page_size], "total": len(groups),
                "page": page, "pageSize": page_size}


def summarize_feedback_by_device(
    storage: Path, device_names: Mapping[str, str | None], inventory_index: FeedbackInventoryIndex | None = None,
) -> dict[str, dict[str, int | str]]:
    if not device_names:
        return {}
    directory = FeedbackDeviceDirectory.read(storage, inventory_index or FeedbackInventoryIndex())
    return {device_id: directory.summary(device_id, name) for device_id, name in device_names.items()}


def get_feedback_detail(
    storage: Path,
    feedback_id: str,
    *,
    owner_user_id: int | None = None,
    include_hashes: bool = True,
) -> dict[str, Any]:
    directory, metadata = _locate_feedback(storage, feedback_id)
    if owner_user_id is not None and _owner_id(metadata[0]) != owner_user_id:
        raise FileNotFoundError("Feedback not found")
    detail = _record_from_directory(
        directory, include_details=True, include_hashes=include_hashes, loaded_metadata=metadata,
    )
    if owner_user_id is not None:
        detail.pop("update_device_id", None)
    return detail


def resolve_feedback_attachment(
    storage: Path,
    feedback_id: str,
    filename: str,
    *,
    owner_user_id: int | None = None,
) -> Path:
    directory, metadata = _locate_feedback(storage, feedback_id)
    if owner_user_id is not None and _owner_id(metadata[0]) != owner_user_id:
        raise FileNotFoundError("Attachment not found")
    return _attachment_path(directory, filename)


def diagnostic_attachment_source(storage: Path, feedback_id: str, filename: str) -> tuple[Path, str | None]:
    """Bind a privileged comparison to the device in the same exact, unambiguous record."""
    directory, (metadata, _) = _locate_feedback(storage, feedback_id)
    device_id = (metadata or {}).get("updateDeviceId")
    return _attachment_path(directory, filename), device_id if is_update_device_id(device_id) else None


def _attachment_path(directory: Path, filename: str) -> Path:
    if (
        not isinstance(filename, str)
        or not filename
        or Path(filename).name != filename
        or _is_internal_name(filename)
    ):
        raise FileNotFoundError("Attachment not found")
    target = directory / filename
    try:
        if target.is_symlink() or not target.is_file():
            raise FileNotFoundError("Attachment not found")
        if target.resolve(strict=True).parent != directory.resolve(strict=True):
            raise FileNotFoundError("Attachment not found")
    except OSError as exc:
        raise FileNotFoundError("Attachment not found") from exc
    return target


def validate_feedback_status_payload(payload: Any) -> str:
    if not isinstance(payload, dict) or set(payload) != {"status"}:
        raise ValueError("request body must contain only status")
    status = payload["status"]
    if status not in FEEDBACK_STATUSES:
        raise ValueError("status must be new, in_progress, or resolved")
    return status


def update_feedback_status(storage: Path, feedback_id: str, status: str) -> dict[str, Any]:
    if status not in FEEDBACK_STATUSES:
        raise ValueError("status must be new, in_progress, or resolved")
    directory, metadata = _locate_feedback(storage, feedback_id)
    result = _update_directory_status(directory, feedback_id, status)
    # Status changes must not read potentially hundreds of MiB of diagnostic attachments.
    return {**_record_from_directory(
        directory, include_details=True, include_hashes=False, loaded_metadata=metadata,
    ), **result}


def _update_directory_status(directory: Path, feedback_id: str, status: str) -> dict[str, Any]:
    state_path = directory / _STATE_NAME
    with _write_lock:
        previous, valid = _read_json_object(state_path)
        if state_path.exists() and not valid:
            raise OSError("Unable to read feedback management state")
        previous = previous or {}
        before = previous.get("status")
        if before not in FEEDBACK_STATUSES:
            before = "new"
        if before == status:
            return {"feedback_id": feedback_id, "changed": False, "before": before,
                    "status": status, "updated_at": _bounded_text(previous.get("updatedAt"), 100) or None}
        state = {**previous, "status": status, "updatedAt": datetime.now(timezone.utc).isoformat()}
        _replace_admin_state(directory, state)
    return {"feedback_id": feedback_id, "changed": True, "before": before,
            "status": status, "updated_at": state["updatedAt"]}


class FeedbackHandlingConflict(Exception):
    """The operator edited an older handling revision."""


def _replace_admin_state(directory: Path, state: dict) -> None:
    """All three edits share a lock and must leave the sidecar readable."""
    encoded = (json.dumps(state, ensure_ascii=False, indent=2) + "\n").encode("utf-8")
    if len(encoded) > _MAX_JSON_BYTES:
        raise OSError("Feedback management record exceeds the read limit")
    temporary = directory / f"{_STATE_NAME}.{uuid.uuid4().hex}.tmp"
    try:
        with temporary.open("xb") as stream:
            stream.write(encoded)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temporary, directory / _STATE_NAME)
    finally:
        if temporary.exists():
            temporary.unlink()


_HANDLING_LIMITS = {"conclusion": 4000, "fixed_version": 100, "verification": 4000}


def validate_feedback_handling_payload(payload: Any) -> dict[str, Any]:
    if not isinstance(payload, dict) or set(payload) != {*_HANDLING_LIMITS, "revision"}:
        raise ValueError("request body must contain conclusion, fixed_version, verification and revision")
    if type(payload["revision"]) is not int or payload["revision"] < 0:
        raise ValueError("revision must be a non-negative integer")
    result = {"revision": payload["revision"]}
    for field, maximum in _HANDLING_LIMITS.items():
        value = payload[field]
        if not isinstance(value, str) or len(value) > maximum:
            raise ValueError(f"{field} must be text of at most {maximum} characters")
        result[field] = value.strip()
    return result


def _valid_handling_entry(entry: Any) -> bool:
    return (
        isinstance(entry, dict) and type(entry.get("revision")) is int and entry["revision"] >= 0
        and all(isinstance(entry.get(field), str) for field in _HANDLING_LIMITS)
        and all(isinstance(entry.get(field, ""), str) for field in ("actor_type", "actor_id"))
        and (entry.get("updated_at") is None or isinstance(entry["updated_at"], str))
    )


def _parse_handling_state(state: dict[str, Any] | None, valid: bool) -> tuple[dict[str, Any], dict[str, Any]]:
    if not valid:
        raise OSError("Unable to read feedback management state")
    state = state or {}
    handling = state.get("handling")
    if handling is None:
        handling = {**dict.fromkeys(_HANDLING_LIMITS, ""), "revision": 0,
                    "updated_at": None, "actor_type": "", "actor_id": "", "history": []}
    if (not _valid_handling_entry(handling) or not isinstance(handling.get("history"), list)
            or not all(_valid_handling_entry(entry) for entry in handling["history"])):
        raise OSError("Unable to read feedback handling record")
    return state, handling


def _handling_state(directory: Path) -> tuple[dict[str, Any], dict[str, Any]]:
    path = directory / _STATE_NAME
    state, valid = _read_json_object(path)
    return _parse_handling_state(state, valid if path.exists() else True)


def get_feedback_handling(storage: Path, feedback_id: str) -> dict[str, Any]:
    directory, _ = _locate_feedback(storage, feedback_id)
    _, handling = _handling_state(directory)
    return {"feedback_id": feedback_id, **handling}


def get_feedback_drawer(storage: Path, feedback_id: str) -> tuple[dict[str, Any], dict[str, Any] | None]:
    """Read both drawer sections from the same live feedback record."""
    directory, metadata = _locate_feedback(storage, feedback_id)
    state_path = directory / _STATE_NAME
    state, valid = _read_json_object(state_path)
    if not valid:
        try:
            state_path.stat()
        except FileNotFoundError:
            valid = True
        except OSError:
            pass
    detail = _record_from_directory(
        directory, include_details=True, include_hashes=False,
        loaded_metadata=metadata, loaded_state=(state, valid),
    )
    try:
        _, handling = _parse_handling_state(state, valid)
    except OSError:
        return detail, None
    return detail, {"feedback_id": feedback_id, **handling}


def update_feedback_handling(
    storage: Path, feedback_id: str, payload: Any, *, actor_type: str, actor_id: str,
) -> dict[str, Any]:
    values = validate_feedback_handling_payload(payload)
    directory, _ = _locate_feedback(storage, feedback_id)
    with _write_lock:
        state, previous = _handling_state(directory)
        if previous["revision"] != values["revision"]:
            raise FeedbackHandlingConflict()
        if all(previous.get(field, "") == values[field] for field in _HANDLING_LIMITS):
            return {"feedback_id": feedback_id, **previous, "changed": False}
        entry = {**values, "revision": previous["revision"] + 1,
                 "updated_at": datetime.now(timezone.utc).isoformat(),
                 "actor_type": actor_type[:100], "actor_id": actor_id[:200]}
        # Bound the sidecar size; the UI explicitly labels the retained history window.
        handling = {**entry, "history": [entry, *previous["history"]][:20]}
        state["handling"] = handling
        _replace_admin_state(directory, state)
    return {"feedback_id": feedback_id, **handling, "changed": True}


def feedback_followup_rows(storage: Path, inventory_index: FeedbackInventoryIndex | None, *, summary: bool) -> list[dict]:
    """Only uniquely addressable records with an unambiguous version enter the release list."""
    records = (inventory_index.snapshot(storage, require_available=True).records
               if inventory_index is not None else _all_feedback(storage, require_available=True))
    ids = Counter(row["feedback_id"] for row in records)
    names = {} if summary else _machine_display_names(storage)
    rows = []
    for row in records:
        search = row["_search"]
        target = fixed_target(search.fixed_version)
        if not target or not search.handling_valid or not row["metadata_valid"] or ids[row["feedback_id"]] != 1:
            continue
        item = {"created_at": row["created_at"], "device_id": row.get("update_device_id"),
                "target": target, "retest": search.retest}
        if not summary:
            item.update(feedback_id=row["feedback_id"], status=row["status"], machine_name=row["machine_name"],
                        display_name=names.get(row["machine_name"].strip().casefold(), ""), message_preview=row["message_preview"])
        rows.append(item)
    return rows


def _followup_source(storage: Path, feedback_id: str) -> tuple[Path, dict, str | None]:
    directory, (metadata, valid) = _locate_feedback(storage, feedback_id)
    if not valid or metadata is None:
        raise OSError("Unreadable feedback metadata")
    device_id = metadata.get("updateDeviceId")
    return directory, metadata, device_id if is_update_device_id(device_id) else None


def feedback_followup_record(storage: Path, feedback_id: str) -> dict:
    directory, metadata, device_id = _followup_source(storage, feedback_id)
    state, handling = _handling_state(directory)
    history = retest_history(state)
    return {
        "feedback_id": feedback_id, "created_at": _received_at(metadata, directory.name),
        "device_id": device_id, "fixed_version": handling["fixed_version"],
        "handling_revision": handling["revision"], "revision": history[0]["revision"] if history else 0,
        "history": history,
    }


def record_feedback_retest(storage: Path, feedback_id: str, payload: Any, *, actor: Actor) -> dict:
    values = validate_retest(payload)
    expected_handling = values.pop("handling_revision")
    directory, _, device_id = _followup_source(storage, feedback_id)
    with _write_lock:
        state, handling = _handling_state(directory)
        history = retest_history(state)
        revision = history[0]["revision"] if history else 0
        if (values["device_id"] != device_id or values["revision"] != revision
                or expected_handling != handling["revision"]):
            raise FeedbackHandlingConflict()
        entry = {
            **values, "revision": revision + 1, "recorded_at": datetime.now(timezone.utc).isoformat(),
            "actor_type": actor.actor_type[:100], "actor_id": actor.actor_id[:200],
        }
        state["retests"] = [entry, *history][:RETEST_LIMIT]
        _replace_admin_state(directory, state)
    return {"feedback_id": feedback_id, "entry": entry}


def validate_feedback_bulk_status_payload(payload: Any) -> tuple[list[str], str]:
    if not isinstance(payload, dict) or set(payload) != {"feedback_ids", "status"}:
        raise ValueError("request body must contain only feedback_ids and status")
    status = validate_feedback_status_payload({"status": payload["status"]})
    identifiers = payload["feedback_ids"]
    if not isinstance(identifiers, list) or not 1 <= len(identifiers) <= MAX_FEEDBACK_SELECTION:
        raise ValueError(f"feedback_ids must contain between 1 and {MAX_FEEDBACK_SELECTION} identifiers")
    if any(not _valid_feedback_id(identifier) for identifier in identifiers):
        raise ValueError("feedback_ids contains an invalid identifier")
    if len(set(identifiers)) != len(identifiers):
        raise ValueError("feedback_ids must not contain duplicates")
    return identifiers, status


def update_feedback_statuses(storage: Path, feedback_ids: list[str], status: str) -> dict[str, Any]:
    """Update an explicit selection; new arrivals are never included implicitly."""
    validate_feedback_bulk_status_payload({"feedback_ids": feedback_ids, "status": status})
    directories: dict[str, list[Path]] = {}
    for directory in _feedback_directories(storage):
        metadata, _ = _read_json_object(directory / _METADATA_NAME)
        identifier = _feedback_identifier(metadata or {}, directory.name)
        directories.setdefault(identifier, []).append(directory)
    results = []
    for identifier in feedback_ids:
        matches = directories.get(identifier, [])
        if len(matches) != 1:
            results.append({"feedback_id": identifier, "error": "Feedback not found or identifier is ambiguous"})
            continue
        try:
            results.append(_update_directory_status(matches[0], identifier, status))
        except OSError:
            results.append({"feedback_id": identifier, "error": "Unable to persist feedback status"})
    return {
        "results": results,
        "changed": sum(bool(item.get("changed")) for item in results),
        "unchanged": sum(item.get("changed") is False for item in results),
        "failed": sum("error" in item for item in results),
    }
