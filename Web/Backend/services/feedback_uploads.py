"""Private resumable feedback. One ordered byte offset covers the attachment list."""
from __future__ import annotations

import hashlib
import json
import logging
import os
import re
import tempfile
import threading
import time
from pathlib import Path

from config_loader import MAX_FEEDBACK_FILES
from feedback_service import (
    FeedbackValidationError, assign_feedback_receipt, attachment_name, feedback_destination,
    publish_feedback, refresh_feedback_index, unique_output_path, write_feedback_json,
)
from services.feedback_admin import _is_link, _sha256, _valid_feedback_id

MAX_CHUNK = 4 * 1024 * 1024
MAX_MANIFEST = 256 * 1024
_RETENTION = 7 * 86400
_HEX = re.compile("[0-9a-f]{64}")
# Match the single-process threaded backend. Never hold a lock while receiving a request body.
_locks = [threading.Lock() for _ in range(64)]
_sweep_lock = threading.Lock()
_next_sweep = 0.0


class UploadError(Exception):
    def __init__(self, status, message):
        super().__init__(message)
        self.status = status


def _lock(directory: Path):
    return _locks[int(directory.name[:2], 16) % len(_locks)]


def _check_path(path: Path):
    try:
        if _is_link(path):
            raise FeedbackValidationError("Linked upload paths are not allowed")
    except FileNotFoundError:
        pass


def _restore_payload(directory: Path, feedback_id: str | None = None):
    """Undo an interrupted first-machine publication before resuming or expiring a session."""
    staging = directory / "machine"
    _check_path(staging)
    if not staging.is_dir():
        return
    payload = directory / "payload"
    _check_path(payload)
    # Inspect a single private child, never a path constructed from a stored ID.
    with os.scandir(staging) as entries:
        pending = next(entries, None)
        if pending is not None and (
            next(entries, None) is not None or payload.exists()
            or not re.fullmatch(r"[0-9]{8}_[0-9]{6}_BJT_[0-9a-f]{12}", pending.name)
            or (feedback_id is not None and pending.name != feedback_id)
            or not pending.is_dir(follow_symlinks=False)
        ):
            raise FeedbackValidationError("Invalid staged feedback")
    if pending is not None:
        path = Path(pending.path)
        _check_path(path)
        path.rename(payload)
    staging.rmdir()


def _expire(root: Path):
    """Only remove stale, private session files. Never follow links or touch published feedback."""
    global _next_sweep
    if time.monotonic() < _next_sweep or not _sweep_lock.acquire(blocking=False):
        return
    try:
        _next_sweep = time.monotonic() + 3600
        cutoff = time.time() - _RETENTION
        for directory in root.iterdir():
            if not _HEX.fullmatch(directory.name) or not _lock(directory).acquire(blocking=False):
                continue
            try:
                _check_path(directory)
                if not directory.is_dir() or directory.stat().st_mtime >= cutoff:
                    continue
                _restore_payload(directory)
                for folder in (directory / "payload", directory):
                    _check_path(folder)
                    if folder.is_dir():
                        for path in folder.iterdir():
                            if not _is_link(path) and path.is_file():
                                path.unlink()
                        folder.rmdir()
            except (OSError, FeedbackValidationError):
                logging.getLogger(__name__).warning("Could not expire a feedback upload")
            finally:
                _lock(directory).release()
    finally:
        _sweep_lock.release()


def _validate_files(files, sanitize_filename):
    if not isinstance(files, list) or not 1 <= len(files) <= MAX_FEEDBACK_FILES:
        raise FeedbackValidationError(f"Expected 1 to {MAX_FEEDBACK_FILES} files")
    result = []
    for item in files:
        if (not isinstance(item, dict) or not isinstance(item.get("name"), str)
                or len(item["name"]) > 255 or type(item.get("size")) is not int
                or not 0 <= item["size"] < 2**63 or not isinstance(item.get("sha256"), str)
                or not _HEX.fullmatch(item["sha256"])):
            raise FeedbackValidationError("Invalid attachment manifest")
        name = attachment_name(item["name"], sanitize_filename)
        if Path(name).name != name or getattr(os.path, "isreserved", lambda _: False)(name):
            raise FeedbackValidationError("Invalid attachment name")
        result.append({"name": name, "size": item["size"], "sha256": item["sha256"]})
    return result


def _status(state, *, complete=False):
    return {
        "offset": state["offset"], "total": state["total"], "complete": complete,
        "feedbackId": state["metadata"]["feedbackId"] if complete else None,
    }


def _append(directory, state, offset, data):
    if offset != state["offset"]:
        raise UploadError(409, "Refresh the confirmed offset")
    start = 0
    for item in state["files"]:
        end = start + item["size"]
        if offset < end:
            if offset + len(data) > end:
                raise FeedbackValidationError("Chunk exceeds attachment boundary")
            path = directory / "payload" / item["name"]
            _check_path(path)
            with path.open("r+b") as stream:
                if stream.seek(0, os.SEEK_END) < offset - start:
                    raise OSError("Missing confirmed bytes")
                # A previous process may have stopped between writing data and committing the offset.
                stream.seek(offset - start)
                stream.write(data)
                stream.truncate()
                stream.flush()
                os.fsync(stream.fileno())
            state["offset"] += len(data)
            write_feedback_json(directory / "state.json", state)
            return _status(state)
        start = end
    raise UploadError(409, "All bytes already received")


def _finish(storage, directory, state):
    if state["offset"] != state["total"]:
        raise UploadError(409, "Feedback upload is incomplete")
    payload = directory / "payload"
    metadata = state["metadata"]
    for item in state["files"]:
        path = payload / item["name"]
        _check_path(path)
        if path.stat().st_size != item["size"] or _sha256(path) != item["sha256"]:
            state["offset"] = 0
            write_feedback_json(directory / "state.json", state)
            raise UploadError(422, "Attachment checksum mismatch")
    if "feedbackId" not in metadata:
        assign_feedback_receipt(metadata)
        # Persist the destination before publication. Even a lost final response reuses this ID.
        write_feedback_json(directory / "state.json", state)
    destination = feedback_destination(storage, metadata)
    _check_path(directory)
    _check_path(payload)
    _check_path(payload / "feedback.json")
    write_feedback_json(payload / "feedback.json", metadata)
    publish_feedback(payload, destination)
    refresh_feedback_index(storage)
    return _status(state, complete=True)


def handle_upload(storage: Path, token: str, owner_id: int | None, *, manifest=None, metadata=None,
                  sanitize_filename=None, offset=None, data=None, require_existing=False, allow_text_only=False):
    if not _HEX.fullmatch(token):
        raise FeedbackValidationError("Invalid upload key")
    root = storage / ".feedback-uploads"
    _check_path(root)
    root.mkdir(parents=True, exist_ok=True)
    directory = root / hashlib.sha256(token.encode("ascii")).hexdigest()
    state_path = directory / "state.json"
    payload = directory / "payload"
    if manifest is not None:
        # The authenticated web form also needs a durable receipt after a lost text-only response.
        if allow_text_only and owner_id is not None and manifest.get("files") == []:
            if not metadata["message"]:
                raise FeedbackValidationError("Message or at least one file is required")
            files = []
        else:
            files = _validate_files(manifest.get("files"), sanitize_filename)
        fingerprint = hashlib.sha256(json.dumps(manifest, sort_keys=True).encode()).hexdigest()
        _expire(root)
    with _lock(directory):
        for path in (directory, state_path, payload):
            _check_path(path)
        if not state_path.is_file():
            if manifest is None:
                raise UploadError(404, "Upload not found")
            if require_existing:
                raise UploadError(410, "Feedback receipt expired")
            # Never reuse partially initialized files after an I/O failure.
            with tempfile.TemporaryDirectory(dir=root) as temp:
                staging = Path(temp) / "session"
                (staging / "payload").mkdir(parents=True)
                for item in files:
                    path = unique_output_path(staging / "payload", item["name"])
                    path.touch(exist_ok=False)
                    item["name"] = path.name
                    metadata["files"].append(path.name)
                state = {"metadata": metadata, "files": files, "fingerprint": fingerprint,
                         "offset": 0, "total": sum(item["size"] for item in files)}
                write_feedback_json(staging / "state.json", state)
                staging.rename(directory)
            return _status(state)

        state = json.loads(state_path.read_text("utf-8"))
        if state["metadata"]["ownerUserId"] != owner_id:
            raise UploadError(404, "Upload not found")
        if manifest is not None and state["fingerprint"] != fingerprint:
            raise UploadError(409, "Upload manifest changed")
        if "feedbackId" in state["metadata"]:
            feedback_id = state["metadata"]["feedbackId"]
            if not _valid_feedback_id(feedback_id):
                raise UploadError(410, "Feedback receipt unavailable")
            _restore_payload(directory, feedback_id)
            if not payload.exists():
                destination = feedback_destination(storage, state["metadata"])
                _check_path(destination)
                _check_path(destination / "feedback.json")
                if not (destination / "feedback.json").is_file():
                    raise UploadError(410, "Feedback receipt unavailable")
                return _status(state, complete=True)
        if manifest is not None:
            os.utime(directory)
            return _status(state)
        if data is not None:
            return _append(directory, state, offset, data)
        return _finish(storage, directory, state)
