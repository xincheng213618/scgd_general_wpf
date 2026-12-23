from __future__ import annotations

import errno
import hashlib
import json
import logging
import os
import re
import tempfile
import uuid
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any, Callable

from services.update_history import is_update_device_id


@dataclass(slots=True)
class FeedbackValidationError(ValueError):
    message: str


@dataclass(slots=True)
class FeedbackSaveResult:
    feedback_id: str
    feedback_dir: Path
    metadata: dict[str, Any]


UploadedFile = Any

_BEIJING_TIMEZONE = timezone(timedelta(hours=8), name="BJT")
_RESERVED_ATTACHMENT_NAMES = frozenset({"feedback.json", ".admin.json"})
_MACHINE_SLUG_PATTERN = re.compile(r"[^A-Za-z0-9_-]+")
_WINDOWS_DEVICE = re.compile(r"CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|(?:COM|LPT)[1-9¹²³]")


def _normalized_machine_slug(machine_name: str) -> str:
    normalized = _MACHINE_SLUG_PATTERN.sub("-", machine_name.strip()).strip("-_")
    return (normalized[:32] or "UNKNOWN").upper()


def _safe_machine_slug(machine_name: str) -> str:
    slug = _normalized_machine_slug(machine_name)
    # Older inboxes and download scripts treat timestamp-prefixed directories as
    # flat records. The label also has to work when a Linux share is read on Windows.
    if re.match(r"^\d{8}_\d{6}_", slug) or _WINDOWS_DEVICE.fullmatch(slug):
        return ("PC-" + slug)[:32]
    return slug


def _is_reserved_attachment_name(filename: str) -> bool:
    normalized = filename.casefold()
    return (
        normalized in _RESERVED_ATTACHMENT_NAMES
        or normalized.startswith(".admin.")
        or normalized.startswith("feedback.json.")
        or normalized.startswith(".feedback.json.")
        or _WINDOWS_DEVICE.fullmatch(filename.partition(".")[0].rstrip(" ").upper()) is not None
    )


def _optional_iso_timestamp(value: str, field_name: str) -> str:
    if not value:
        return ""
    try:
        parsed = datetime.fromisoformat(value.replace("Z", "+00:00"))
        if parsed.tzinfo is not None:
            return parsed.astimezone(timezone.utc).isoformat()
    except (ValueError, OverflowError) as exc:
        raise FeedbackValidationError(f"{field_name} must be an ISO 8601 timestamp") from exc
    raise FeedbackValidationError(f"{field_name} must include a timezone")


def build_feedback_id(now: datetime, *, message: str, user_name: str, machine_name: str) -> str:
    beijing_now = now.astimezone(_BEIJING_TIMEZONE)
    timestamp = beijing_now.strftime("%Y%m%d_%H%M%S")
    feedback_seed = f"{message}|{user_name}|{machine_name}|{now.isoformat()}|{uuid.uuid4().hex}"
    unique_suffix = hashlib.sha256(feedback_seed.encode()).hexdigest()[:12]
    return f"{timestamp}_BJT_{unique_suffix}"


def unique_output_path(directory: Path, filename: str) -> Path:
    candidate = directory / filename
    if not candidate.exists():
        return candidate

    stem = Path(filename).stem
    suffix = Path(filename).suffix
    index = 1
    while True:
        candidate = directory / f"{stem}-{index}{suffix}"
        if not candidate.exists():
            return candidate
        index += 1


def read_limited_form_value(
    form: Any,
    field_name: str,
    *,
    default: str = "",
    max_length: int,
) -> str:
    value = str(form.get(field_name, default) or default)
    if len(value) > max_length:
        raise FeedbackValidationError(f"{field_name} exceeds the maximum length")
    return value.strip()


def collect_uploaded_files(files: Any) -> list[UploadedFile]:
    return [
        file_item
        for key in files
        for file_item in files.getlist(key)
        if file_item and getattr(file_item, "filename", "")
    ]


def prepare_feedback_metadata(
    *,
    form: Any,
    remote_addr: str | None,
    max_feedback_field_length: int,
    hash_ip: Callable[[str | None], str],
    owner_user_id: int | None = None,
    owner_username: str = "",
    header_update_device_id: str | None = None,
) -> dict[str, Any]:
    message = read_limited_form_value(
        form,
        "message",
        max_length=max_feedback_field_length,
    )
    user_name = read_limited_form_value(
        form,
        "userName",
        max_length=max_feedback_field_length,
    )
    app_version = read_limited_form_value(
        form,
        "appVersion",
        max_length=max_feedback_field_length,
    )
    machine_info = read_limited_form_value(
        form,
        "machineInfo",
        max_length=max_feedback_field_length,
    )
    machine_name = read_limited_form_value(
        form,
        "machineName",
        max_length=255,
    )
    if not machine_name and " / " in machine_info:
        machine_name = machine_info.split(" / ", 1)[0].strip()[:255]
    client_submitted_at = _optional_iso_timestamp(
        read_limited_form_value(
            form,
            "clientSubmittedAt",
            max_length=100,
        ),
        "clientSubmittedAt",
    )
    diagnostics_collected_at = _optional_iso_timestamp(
        read_limited_form_value(
            form,
            "diagnosticsCollectedAt",
            max_length=100,
        ),
        "diagnosticsCollectedAt",
    )

    metadata: dict[str, Any] = {
        "message": message,
        "userName": user_name,
        "appVersion": app_version,
        "machineInfo": machine_info,
        "machineName": machine_name,
        "clientIp": hash_ip(remote_addr),
        "clientSubmittedAt": client_submitted_at or None,
        "diagnosticsCollectedAt": diagnostics_collected_at or None,
        "ownerUserId": owner_user_id if isinstance(owner_user_id, int) and owner_user_id > 0 else None,
        "ownerUsername": owner_username if owner_user_id else "",
        "files": [],
    }
    update_device_id = header_update_device_id if is_update_device_id(header_update_device_id) else form.get("updateDeviceId")
    if is_update_device_id(update_device_id):
        metadata["updateDeviceId"] = update_device_id
    return metadata


def assign_feedback_receipt(metadata: dict[str, Any]) -> None:
    now = datetime.now(timezone.utc)
    metadata.update(
        feedbackId=build_feedback_id(now, message=metadata["message"], user_name=metadata["userName"],
                                     machine_name=metadata["machineName"]),
        createdAt=now.isoformat(), serverReceivedAt=now.isoformat(), serverReceivedTimeZone="UTC",
    )


def _check_feedback_parents(machine_dir: Path) -> None:
    from services.feedback_admin import _is_link
    for ancestor in (machine_dir.parent, machine_dir):
        try:
            if _is_link(ancestor):
                raise FeedbackValidationError("Feedback storage cannot use a linked directory")
        except FileNotFoundError:
            pass


def feedback_destination(storage: Path, metadata: dict[str, Any]) -> Path:
    machine_dir = storage / "Feedback" / _safe_machine_slug(metadata["machineName"])
    _check_feedback_parents(machine_dir)
    # A completed chunked upload rechecks its original destination on retry. Only
    # reuse an older label for an existing record with the same server-assigned ID.
    previous = _normalized_machine_slug(metadata["machineName"])
    if previous != machine_dir.name and not (os.name == "nt" and _WINDOWS_DEVICE.fullmatch(previous)):
        from services.feedback_admin import _is_link, _read_json_object

        legacy = machine_dir.parent / previous / metadata["feedbackId"]
        legacy_metadata = legacy / "feedback.json"
        try:
            if not any(_is_link(path) for path in (legacy.parent, legacy, legacy_metadata)):
                record, _ = _read_json_object(legacy_metadata)
                identity = ("feedbackId", "machineName", "ownerUserId")
                if record and all(record.get(key) == metadata.get(key) for key in identity):
                    return legacy
        except (FileNotFoundError, NotADirectoryError):
            pass
    return machine_dir / metadata["feedbackId"]


def publish_feedback(payload: Path, destination: Path) -> None:
    """Publish a private payload, keeping any resumable state outside the inbox."""
    machine = destination.parent
    # Recheck after the potentially long attachment writes. Only rename on the same
    # filesystem; copying across a mount would expose the destination mid-write.
    _check_feedback_parents(machine)
    machine.parent.mkdir(exist_ok=True)
    if not machine.exists():
        # An empty top-level directory is itself a legacy feedback record. Publish
        # a new machine together with its first complete record in one rename.
        # This wrapper must be fresh: a resumable session also contains state.json.
        staging = payload.parent / "machine"
        staging.mkdir()
        payload = payload.rename(staging / destination.name)
        try:
            staging.rename(machine)
            return
        except OSError as exc:
            if exc.errno not in (errno.EEXIST, errno.ENOTEMPTY):
                raise
            # Another request published this machine first.
            _check_feedback_parents(machine)

    # POSIX rename may otherwise replace an existing empty historical directory.
    try:
        destination.lstat()
    except FileNotFoundError:
        payload.rename(destination)
    else:
        raise FileExistsError("Feedback directory already exists")


def attachment_name(filename: str, sanitize_filename: Callable[[str], str]) -> str:
    safe_name = sanitize_filename(filename)
    if (not safe_name or safe_name in {".", ".."} or safe_name.endswith((" ", "."))
            or any(ord(c) < 32 or c in "/\\:" for c in safe_name)
            or _is_reserved_attachment_name(safe_name)):
        raise FeedbackValidationError("Attachment filename is reserved")
    return safe_name


def save_feedback(
    storage: Path,
    *,
    form: Any,
    files: Any,
    remote_addr: str | None,
    max_feedback_files: int,
    max_feedback_field_length: int,
    sanitize_filename: Callable[[str], str],
    hash_ip: Callable[[str | None], str],
    owner_user_id: int | None = None,
    owner_username: str = "",
    header_update_device_id: str | None = None,
) -> FeedbackSaveResult:
    metadata = prepare_feedback_metadata(
        form=form, remote_addr=remote_addr, max_feedback_field_length=max_feedback_field_length,
        hash_ip=hash_ip, owner_user_id=owner_user_id, owner_username=owner_username,
        header_update_device_id=header_update_device_id,
    )
    uploaded_files = collect_uploaded_files(files)
    if len(uploaded_files) > max_feedback_files:
        raise FeedbackValidationError(f"A maximum of {max_feedback_files} files is allowed")
    if not metadata["message"] and not uploaded_files:
        raise FeedbackValidationError("Message or at least one file is required")
    assign_feedback_receipt(metadata)
    feedback_dir = feedback_destination(storage, metadata)
    attachments = [(item, attachment_name(item.filename, sanitize_filename)) for item in uploaded_files]
    storage.mkdir(parents=True, exist_ok=True)
    # A private sibling of Feedback is outside both supported inbox layouts. Cleanup
    # is scoped to this request and must not turn a committed receipt into a failure.
    with tempfile.TemporaryDirectory(dir=storage, prefix=".feedback-", ignore_cleanup_errors=True) as staging:
        payload = Path(staging) / "payload"
        payload.mkdir()
        for uploaded, safe_name in attachments:
            output_path = unique_output_path(payload, safe_name)
            uploaded.save(str(output_path))
            metadata["files"].append(output_path.name)
        write_feedback_json(payload / "feedback.json", metadata)
        publish_feedback(payload, feedback_dir)

    refresh_feedback_index(storage)
    return FeedbackSaveResult(metadata["feedbackId"], feedback_dir, metadata)


def write_feedback_json(metadata_path: Path, metadata: dict[str, Any]) -> None:
    temporary_path = metadata_path.with_name(f".{metadata_path.name}.{uuid.uuid4().hex}.tmp")
    encoded = (json.dumps(metadata, indent=2, ensure_ascii=False) + "\n").encode("utf-8")
    try:
        with temporary_path.open("xb") as metadata_file:
            metadata_file.write(encoded)
            metadata_file.flush()
            os.fsync(metadata_file.fileno())
        os.replace(temporary_path, metadata_path)
    finally:
        if temporary_path.exists():
            temporary_path.unlink()


def refresh_feedback_index(storage: Path) -> None:
    try:
        from services.feedback_admin import write_feedback_index
        write_feedback_index(storage)
    except OSError:
        logging.getLogger(__name__).warning("Feedback saved, but share index refresh failed", exc_info=True)

