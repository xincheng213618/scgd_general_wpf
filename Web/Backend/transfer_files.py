from __future__ import annotations

import hashlib
import json
import os
import re
import threading
import time
from collections.abc import Iterator
from dataclasses import asdict, dataclass, field, replace
from datetime import datetime, timezone
from pathlib import Path
from typing import IO, Any
from urllib.parse import quote
from uuid import uuid4
from weakref import WeakValueDictionary

DEFAULT_TRANSFER_UPLOAD_DIR = "Transfer"
ANONYMOUS_TRANSFER_OWNER_TYPE = "anonymous_transfer"
DEFAULT_ANONYMOUS_TRANSFER_MAX_BYTES = 2 * 1024 * 1024 * 1024
TRANSFER_FILE_SCOPE = "file:transfer"
TRANSFER_CHUNK_SIZE = 1024 * 1024
TRANSFER_PART_SIZES = (1 << 20, 4 << 20, 8 << 20)
TRANSFER_MAX_PART_SIZE = max(TRANSFER_PART_SIZES)
TRANSFER_PARALLEL_PARTS = 4
TRANSFER_UPLOAD_SESSION_DIR = ".transfer_uploads"
TRANSFER_SHARE_DIR = ".transfer_shares"
ANONYMOUS_TRANSFER_FILE_TTL_SECONDS = 24 * 60 * 60
TRANSFER_UPLOAD_SESSION_TTL_SECONDS = 7 * 24 * 60 * 60
TRANSFER_UPLOAD_COMPLETED_TTL_SECONDS = 24 * 60 * 60
SHA256_PATTERN = re.compile(r"^[0-9a-f]{64}$")
TRANSFER_UPLOAD_ID_PATTERN = re.compile(r"^[0-9a-f]{32}$")
TRANSFER_SHARE_TOKEN_PATTERN = re.compile(r"^[0-9a-f]{32}$")

_session_locks_guard = threading.Lock()
_session_locks: WeakValueDictionary[str, threading.RLock] = WeakValueDictionary()
_session_create_lock = threading.Lock()
_share_lock = threading.RLock()


class TransferFileError(Exception):
    def __init__(self, message: str, status_code: int):
        super().__init__(message)
        self.message = message
        self.status_code = status_code


@dataclass(frozen=True)
class TransferFileRecord:
    name: str
    size: int
    modified: str
    modified_display: str
    download_url: str
    share_url: str
    expires_at: str | None
    temporary: bool


@dataclass(frozen=True)
class TransferUploadResult:
    name: str
    target: Path
    bytes_written: int
    replaced: bool


@dataclass(frozen=True)
class TransferUploadSession:
    upload_id: str
    filename: str
    total_size: int
    part_size: int
    fingerprint: str
    owner_type: str
    owner_id: str
    created_at: float
    updated_at: float
    parts: dict[int, str] = field(default_factory=dict)
    sha256: str = ""
    complete: bool = False
    replaced: bool = False
    share_token: str = ""
    expires_at: float = 0.0

    @property
    def part_count(self) -> int:
        return (self.total_size + self.part_size - 1) // self.part_size

    def part_length(self, number: int) -> int:
        if not 1 <= number <= self.part_count:
            raise TransferFileError("Invalid upload part number", 400)
        return min(self.part_size, self.total_size - (number - 1) * self.part_size)

    @property
    def download_url(self) -> str:
        return f"/api/transfer/files/{quote(self.filename)}"

    @property
    def share_url(self) -> str:
        return f"/transfer/share/{self.share_token}" if self.share_token else ""


@dataclass(frozen=True)
class TransferShare:
    token: str
    filename: str
    created_at: float
    expires_at: float = 0.0

    @property
    def share_url(self) -> str:
        return f"/transfer/share/{self.token}"

    @property
    def download_url(self) -> str:
        return f"/api/transfer/shares/{self.token}/download"


@dataclass(frozen=True)
class TransferShareRecord:
    token: str
    name: str
    size: int
    modified: str
    modified_display: str
    created_at: str
    expires_at: str | None
    temporary: bool
    share_url: str
    download_url: str


@dataclass(frozen=True)
class TransferCompletion:
    session: TransferUploadSession
    newly_completed: bool


def transfer_root(storage: Path, config: dict[str, Any]) -> Path:
    raw = str(config.get("transfer_upload_dir") or DEFAULT_TRANSFER_UPLOAD_DIR).strip()
    if not raw:
        raw = DEFAULT_TRANSFER_UPLOAD_DIR
    root = Path(raw)
    if not root.is_absolute():
        if any(part == ".." for part in root.parts):
            raise TransferFileError("Invalid transfer_upload_dir", 500)
        root = storage / root
    return root


def is_anonymous_transfer_upload_enabled(config: dict[str, Any]) -> bool:
    return config.get("anonymous_transfer_upload_enabled") is True


def get_anonymous_transfer_max_bytes(config: dict[str, Any]) -> int:
    raw = config.get("anonymous_transfer_max_bytes", DEFAULT_ANONYMOUS_TRANSFER_MAX_BYTES)
    if isinstance(raw, bool):
        return DEFAULT_ANONYMOUS_TRANSFER_MAX_BYTES
    try:
        value = int(raw)
    except (TypeError, ValueError):
        return DEFAULT_ANONYMOUS_TRANSFER_MAX_BYTES
    return value if value > 0 else DEFAULT_ANONYMOUS_TRANSFER_MAX_BYTES


def path_is_within(path: Path, root: Path) -> bool:
    try:
        path.resolve().relative_to(root.resolve())
        return True
    except ValueError:
        return False


def is_transfer_storage_path(storage: Path, config: dict[str, Any], target: Path) -> bool:
    root = transfer_root(storage, config)
    return path_is_within(target, root)


def validate_transfer_filename(filename: str) -> str:
    name = (filename or "").strip()
    if not name or name in (".", ".."):
        raise TransferFileError("File name is required", 400)
    if "/" in name or "\\" in name or ":" in name:
        raise TransferFileError("Only files directly inside the transfer folder are allowed", 403)
    if any(ord(ch) < 32 for ch in name):
        raise TransferFileError("Invalid file name", 400)
    if name.endswith(".uploading"):
        raise TransferFileError("Invalid file name", 400)
    if Path(name).name != name:
        raise TransferFileError("Invalid file name", 400)
    return name


def resolve_transfer_file(root: Path, filename: str) -> Path:
    name = validate_transfer_filename(filename)
    target = root / name
    if not path_is_within(target, root):
        raise TransferFileError("Forbidden transfer path", 403)
    return target


def _format_timestamp(timestamp: float) -> tuple[str, str]:
    dt = datetime.fromtimestamp(timestamp, tz=timezone.utc)
    return dt.isoformat(), dt.strftime("%Y-%m-%d %H:%M")


def _share_root(root: Path) -> Path:
    share_root = root / TRANSFER_SHARE_DIR
    if not path_is_within(share_root, root):
        raise TransferFileError("Invalid transfer share path", 500)
    return share_root


def _validate_share_token(token: str) -> str:
    value = (token or "").strip().lower()
    if not TRANSFER_SHARE_TOKEN_PATTERN.fullmatch(value):
        raise TransferFileError("Share link not found", 404)
    return value


def _share_path(root: Path, token: str) -> Path:
    return _share_root(root) / f"{_validate_share_token(token)}.json"


def _share_to_payload(share: TransferShare) -> dict[str, Any]:
    return {
        "token": share.token,
        "filename": share.filename,
        "created_at": share.created_at,
        "expires_at": share.expires_at,
    }


def _share_from_payload(payload: dict[str, Any]) -> TransferShare:
    token = _validate_share_token(str(payload.get("token", "")))
    filename = validate_transfer_filename(str(payload.get("filename", "")))
    try:
        created_at = float(payload.get("created_at", 0))
        expires_at = float(payload.get("expires_at", 0) or 0)
    except (TypeError, ValueError) as exc:
        raise TransferFileError("Invalid transfer share metadata", 500) from exc
    if created_at <= 0 or expires_at < 0:
        raise TransferFileError("Invalid transfer share metadata", 500)
    return TransferShare(token=token, filename=filename, created_at=created_at, expires_at=expires_at)


def _write_transfer_share(metadata_path: Path, share: TransferShare) -> None:
    metadata_path.parent.mkdir(parents=True, exist_ok=True)
    temp_path = metadata_path.with_name(f".{metadata_path.name}.{uuid4().hex}.tmp")
    try:
        with open(temp_path, "w", encoding="utf-8", newline="\n") as output:
            json.dump(_share_to_payload(share), output, ensure_ascii=False, separators=(",", ":"))
            output.flush()
            os.fsync(output.fileno())
        os.replace(temp_path, metadata_path)
    except OSError as exc:
        temp_path.unlink(missing_ok=True)
        raise TransferFileError(f"Share link update failed: {exc}", 500) from exc


def _load_transfer_share(metadata_path: Path) -> TransferShare:
    try:
        with open(metadata_path, "r", encoding="utf-8") as source:
            payload = json.load(source)
    except (OSError, json.JSONDecodeError) as exc:
        raise TransferFileError("Share link not found", 404) from exc
    if not isinstance(payload, dict):
        raise TransferFileError("Share link not found", 404)
    return _share_from_payload(payload)


def _iter_transfer_shares(root: Path) -> Iterator[TransferShare]:
    share_root = _share_root(root)
    if not share_root.is_dir():
        return
    for metadata_path in share_root.glob("*.json"):
        try:
            share = _load_transfer_share(metadata_path)
        except (TransferFileError, UnicodeError):
            continue
        yield share


def _find_transfer_share(root: Path, filename: str) -> TransferShare | None:
    name_key = filename.casefold()
    return next((share for share in _iter_transfer_shares(root) if share.filename.casefold() == name_key), None)


def _require_transfer_share_target(root: Path, filename: str) -> Path:
    target = resolve_transfer_file(root, filename)
    if not target.is_file():
        raise TransferFileError("File not found", 404)
    return target


def _create_transfer_share(root: Path, filename: str, *, expires_at: float = 0.0) -> TransferShare:
    token = uuid4().hex
    share = TransferShare(token=token, filename=filename, created_at=time.time(), expires_at=expires_at)
    _write_transfer_share(_share_path(root, token), share)
    return share


def get_or_create_transfer_share(
    root: Path,
    filename: str,
    *,
    expires_at: float | None = None,
) -> TransferShare:
    name = _require_transfer_share_target(root, filename).name
    effective_expiry = None if expires_at is None else max(0.0, float(expires_at or 0.0))

    with _share_lock:
        existing = _find_transfer_share(root, name)
        if existing is not None:
            if existing.expires_at > 0 and effective_expiry == 0:
                existing = replace(existing, expires_at=0.0)
                _write_transfer_share(_share_path(root, existing.token), existing)
            return existing

        return _create_transfer_share(root, name, expires_at=effective_expiry or 0.0)


def _share_record(root: Path, share: TransferShare) -> TransferShareRecord:
    target = resolve_transfer_file(root, share.filename)
    if not target.is_file():
        raise TransferFileError("Shared file not found", 404)
    try:
        stat = target.stat()
    except OSError as exc:
        raise TransferFileError(f"Shared file unavailable: {exc}", 500) from exc
    modified, modified_display = _format_timestamp(stat.st_mtime)
    created_at, _ = _format_timestamp(share.created_at)
    expires_at = _format_timestamp(share.expires_at)[0] if share.expires_at > 0 else None
    return TransferShareRecord(
        token=share.token,
        name=share.filename,
        size=stat.st_size,
        modified=modified,
        modified_display=modified_display,
        created_at=created_at,
        expires_at=expires_at,
        temporary=share.expires_at > 0,
        share_url=share.share_url,
        download_url=share.download_url,
    )


def get_transfer_share(root: Path, token: str, *, now: float | None = None) -> TransferShareRecord:
    metadata_path = _share_path(root, token)
    share = _load_transfer_share(metadata_path)
    current_time = time.time() if now is None else now
    if share.expires_at > 0 and current_time >= share.expires_at:
        raise TransferFileError("分享已过期", 410)
    return _share_record(root, share)


def _remove_transfer_shares(root: Path, filename: str) -> None:
    share_root = _share_root(root)
    if not share_root.is_dir():
        return
    name_key = filename.casefold()
    with _share_lock:
        for metadata_path in share_root.glob("*.json"):
            try:
                share = _load_transfer_share(metadata_path)
            except TransferFileError:
                continue
            if share.filename.casefold() == name_key:
                metadata_path.unlink(missing_ok=True)


def list_transfer_files(root: Path) -> list[TransferFileRecord]:
    if not root.exists():
        return []
    if not root.is_dir():
        raise TransferFileError("Transfer path is not a directory", 500)

    current_time = time.time()
    entries = []
    for entry in sorted(root.iterdir(), key=lambda item: item.name.lower()):
        if not entry.is_file() or entry.name.startswith(".") or entry.name.endswith(".uploading"):
            continue
        try:
            stat = entry.stat()
        except OSError:
            continue
        entries.append((entry.name, stat))
    if not entries:
        return []

    records: list[TransferFileRecord] = []
    with _share_lock:
        shares_by_name: dict[str, TransferShare] | None = None
        for filename, stat in entries:
            name = _require_transfer_share_target(root, filename).name
            if shares_by_name is None:
                shares_by_name = {}
                for share in _iter_transfer_shares(root):
                    shares_by_name.setdefault(share.filename.casefold(), share)
            key = name.casefold()
            share = shares_by_name.get(key)
            if share is None:
                share = _create_transfer_share(root, name)
                shares_by_name[key] = share

            # Keep expiry metadata so a later listing cannot recreate a permanent share.
            if share.expires_at > 0 and current_time >= share.expires_at:
                continue
            modified, modified_display = _format_timestamp(stat.st_mtime)
            expires_at = _format_timestamp(share.expires_at)[0] if share.expires_at > 0 else None
            records.append(
                TransferFileRecord(
                    name=filename,
                    size=stat.st_size,
                    modified=modified,
                    modified_display=modified_display,
                    download_url=f"/api/transfer/files/{quote(filename)}",
                    share_url=share.share_url,
                    expires_at=expires_at,
                    temporary=share.expires_at > 0,
                )
            )
    return records


def _validate_upload_id(upload_id: str) -> str:
    value = (upload_id or "").strip().lower()
    if not TRANSFER_UPLOAD_ID_PATTERN.fullmatch(value):
        raise TransferFileError("Upload session not found", 404)
    return value


def _validate_sha256(digest: str) -> str:
    value = (digest or "").strip().lower()
    if not SHA256_PATTERN.fullmatch(value):
        raise TransferFileError("Invalid SHA-256 digest", 400)
    return value


def _validate_upload_size(total_size: int) -> int:
    if type(total_size) is not int or not 0 <= total_size <= 0x7FFF_FFFF_FFFF_FFFF:
        raise TransferFileError("Invalid upload size", 400)
    return total_size


def _upload_session_root(root: Path) -> Path:
    session_root = root / TRANSFER_UPLOAD_SESSION_DIR
    if not path_is_within(session_root, root):
        raise TransferFileError("Invalid upload session path", 500)
    return session_root


def _upload_session_paths(root: Path, upload_id: str) -> tuple[Path, Path]:
    validated_id = _validate_upload_id(upload_id)
    session_root = _upload_session_root(root)
    return session_root / f"{validated_id}.json", session_root / f"{validated_id}.part"


def _session_from_payload(payload: dict[str, Any]) -> TransferUploadSession:
    upload_id = _validate_upload_id(str(payload.get("upload_id", "")))
    filename = validate_transfer_filename(str(payload.get("filename", "")))
    total_size = _validate_upload_size(payload.get("total_size", -1))
    # A legacy contiguous offset is not proof of any complete multipart part.
    if "part_size" not in payload:
        raise TransferFileError("Upload session not found", 404)
    part_size = payload["part_size"]
    if type(part_size) is not int or part_size not in TRANSFER_PART_SIZES:
        raise TransferFileError("Invalid upload part size", 500)
    raw_parts = payload.get("parts")
    if not isinstance(raw_parts, dict):
        raise TransferFileError("Invalid upload manifest", 500)
    parts = {}
    for key, digest in raw_parts.items():
        if not re.fullmatch(r"[1-9][0-9]{0,18}", key) or (int(key) - 1) * part_size >= total_size:
            raise TransferFileError("Invalid upload part number", 500)
        parts[int(key)] = _validate_sha256(str(digest))
    sha256 = payload.get("sha256", "")
    if sha256:
        sha256 = _validate_sha256(str(sha256))
    fingerprint = _validate_sha256(str(payload.get("fingerprint", "")))
    try:
        created_at = float(payload.get("created_at", 0))
        updated_at = float(payload.get("updated_at", 0))
        expires_at = float(payload.get("expires_at", 0) or 0)
    except (TypeError, ValueError) as exc:
        raise TransferFileError("Invalid upload session timestamp", 500) from exc
    if created_at <= 0 or updated_at <= 0 or expires_at < 0:
        raise TransferFileError("Invalid upload session timestamp", 500)
    raw_share_token = str(payload.get("share_token", "") or "")
    share_token = _validate_share_token(raw_share_token) if raw_share_token else ""
    return TransferUploadSession(
        upload_id=upload_id,
        filename=filename,
        total_size=total_size,
        part_size=part_size,
        parts=parts,
        sha256=sha256,
        fingerprint=fingerprint,
        owner_type=str(payload.get("owner_type", "") or "system"),
        owner_id=str(payload.get("owner_id", "") or "system"),
        created_at=created_at,
        updated_at=updated_at,
        complete=bool(payload.get("complete", False)),
        replaced=bool(payload.get("replaced", False)),
        share_token=share_token,
        expires_at=expires_at,
    )


def _write_upload_session(metadata_path: Path, session: TransferUploadSession) -> None:
    metadata_path.parent.mkdir(parents=True, exist_ok=True)
    temp_path = metadata_path.with_name(f".{metadata_path.name}.{uuid4().hex}.tmp")
    try:
        with open(temp_path, "w", encoding="utf-8", newline="\n") as output:
            json.dump(asdict(session), output, ensure_ascii=False, separators=(",", ":"))
            output.flush()
            os.fsync(output.fileno())
        os.replace(temp_path, metadata_path)
    except OSError as exc:
        temp_path.unlink(missing_ok=True)
        raise TransferFileError(f"Upload session update failed: {exc}", 500) from exc


def _load_upload_session(metadata_path: Path) -> TransferUploadSession:
    try:
        with open(metadata_path, "r", encoding="utf-8") as source:
            payload = json.load(source)
    except (OSError, UnicodeError, json.JSONDecodeError) as exc:
        raise TransferFileError("Upload session not found", 404) from exc
    if not isinstance(payload, dict):
        raise TransferFileError("Upload session not found", 404)
    return _session_from_payload(payload)


def _get_session_lock(upload_id: str) -> threading.RLock:
    with _session_locks_guard:
        return _session_locks.setdefault(upload_id, threading.RLock())


def _owner_matches(session: TransferUploadSession, owner_type: str, owner_id: str) -> bool:
    return session.owner_type == (owner_type or "system") and session.owner_id == (owner_id or "system")


def _owned_session(metadata: Path, owner_type: str, owner_id: str) -> TransferUploadSession:
    session = _load_upload_session(metadata)
    if session.upload_id != metadata.stem or not _owner_matches(session, owner_type, owner_id):
        raise TransferFileError("Upload session not found", 404)
    if session.expires_at > 0 and time.time() >= session.expires_at:
        raise TransferFileError("分享已过期", 410)
    return session


def _part_path(metadata: Path, number: int) -> Path:
    return metadata.with_suffix(f".{number}.part")


def _remove_upload_data(metadata: Path) -> None:
    # Only UUID-addressed staging files. Never delete the published file or its share.
    for path in metadata.parent.glob(f"{metadata.stem}.*"):
        if path.suffix in {".part", ".tmp"}:
            path.unlink(missing_ok=True)


def _cleanup_upload_sessions(root: Path, *, now: float | None = None) -> None:
    current_time = now if now is not None else time.time()
    for metadata in _upload_session_root(root).glob("*.json"):
        if not TRANSFER_UPLOAD_ID_PATTERN.fullmatch(metadata.stem):
            continue
        try:
            # Also age out pre-multipart checkpoints without trying to resume them.
            if current_time - metadata.stat().st_mtime <= TRANSFER_UPLOAD_COMPLETED_TTL_SECONDS:
                continue
            with _get_session_lock(metadata.stem):
                payload = json.loads(metadata.read_text(encoding="utf-8"))
                if not isinstance(payload, dict) or payload.get("upload_id") != metadata.stem:
                    continue
                ttl = TRANSFER_UPLOAD_COMPLETED_TTL_SECONDS if payload.get("complete") else TRANSFER_UPLOAD_SESSION_TTL_SECONDS
                if current_time - float(payload["updated_at"]) > ttl:
                    _remove_upload_data(metadata)
                    metadata.unlink(missing_ok=True)
        except (OSError, ValueError, KeyError, TypeError):
            continue


def get_transfer_upload_session(
    root: Path,
    upload_id: str,
    *,
    owner_type: str,
    owner_id: str,
) -> TransferUploadSession:
    metadata, _ = _upload_session_paths(root, upload_id)
    with _get_session_lock(metadata.stem):
        session = _owned_session(metadata, owner_type, owner_id)
        if session.complete:
            return session
        # Missing/truncated files must be requested again, even after a service restart.
        available = {}
        for number, digest in session.parts.items():
            try:
                if _part_path(metadata, number).stat().st_size == session.part_length(number):
                    available[number] = digest
            except FileNotFoundError:
                continue
        if available != session.parts:
            session = replace(session, parts=available)
            _write_upload_session(metadata, session)
        return session


def create_or_resume_transfer_upload(
    root: Path,
    filename: str,
    total_size: int,
    fingerprint: str,
    *,
    owner_type: str,
    owner_id: str,
    max_part_size: int = TRANSFER_MAX_PART_SIZE,
) -> TransferUploadSession:
    name = validate_transfer_filename(filename)
    size = _validate_upload_size(total_size)
    validated_fingerprint = _validate_sha256(fingerprint)
    if type(max_part_size) is not int or max_part_size not in TRANSFER_PART_SIZES:
        raise TransferFileError("Invalid maximum part size", 400)
    # Once the session exists, the same number always denotes exactly the same byte range.
    if size <= 32 * 1024 * 1024:
        part_size = TRANSFER_PART_SIZES[0]
    elif size <= 128 * 1024 * 1024:
        part_size = min(max_part_size, TRANSFER_PART_SIZES[1])
    else:
        part_size = max_part_size
    root.mkdir(parents=True, exist_ok=True)
    target = resolve_transfer_file(root, name)
    if owner_type == ANONYMOUS_TRANSFER_OWNER_TYPE and target.exists():
        raise TransferFileError("同名文件已存在，请重命名后重试", 409)
    session_root = _upload_session_root(root)
    session_root.mkdir(parents=True, exist_ok=True)
    with _session_create_lock:
        _cleanup_upload_sessions(root)
        for metadata in session_root.glob("*.json"):
            try:
                existing = _load_upload_session(metadata)
            except TransferFileError:
                continue
            if (
                not existing.complete and existing.filename == name
                and existing.total_size == size and existing.part_size <= max_part_size
                and existing.fingerprint == validated_fingerprint
                and _owner_matches(existing, owner_type, owner_id)
            ):
                existing = get_transfer_upload_session(root, existing.upload_id, owner_type=owner_type, owner_id=owner_id)
                if not existing.complete:
                    return existing

        now = time.time()
        session = TransferUploadSession(
            upload_id=uuid4().hex,
            filename=name,
            total_size=size,
            part_size=part_size,
            fingerprint=validated_fingerprint,
            owner_type=owner_type or "system",
            owner_id=owner_id or "system",
            created_at=now,
            updated_at=now,
        )
        _write_upload_session(_upload_session_paths(root, session.upload_id)[0], session)
        return session


def put_transfer_part(
    root: Path,
    upload_id: str,
    number: int,
    stream: IO[bytes],
    digest: str,
    *,
    owner_type: str,
    owner_id: str,
) -> str:
    metadata, _ = _upload_session_paths(root, upload_id)
    expected = _validate_sha256(digest)
    lock = _get_session_lock(metadata.stem)
    with lock:
        session = _owned_session(metadata, owner_type, owner_id)
        length = session.part_length(number)

    # Receive outside the lock, on the destination volume. A slow or abandoned
    # request cannot block another part, a status query or a retry of itself.
    staged = metadata.with_suffix(f".{uuid4().hex}.tmp")
    try:
        checksum = hashlib.sha256()
        remaining = length
        with staged.open("xb") as output:
            while chunk := stream.read(min(TRANSFER_CHUNK_SIZE, remaining + 1)):
                if len(chunk) > remaining:
                    raise TransferFileError("Upload part is too large", 413)
                remaining -= len(chunk)
                checksum.update(chunk)
                output.write(chunk)
            if remaining:
                raise TransferFileError("Incomplete upload part", 400)
            if checksum.hexdigest() != expected:
                raise TransferFileError("Upload part checksum mismatch", 422)
            output.flush()
            os.fsync(output.fileno())

        with lock:
            session = _owned_session(metadata, owner_type, owner_id)
            previous = session.parts.get(number)
            if previous is not None:
                if previous != expected:
                    raise TransferFileError("Upload part already has different content", 409)
                return previous
            if session.complete:
                raise TransferFileError("Upload already completed", 409)
            os.replace(staged, _part_path(metadata, number))
            updated = replace(session, parts={**session.parts, number: expected}, updated_at=time.time())
            _write_upload_session(metadata, updated)
            return expected
    except OSError as exc:
        raise TransferFileError(f"Upload failed: {exc}", 500) from exc
    finally:
        staged.unlink(missing_ok=True)


def _assemble_upload(metadata: Path, assembled: Path, session: TransferUploadSession) -> str:
    if len(session.parts) != session.part_count:
        raise TransferFileError("Upload has missing parts", 409)
    checksum = hashlib.sha256()
    damaged = set()
    with assembled.open("wb") as output:
        for number in range(1, session.part_count + 1):
            part = _part_path(metadata, number)
            try:
                with part.open("rb") as source:
                    data = source.read(session.part_length(number) + 1)
            except FileNotFoundError:
                data = b""
            if len(data) != session.part_length(number) or hashlib.sha256(data).hexdigest() != session.parts[number]:
                damaged.add(number)
            if not damaged:
                checksum.update(data)
                output.write(data)
        if damaged:
            valid = {n: digest for n, digest in session.parts.items() if n not in damaged}
            _write_upload_session(metadata, replace(session, parts=valid))
            raise TransferFileError("Upload has damaged parts", 409)
        output.flush()
        os.fsync(output.fileno())
    return checksum.hexdigest()


def _publish_anonymous_file(root: Path, assembled: Path, target: Path, expiry: float) -> TransferShare:
    # The caller holds the share lock. A directory listing after a crash must
    # never see an anonymous file without its expiry and create a permanent link.
    if target.exists():
        raise TransferFileError("同名文件已存在，请重命名后重试", 409)
    existing = _find_transfer_share(root, target.name)
    share = existing or _create_transfer_share(root, target.name, expires_at=expiry)
    try:
        if os.name == "nt":
            os.rename(assembled, target)  # Windows fails if the destination exists.
        else:
            os.link(assembled, target)
    except OSError:
        if existing is None:
            _share_path(root, share.token).unlink(missing_ok=True)
        raise
    if os.name != "nt":
        assembled.unlink()
    return share


def complete_transfer_upload(
    root: Path,
    upload_id: str,
    *,
    owner_type: str,
    owner_id: str,
    sha256: str = "",
) -> TransferCompletion:
    metadata, assembled = _upload_session_paths(root, upload_id)
    expected = _validate_sha256(sha256) if sha256 else ""
    with _get_session_lock(metadata.stem):
        session = _owned_session(metadata, owner_type, owner_id)
        if session.sha256 and expected and session.sha256 != expected:
            raise TransferFileError("Upload checksum mismatch", 422)
        if session.complete:
            return TransferCompletion(session, newly_completed=False)

        target = resolve_transfer_file(root, session.filename)
        anonymous = session.owner_type == ANONYMOUS_TRANSFER_OWNER_TYPE
        try:
            # Recover an atomic rename followed by a crash before saving the receipt.
            # Never infer completion from file size or from a pre-existing namesake.
            published = bool(session.sha256 and not assembled.exists() and target.is_file())
            if published:
                checksum = hashlib.sha256()
                with target.open("rb") as source:
                    while chunk := source.read(TRANSFER_CHUNK_SIZE):
                        checksum.update(chunk)
                if checksum.hexdigest() != session.sha256:
                    raise TransferFileError("Published upload has changed", 409)
            else:
                if anonymous and target.exists():
                    raise TransferFileError("同名文件已存在，请重命名后重试", 409)
                try:
                    digest = _assemble_upload(metadata, assembled, session)
                    if expected and digest != expected:
                        raise TransferFileError("Upload checksum mismatch", 422)
                except Exception:
                    assembled.unlink(missing_ok=True)
                    raise
                now = time.time()
                session = replace(
                    session, sha256=digest, updated_at=now, replaced=target.exists(),
                    expires_at=now + ANONYMOUS_TRANSFER_FILE_TTL_SECONDS if anonymous else 0.0,
                )
                _write_upload_session(metadata, session)

            with _share_lock:
                if anonymous and not published:
                    share = _publish_anonymous_file(root, assembled, target, session.expires_at)
                else:
                    if not published:
                        os.replace(assembled, target)
                    share = get_or_create_transfer_share(root, session.filename, expires_at=session.expires_at)
                session = replace(session, complete=True, share_token=share.token, expires_at=share.expires_at)
                _write_upload_session(metadata, session)
        except FileExistsError as exc:
            raise TransferFileError("同名文件已存在，请重命名后重试", 409) from exc
        except OSError as exc:
            raise TransferFileError(f"Upload failed: {exc}", 500) from exc
        try:
            _remove_upload_data(metadata)
        except OSError:
            # The receipt is durable. Cleanup of a busy temporary file can wait for expiry.
            pass
        return TransferCompletion(session, newly_completed=True)


def stream_transfer_upload(
    root: Path,
    filename: str,
    stream: IO[bytes],
    *,
    chunk_size: int = TRANSFER_CHUNK_SIZE,
) -> TransferUploadResult:
    target = resolve_transfer_file(root, filename)
    root.mkdir(parents=True, exist_ok=True)
    replaced = target.exists()
    temp_target = root / f".{target.name}.{uuid4().hex}.uploading"
    bytes_written = 0

    try:
        with open(temp_target, "wb") as output:
            while True:
                chunk = stream.read(chunk_size)
                if not chunk:
                    break
                output.write(chunk)
                bytes_written += len(chunk)
        os.replace(temp_target, target)
    except OSError as exc:
        temp_target.unlink(missing_ok=True)
        raise TransferFileError(f"Upload failed: {exc}", 500) from exc
    except Exception:
        temp_target.unlink(missing_ok=True)
        raise

    return TransferUploadResult(
        name=target.name,
        target=target,
        bytes_written=bytes_written,
        replaced=replaced,
    )


def delete_transfer_file(root: Path, filename: str) -> Path:
    target = resolve_transfer_file(root, filename)
    if not target.exists() or not target.is_file():
        raise TransferFileError("File not found", 404)
    try:
        target.unlink()
        _remove_transfer_shares(root, target.name)
    except OSError as exc:
        raise TransferFileError(f"Delete failed: {exc}", 500) from exc
    return target
