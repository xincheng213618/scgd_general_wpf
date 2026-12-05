from __future__ import annotations

import hashlib
import logging
import os
import re
import shutil
import stat
import threading
import uuid
from contextlib import contextmanager, nullcontext
from dataclasses import dataclass
from pathlib import Path, PurePosixPath
from typing import TYPE_CHECKING, Callable, ContextManager, IO, Iterator

from plugin_marketplace import _compute_file_hash, plugin_history_dir
from services.changelog_publication import (
    APP_CHANGELOG_PATH,
    ChangelogInvalid,
    ChangelogSource,
    changelog_publication_lock,
    prepare_changelog_publication,
)
from services.plugin_icon_snapshot import plugin_index_write_lock
from services.plugin_publication_recovery import PluginPublicationRecoveryError
from services.public_storage import is_public_storage_root_file
from services.setup_download import SETUP_RELATIVE_PATH, download_assistant_publication_lock
from storage_paths import is_safe_id, is_safe_version

if TYPE_CHECKING:
    from services.plugin_publication_recovery import PluginPublicationJournal


_LATEST_RELEASE = "LATEST_RELEASE"
_MAX_LATEST_RELEASE_BYTES = 256
_ASSISTANT_UPLOAD_STAGING = ".download-assistant-staging"
_CHANGELOG_UPLOAD_STAGING = ".app-changelog-staging"
_PLUGIN_UPLOAD_STAGING = ".plugin-upload-staging"
_PLUGIN_PUBLISH_SIDECARS = ("manifest.json", "CHANGELOG.md", "PackageIcon.png", _LATEST_RELEASE)
_latest_release_lock = threading.Lock()
_logger = logging.getLogger(__name__)


@dataclass(frozen=True)
class LegacyUploadResult:
    normalized_path: str
    target: Path
    plugin_id: str | None
    bytes_written: int


class UploadWorkflowError(Exception):
    def __init__(self, message: str, status_code: int):
        super().__init__(message)
        self.message = message
        self.status_code = status_code


class UploadTooLargeError(UploadWorkflowError):
    pass


def _normalize_upload_filepath(raw_filepath: str) -> str:
    normalized = (raw_filepath or "").replace("\\", "/").strip()
    if normalized.lower().startswith("colorvision/"):
        return normalized[len("ColorVision/") :]
    return normalized


def _is_protected_upload_alias(normalized: str, target: Path, relative_path: str, protected_file: Path) -> bool:
    if normalized.casefold() == relative_path.casefold() or target == protected_file:
        return True
    try:
        return target.samefile(protected_file)
    except (FileNotFoundError, NotADirectoryError):
        return False


def _stream_upload(stream: IO[bytes], target: IO[bytes], max_size: int) -> int:
    total = 0
    while chunk := stream.read(8192):
        total += len(chunk)
        if total > max_size:
            raise UploadTooLargeError("File too large", 413)
        target.write(chunk)
    return total


def _commit_staged_upload(
    target: Path,
    stage_upload: Callable[[IO[bytes]], int],
    publish_upload: Callable[[int], None],
    *,
    staging_directory: Path,
    publication_lock: ContextManager[object],
    rollback_on_failure: bool = True,
    verify_staged: Callable[[Path, int], None] | None = None,
) -> int:
    staging_name = f".{target.name}.{uuid.uuid4().hex}"
    staged = staging_directory / f"{staging_name}.tmp"
    backup = staging_directory / f"{staging_name}.backup"
    keep_backup = False
    try:
        with staged.open("xb") as file_handle:
            total = stage_upload(file_handle)
            file_handle.flush()
            os.fsync(file_handle.fileno())

        with publication_lock:
            if verify_staged is not None:
                verify_staged(staged, total)
            target.parent.mkdir(parents=True, exist_ok=True)
            had_previous = rollback_on_failure and target.exists()
            if had_previous:
                shutil.copy2(target, backup)
                shutil.copymode(backup, staged)
            os.replace(staged, target)
            try:
                publish_upload(total)
            except Exception:
                if not rollback_on_failure:
                    raise
                if had_previous:
                    keep_backup = True
                    os.replace(backup, target)
                    keep_backup = False
                else:
                    target.unlink(missing_ok=True)
                raise
        return total
    finally:
        for temporary in (staged,) if keep_backup else (staged, backup):
            try:
                temporary.unlink(missing_ok=True)
            except OSError:
                _logger.warning("Failed to remove upload staging file %s", temporary, exc_info=True)


def _store_latest_release(
    target: Path,
    stream: IO[bytes],
    max_size: int,
    publish_latest_version: Callable[[str], None],
    *,
    publication_lock: ContextManager[object] = _latest_release_lock,
    prepare_staging: Callable[[], Path] | None = None,
) -> int:
    limit = max(0, min(max_size, _MAX_LATEST_RELEASE_BYTES))
    payload = bytearray()
    while chunk := stream.read(limit + 1 - len(payload)):
        payload.extend(chunk)
        if len(payload) > limit:
            raise UploadTooLargeError("File too large", 413)
    try:
        version = payload.decode("utf-8").strip()
    except UnicodeDecodeError as exc:
        raise UploadWorkflowError("Invalid latest release version", 400) from exc
    if not is_safe_version(version):
        raise UploadWorkflowError("Invalid latest release version", 400)

    return _commit_staged_upload(
        target,
        lambda staged: staged.write(payload),
        lambda _total: publish_latest_version(version),
        staging_directory=prepare_staging() if prepare_staging is not None else target.parent,
        publication_lock=publication_lock,
    )


def _validate_assistant_target(storage: Path, target: Path) -> None:
    for path in (storage / "Tool", target.parent, target):
        try:
            metadata = path.lstat()
        except FileNotFoundError:
            return
        if getattr(metadata, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise UploadWorkflowError("Invalid download assistant path", 409)
        if path == target:
            if not stat.S_ISREG(metadata.st_mode) or metadata.st_nlink > 1:
                raise UploadWorkflowError("Invalid download assistant file", 409)
        elif not stat.S_ISDIR(metadata.st_mode):
            raise UploadWorkflowError("Invalid download assistant path", 409)


def _private_upload_staging(storage: Path, target: Path, directory_name: str) -> Path:
    staging = storage / directory_name
    staging.mkdir(mode=0o700, parents=True, exist_ok=True)
    metadata = staging.lstat()
    try:
        target_device = target.parent.stat().st_dev
    except FileNotFoundError:
        target_device = storage.stat().st_dev
    if (
        not stat.S_ISDIR(metadata.st_mode)
        or getattr(metadata, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
        or metadata.st_dev != target_device
    ):
        raise OSError("Upload staging must be a private directory on the target volume")
    return staging


def _store_download_assistant(
    storage: Path,
    target: Path,
    stream: IO[bytes],
    max_size: int,
    publish_download_assistant: Callable[[int], None],
) -> int:
    def stage_upload(staged: IO[bytes]) -> int:
        total = _stream_upload(stream, staged, max_size)
        if total == 0:
            raise UploadWorkflowError("The download assistant is empty", 409)
        return total

    try:
        _validate_assistant_target(storage, target)
        target.parent.mkdir(parents=True, exist_ok=True)
        staging = _private_upload_staging(storage, target, _ASSISTANT_UPLOAD_STAGING)
        return _commit_staged_upload(
            target,
            stage_upload,
            publish_download_assistant,
            staging_directory=staging,
            publication_lock=download_assistant_publication_lock,
        )
    except OSError as exc:
        _logger.warning("Unable to store download assistant", exc_info=True)
        raise UploadWorkflowError("Download assistant publication is temporarily unavailable", 503) from exc


def _store_app_changelog(
    storage: Path,
    target: Path,
    stream: IO[bytes],
    max_size: int,
    publish_changelog: Callable[[ChangelogSource], None],
) -> int:
    source: ChangelogSource

    def verify_staged(staged: Path, _size: int) -> None:
        nonlocal source
        _validate_managed_upload_path(storage, Path(APP_CHANGELOG_PATH), "Forbidden changelog upload path")
        source = prepare_changelog_publication(staged)

    try:
        return _commit_staged_upload(
            target,
            lambda staged: _stream_upload(stream, staged, max_size),
            lambda _size: publish_changelog(source),
            staging_directory=_private_upload_staging(storage, target, _CHANGELOG_UPLOAD_STAGING),
            publication_lock=changelog_publication_lock,
            verify_staged=verify_staged,
        )
    except ChangelogInvalid as exc:
        raise UploadWorkflowError(str(exc), 400) from exc
    except OSError as exc:
        _logger.warning("Unable to store the application changelog", exc_info=True)
        raise UploadWorkflowError("Changelog publication is temporarily unavailable", 503) from exc


def _is_plugin_marker_path(parts: tuple[str, ...]) -> bool:
    return len(parts) == 3 and parts[0].casefold() == "plugins" and parts[2].casefold() == _LATEST_RELEASE.casefold()


def _validate_managed_upload_path(
    storage: Path, relative_path: Path, error_message: str, *, directory: bool = False, allow_linked_file: bool = False,
) -> None:
    path = storage
    for index, component in enumerate(relative_path.parts, start=1):
        path /= component
        try:
            metadata = path.lstat()
        except FileNotFoundError:
            return
        if getattr(metadata, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise UploadWorkflowError(error_message, 403)
        if index == len(relative_path.parts) and not directory:
            allowed = stat.S_ISREG(metadata.st_mode) and (allow_linked_file or metadata.st_nlink <= 1)
        else:
            allowed = stat.S_ISDIR(metadata.st_mode)
        if not allowed:
            raise UploadWorkflowError(error_message, 403)


def _plugin_first_release_marker(storage: Path, plugin_id: str) -> Path:
    key = hashlib.sha256(plugin_id.casefold().encode("utf-8")).hexdigest()
    return storage / _PLUGIN_UPLOAD_STAGING / f"{key}.pending"


def _path_exists(path: Path) -> bool:
    try:
        path.lstat()
    except FileNotFoundError:
        return False
    return True


def is_plugin_first_release_pending(storage: Path, plugin_id: str) -> bool:
    return _path_exists(_plugin_first_release_marker(storage, plugin_id))


def _clear_plugin_first_release_marker(path: Path) -> None:
    try:
        path.unlink(missing_ok=True)
    except OSError:
        _logger.warning("Failed to remove plugin first release marker %s", path, exc_info=True)


def _has_canonical_plugin_package(
    directory: Path, plugin_id: str, extract_package_version: Callable[[str, str], str | None],
) -> bool:
    try:
        with os.scandir(directory) as entries:
            return any(extract_package_version(entry.name, plugin_id) and entry.is_file() for entry in entries)
    except FileNotFoundError:
        return False
    except OSError as exc:
        _logger.warning("Unable to inspect plugin package directory %s", directory, exc_info=True)
        raise UploadWorkflowError("Plugin publication is temporarily unavailable", 503) from exc


def _stage_plugin_package(stream: IO[bytes], staged: IO[bytes], max_size: int) -> int:
    total = _stream_upload(stream, staged, max_size)
    if not total:
        raise UploadWorkflowError("The plugin package is empty", 409)
    return total


def _verify_archived_plugin_replay(archive: Path, staged: Path, size: int) -> None:
    try:
        try:
            before = archive.lstat()
        except FileNotFoundError:
            return
        if not stat.S_ISREG(before.st_mode) or getattr(before, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            raise OSError("The canonical plugin archive is not a regular file")
        if before.st_size != size:
            raise UploadWorkflowError("An archived plugin version cannot be replaced with different bytes", 409)
        archive_hash = _compute_file_hash(archive)
        if not archive_hash:
            raise OSError("Could not read the canonical plugin archive")
        staged_hash = _compute_file_hash(staged)
        after = archive.lstat()
        if (
            not staged_hash or not os.path.samestat(before, after)
            or (before.st_mtime_ns, before.st_size) != (after.st_mtime_ns, after.st_size)
        ):
            raise OSError("Could not verify a stable canonical plugin archive")
    except OSError as exc:
        _logger.warning("Unable to verify canonical plugin archive %s", archive, exc_info=True)
        raise UploadWorkflowError("Plugin archive verification is temporarily unavailable", 503) from exc
    if archive_hash != staged_hash:
        raise UploadWorkflowError("An archived plugin version cannot be replaced with different bytes", 409)


def _canonical_plugin_filename(plugin_id: str, filename: str) -> bool:
    prefix = f"{plugin_id}-"
    return filename.startswith(prefix) and filename.endswith(".cvxp") and is_safe_version(filename[len(prefix):-5])


def _sync_file(path: Path) -> None:
    with path.open("r+b") as handle:
        os.fsync(handle.fileno())


def _backup_file(source: Path, destination: Path) -> None:
    try:
        os.link(source, destination)
    except OSError:
        shutil.copy2(source, destination)
        _sync_file(destination)


def _publication_file_identity(path: Path) -> str | None:
    try:
        metadata = path.lstat()
    except FileNotFoundError:
        return None
    if not stat.S_ISREG(metadata.st_mode) or getattr(metadata, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
        raise OSError(f"Plugin publication requires a regular file: {path}")
    # Windows Python versions expose the volume serial with different integer widths.
    device = metadata.st_dev & 0xFFFFFFFF if os.name == "nt" else metadata.st_dev
    return f"{device}:{metadata.st_ino}:{metadata.st_size}:{metadata.st_mtime_ns}"


def _publication_workspace(storage: Path, plugin_id: str, transaction_id: str) -> Path:
    if not re.fullmatch(r"[A-Za-z0-9_-]+", plugin_id) or not re.fullmatch(r"[0-9a-f]{32}", transaction_id):
        raise PluginPublicationRecoveryError("Invalid plugin publication recovery identity")
    workspace = Path(_PLUGIN_UPLOAD_STAGING, f"publish-{transaction_id}")
    _validate_managed_upload_path(storage, workspace, "Forbidden plugin publication staging path", directory=True)
    return storage / workspace


def _publication_work_file(workspace: Path, plugin_id: str, filename: str, *, backup: bool = False) -> Path:
    staged = filename in _PLUGIN_PUBLISH_SIDECARS or _canonical_plugin_filename(plugin_id, filename)
    saved = bool(re.fullmatch(r"\.(backup|restore)-[0-9a-f]{32}", filename))
    if not (saved if backup else saved or staged):
        raise PluginPublicationRecoveryError("Invalid plugin publication workspace filename")
    path = workspace / filename
    _publication_file_identity(path)
    return path


def _clean_publication_workspace(workspace: Path, plugin_id: str) -> None:
    try:
        entries = list(workspace.iterdir())
    except FileNotFoundError:
        return
    for path in entries:
        _publication_work_file(workspace, plugin_id, path.name)
    for path in entries:
        path.unlink(missing_ok=True)
    workspace.rmdir()


def _publication_recovery_target(
    storage: Path, plugin_id: str, value: str, *, directory: bool = False, scope: str | None = None,
    package_only: bool = False,
) -> Path:
    path = PurePosixPath(value)
    prefixes = {"active": ("Plugins", plugin_id), "history": ("History", "Plugins", plugin_id)}
    base = path.parts if directory else path.parts[:-1]
    allowed = prefixes.values() if scope is None else (prefixes[scope],)
    if (
        path.as_posix() != value or base not in allowed or re.search(r'[\x00-\x1f<>:"|?*\\]', value)
        or any(part in (".", "..") or part.endswith((" ", ".")) for part in path.parts)
        or (not directory and not (
            path.name.lower().endswith(".cvxp")
            or (not package_only and base == prefixes["active"] and path.name in _PLUGIN_PUBLISH_SIDECARS)
        ))
    ):
        raise PluginPublicationRecoveryError("Invalid plugin publication recovery path")
    _validate_managed_upload_path(
        storage, Path(*path.parts), "Forbidden plugin publication recovery path", directory=directory, allow_linked_file=True,
    )
    return storage / Path(*path.parts)


def _publication_record_string(record: dict[str, str | None], field: str) -> str:
    value = record.get(field)
    if not isinstance(value, str) or not value:
        raise PluginPublicationRecoveryError(f"Invalid plugin publication undo field: {field}")
    return value


def _publication_record_identity(record: dict[str, str | None], field: str) -> str:
    candidate = _publication_record_string(record, field)
    if not re.fullmatch(r"\d+:\d+:\d+:-?\d+", candidate):
        raise PluginPublicationRecoveryError(f"Invalid plugin publication file identity: {field}")
    return candidate


def _undo_plugin_replace(
    target: Path, after: str, before: str | None, backup: Path | None, saved: str | None,
) -> None:
    active = _publication_file_identity(target)
    if active == before:
        return
    if backup is not None:
        if _publication_file_identity(backup) != saved:
            raise OSError(f"Plugin rollback backup cannot be verified: {backup}")
        if active == saved:
            return
        if active and active.split(":", 2)[2] == saved.split(":", 2)[2]:
            prior_hash = _compute_file_hash(backup)
            if prior_hash and prior_hash == _compute_file_hash(target):
                return
    if active != after:
        raise OSError(f"Plugin rollback target has an unexpected identity: {target}")
    if backup is None:
        target.unlink()
    else:
        # Preserve the backup until the undo cursor is durable. A process may die after this replacement.
        restore = backup.parent / f".restore-{uuid.uuid4().hex}"
        _backup_file(backup, restore)
        os.replace(restore, target)


def _undo_plugin_move(source: Path, destination: Path, original: str) -> None:
    active = _publication_file_identity(source)
    moved = _publication_file_identity(destination)
    if active == original and moved is None:
        return
    if active is not None or moved != original:
        raise OSError(f"Plugin rollback move is ambiguous: {source} and {destination}")
    os.replace(destination, source)


def _undo_plugin_directory(path: Path) -> None:
    try:
        path.rmdir()
    except FileNotFoundError:
        pass


def _prepare_plugin_undo(
    storage: Path, workspace: Path, plugin_id: str, record: dict[str, str | None],
) -> Callable[[], None]:
    kind = record.get("kind")
    if kind == "mkdir":
        target = _publication_recovery_target(storage, plugin_id, _publication_record_string(record, "target"), directory=True)
        return lambda: _undo_plugin_directory(target)
    if kind == "replace":
        target = _publication_recovery_target(storage, plugin_id, _publication_record_string(record, "target"), scope="active")
        if target.name not in _PLUGIN_PUBLISH_SIDECARS and not _canonical_plugin_filename(plugin_id, target.name):
            raise PluginPublicationRecoveryError("Invalid plugin publication replacement path")
        new_identity = _publication_record_identity(record, "after")
        before = saved = backup = None
        if record.get("backup") is not None:
            backup = _publication_work_file(workspace, plugin_id, _publication_record_string(record, "backup"), backup=True)
            before = _publication_record_identity(record, "before")
            saved = _publication_record_identity(record, "saved")
        elif record.get("before") is not None or record.get("saved") is not None:
            raise PluginPublicationRecoveryError("Plugin rollback replacement is missing its backup")
        return lambda: _undo_plugin_replace(target, new_identity, before, backup, saved)
    if kind in ("move", "duplicate"):
        source = _publication_recovery_target(
            storage, plugin_id, _publication_record_string(record, "source"), scope="active", package_only=True,
        )
        original = _publication_record_identity(record, "original")
        if kind == "move":
            destination = _publication_recovery_target(
                storage, plugin_id, _publication_record_string(record, "destination"), scope="history", package_only=True,
            )
        else:
            destination = _publication_work_file(workspace, plugin_id, _publication_record_string(record, "backup"), backup=True)
        return lambda: _undo_plugin_move(source, destination, original)
    raise PluginPublicationRecoveryError("Unknown plugin publication undo operation")


def recover_plugin_publication_files(storage: Path, journal: PluginPublicationJournal) -> str:
    """Restore pending mutations or discard verified staging for a finalized SQLite journal."""
    storage = storage.resolve(strict=True)
    if not storage.is_dir():
        raise NotADirectoryError(storage)
    with plugin_index_write_lock(journal.plugin_id):
        try:
            workspace = _publication_workspace(storage, journal.plugin_id, journal.transaction_id)
            state, records = journal.snapshot()
            if state == "pending":
                if not _path_exists(workspace):
                    raise PluginPublicationRecoveryError("Pending plugin publication workspace is unavailable")
                operations = [_prepare_plugin_undo(storage, workspace, journal.plugin_id, record) for record in records]
                for operation in reversed(operations):
                    operation()
                    journal.undo_completed()
                journal.mark_rolled_back()
                state = "rolled_back"
            elif state not in ("committed", "rolled_back", "staging"):
                raise PluginPublicationRecoveryError("Unexpected plugin publication recovery state")
            if state == "committed":
                _clear_plugin_first_release_marker(_plugin_first_release_marker(storage, journal.plugin_id))
            _clean_publication_workspace(workspace, journal.plugin_id)
            journal.remove()
            return state
        except UploadWorkflowError as exc:
            raise PluginPublicationRecoveryError(exc.message) from exc


class PluginFileTransaction:
    """Record undo operations for the files touched by one plugin publication."""

    def __init__(self, storage: Path, workspace: Path, journal: PluginPublicationJournal | None = None):
        self._storage = storage
        self._workspace = workspace
        self._journal = journal
        self._undo: list[tuple[Path | None, Path]] = []
        self._created_dirs: list[Path] = []

    def _backup_path(self) -> Path:
        return self._workspace / f".backup-{uuid.uuid4().hex}"

    def _validate_path(self, path: Path) -> None:
        try:
            relative_path = path.relative_to(self._storage)
            resolved_path = path.resolve().relative_to(self._storage)
        except ValueError as exc:
            raise UploadWorkflowError("Forbidden plugin publication path", 403) from exc
        if resolved_path.parts != relative_path.parts:
            raise UploadWorkflowError("Forbidden plugin publication path", 403)
        _validate_managed_upload_path(self._storage, relative_path, "Forbidden plugin publication path")

    def _ensure_directory(self, directory: Path) -> None:
        if not _path_exists(directory):
            if self._journal is not None:
                self._journal.record_undo({"kind": "mkdir", "target": directory.relative_to(self._storage).as_posix()})
            directory.mkdir(parents=True)
            self._created_dirs.append(directory)

    def _replace(self, staged: Path, target: Path) -> None:
        self._validate_path(target)
        self._ensure_directory(target.parent)
        if self._journal is not None:
            _sync_file(staged)
        backup = None
        before = None
        if _path_exists(target):
            before = _publication_file_identity(target) if self._journal is not None else None
            backup = self._backup_path()
            _backup_file(target, backup)
            shutil.copymode(target, staged)
        if self._journal is not None:
            self._journal.record_undo({
                "kind": "replace", "target": target.relative_to(self._storage).as_posix(),
                "before": before, "backup": backup.name if backup is not None else None,
                "saved": _publication_file_identity(backup) if backup is not None else None,
                "after": _publication_file_identity(staged),
            })
        os.replace(staged, target)
        self._undo.append((backup, target))

    def move_package(self, source: Path, destination: Path) -> None:
        self._validate_path(source)
        self._validate_path(destination)
        if _path_exists(destination):
            raise OSError(f"Plugin archive destination already exists: {destination}")
        self._ensure_directory(destination.parent)
        if self._journal is not None:
            self._journal.record_undo({
                "kind": "move", "source": source.relative_to(self._storage).as_posix(),
                "destination": destination.relative_to(self._storage).as_posix(), "original": _publication_file_identity(source),
            })
        os.replace(source, destination)
        self._undo.append((destination, source))

    def remove_duplicate(self, source: Path) -> None:
        self._validate_path(source)
        backup = self._backup_path()
        if self._journal is not None:
            self._journal.record_undo({
                "kind": "duplicate", "source": source.relative_to(self._storage).as_posix(), "backup": backup.name,
                "original": _publication_file_identity(source),
            })
        os.replace(source, backup)
        self._undo.append((backup, source))

    def _rollback(self) -> bool:
        restored = True
        for backup, target in reversed(self._undo):
            try:
                if backup is None:
                    target.unlink(missing_ok=True)
                else:
                    os.replace(backup, target)
            except OSError:
                restored = False
                _logger.exception("Failed to restore plugin publication file %s from %s", target, backup)
        for directory in reversed(self._created_dirs):
            try:
                directory.rmdir()
            except FileNotFoundError:
                pass
            except OSError:
                _logger.warning("Could not remove publication directory %s", directory, exc_info=True)
        return restored


def _finish_plugin_publication_journal(storage: Path, journal: PluginPublicationJournal) -> str | None:
    state = None
    try:
        state, _ = journal.snapshot()
        recover_plugin_publication_files(storage, journal)
    except Exception:
        _logger.warning("Plugin publication recovery deferred for %s", journal.plugin_id, exc_info=True)
        try:
            journal.release_owner()
        except Exception:
            _logger.warning("Could not release plugin publication recovery owner", exc_info=True)
    return state


def publish_plugin_files(
    storage: Path,
    plugin_id: str,
    filename: str,
    package_stream: IO[bytes],
    max_size: int,
    *,
    prepare_sidecars: Callable[[Path, Path], None],
    commit: Callable[[PluginFileTransaction], None],
    journal: PluginPublicationJournal | None = None,
) -> None:
    if not is_safe_id(plugin_id) or not _canonical_plugin_filename(plugin_id, filename):
        raise UploadWorkflowError("Invalid plugin package filename", 400)
    if journal is not None and (journal.plugin_id != plugin_id or not re.fullmatch(r"[0-9a-f]{32}", journal.transaction_id)):
        raise UploadWorkflowError("Invalid plugin publication journal", 503)

    storage = storage.resolve()
    plugin_dir = storage / "Plugins" / plugin_id
    target = plugin_dir / filename
    work = None
    keep_recovery_files = False
    journal_handled = False
    try:
        staging = _private_upload_staging(storage, target, _PLUGIN_UPLOAD_STAGING)
        transaction_id = journal.transaction_id if journal is not None else uuid.uuid4().hex
        work = staging / f"publish-{transaction_id}"
        work.mkdir()
        files = PluginFileTransaction(storage, work, journal)
        staged_package = work / filename
        with staged_package.open("xb") as handle:
            size = _stage_plugin_package(package_stream, handle, max_size)
            handle.flush()
            os.fsync(handle.fileno())

        with plugin_index_write_lock(plugin_id):
            try:
                if journal is not None:
                    journal.claim()
                files._validate_path(target)
                files._validate_path(plugin_dir / "LATEST_RELEASE")
                files._validate_path(plugin_dir / "manifest.json")
                _verify_archived_plugin_replay(plugin_history_dir(storage, plugin_id) / filename, staged_package, size)
                prepare_sidecars(plugin_dir, work)
                files._replace(staged_package, target)
                for name in _PLUGIN_PUBLISH_SIDECARS:
                    staged = work / name
                    if staged.is_file():
                        files._replace(staged, plugin_dir / name)
                commit(files)
            except Exception:
                if journal is None:
                    keep_recovery_files = not files._rollback()
                else:
                    journal_handled = True
                    if _finish_plugin_publication_journal(storage, journal) == "committed":
                        return
                raise
            if journal is None:
                _clear_plugin_first_release_marker(_plugin_first_release_marker(storage, plugin_id))
            else:
                journal_handled = True
                if _finish_plugin_publication_journal(storage, journal) != "committed":
                    raise OSError("Plugin publication did not confirm a SQLite commit")
    except Exception as exc:
        if journal is not None and not journal_handled:
            _finish_plugin_publication_journal(storage, journal)
        if isinstance(exc, OSError):
            _logger.warning("Unable to publish plugin files for %s", plugin_id, exc_info=True)
            raise UploadWorkflowError("Plugin publication is temporarily unavailable", 503) from exc
        raise
    finally:
        if journal is None and work is not None and not keep_recovery_files:
            try:
                _clean_publication_workspace(work, plugin_id)
            except OSError:
                _logger.warning("Unable to clean plugin publication staging %s", work, exc_info=True)


@contextmanager
def _guard_plugin_write(plugin_id: str, ensure_plugin_writable: Callable[[str], None] | None) -> Iterator[None]:
    with plugin_index_write_lock(plugin_id):
        if ensure_plugin_writable is not None:
            ensure_plugin_writable(plugin_id)
        yield


@contextmanager
def _lock_plugin_package_upload(
    storage: Path,
    target: Path,
    plugin_id: str,
    extract_package_version: Callable[[str, str], str | None],
    *,
    detect_first_release: bool,
    ensure_plugin_writable: Callable[[str], None] | None,
) -> Iterator[None]:
    with _guard_plugin_write(plugin_id, ensure_plugin_writable):
        pending = _plugin_first_release_marker(storage, plugin_id)
        created = False
        if (
            detect_first_release
            and not _path_exists(pending)
            and not _path_exists(target.parent / _LATEST_RELEASE)
            and not _has_canonical_plugin_package(target.parent, plugin_id, extract_package_version)
            and not _has_canonical_plugin_package(plugin_history_dir(storage, plugin_id), plugin_id, extract_package_version)
        ):
            with pending.open("xb") as handle:
                handle.write(b"pending\n")
                handle.flush()
                os.fsync(handle.fileno())
            created = True
        try:
            yield
        except Exception:
            if created and not _path_exists(target):
                _clear_plugin_first_release_marker(pending)
            raise


def store_legacy_upload(
    *,
    storage: Path,
    raw_filepath: str,
    stream: IO[bytes],
    max_size: int,
    normalize_relative_path: Callable[[str], str],
    authorize_upload: Callable[[str], None],
    validate_plugin_id: Callable[[str], bool],
    extract_package_version: Callable[[str, str], str | None],
    reconcile_plugin_package_history: Callable[[str], list[dict[str, str]]],
    refresh_related_caches: Callable[..., None],
    is_root_release_file: Callable[[Path], bool] | None = None,
    reconcile_app_release_history: Callable[[], list[dict[str, str]]] | None = None,
    is_release_catalog_path: Callable[[str], bool] | None = None,
    prune_update_packages: Callable[[Path], object] | None = None,
    on_upload_complete: Callable[[str], None] | None = None,
    publish_latest_version: Callable[[str], None] | None = None,
    publish_plugin_version: Callable[[str, str], None] | None = None,
    publish_download_assistant: Callable[[int], None] | None = None,
    publish_changelog: Callable[[ChangelogSource], None] | None = None,
    ensure_plugin_writable: Callable[[str], None] | None = None,
) -> LegacyUploadResult:
    upload_path = _normalize_upload_filepath(raw_filepath)
    normalized = normalize_relative_path(upload_path)
    if not normalized:
        raise UploadWorkflowError("Upload path is required", 400)

    parts = PurePosixPath(normalized).parts
    if not parts:
        raise UploadWorkflowError("Upload path is required", 400)
    relative_path = Path(*parts)
    storage = storage.resolve()
    target = (storage / relative_path).resolve()
    try:
        resolved_path = target.relative_to(storage)
    except ValueError as exc:
        raise UploadWorkflowError("Forbidden upload path", 403) from exc

    if any(part.endswith((".", " ")) for part in parts):
        raise UploadWorkflowError("Forbidden upload path", 403)
    resolved_top = resolved_path.parts[0].casefold() if resolved_path.parts else ""
    if parts[0].casefold() == _PLUGIN_UPLOAD_STAGING or resolved_top == _PLUGIN_UPLOAD_STAGING:
        raise UploadWorkflowError("Forbidden upload path", 403)

    plugin_id = parts[1] if len(parts) >= 3 and parts[0] == "Plugins" else None
    publishing_plugin_release = False
    if publish_plugin_version is not None:
        publishing_plugin_release = (
            plugin_id is not None
            and len(parts) == 3
            and parts[2] == _LATEST_RELEASE
            and resolved_path.parts == parts
            and upload_path == normalized
            and raw_filepath == raw_filepath.strip()
        )
        if not publishing_plugin_release:
            plugin_marker = f"Plugins/{plugin_id}/{_LATEST_RELEASE}" if plugin_id is not None else None
            if (
                _is_plugin_marker_path(parts)
                or _is_plugin_marker_path(resolved_path.parts)
                or (plugin_marker is not None and _is_protected_upload_alias(normalized, target, plugin_marker, storage / plugin_marker))
            ):
                raise UploadWorkflowError("Forbidden plugin release upload path", 403)

    publishing_latest_release = False
    if publish_latest_version is not None:
        marker = storage / _LATEST_RELEASE
        publishing_latest_release = (
            upload_path == normalized == _LATEST_RELEASE
            and raw_filepath == raw_filepath.strip()
            and target == marker
        )
        if not publishing_latest_release and _is_protected_upload_alias(normalized, target, _LATEST_RELEASE, marker):
            raise UploadWorkflowError("Forbidden upload path", 403)

    publishing_assistant = False
    if publish_download_assistant is not None:
        if parts[0].casefold() == _ASSISTANT_UPLOAD_STAGING:
            raise UploadWorkflowError("Forbidden upload path", 403)
        assistant = storage / SETUP_RELATIVE_PATH
        publishing_assistant = (
            upload_path == normalized == SETUP_RELATIVE_PATH
            and raw_filepath == raw_filepath.strip()
            and target == assistant
        )
        if not publishing_assistant and _is_protected_upload_alias(normalized, target, SETUP_RELATIVE_PATH, assistant):
            raise UploadWorkflowError("Forbidden upload path", 403)

    publishing_changelog = False
    if publish_changelog is not None:
        if _CHANGELOG_UPLOAD_STAGING in {parts[0].casefold(), resolved_top}:
            raise UploadWorkflowError("Forbidden upload path", 403)
        changelog = storage / APP_CHANGELOG_PATH
        publishing_changelog = (
            upload_path == normalized == APP_CHANGELOG_PATH
            and raw_filepath == raw_filepath.strip()
            and target == changelog
        )
        if not publishing_changelog and _is_protected_upload_alias(normalized, target, APP_CHANGELOG_PATH, changelog):
            raise UploadWorkflowError("Forbidden changelog upload path", 403)

    required_scope = "admin:*"
    if resolved_path == relative_path:
        if plugin_id:
            required_scope = "plugin:publish"
        elif (len(parts) == 1 and is_public_storage_root_file(parts[0])) or (
            len(parts) >= 2 and parts[0] in {"Update", "Tool", "Spectrum"}
        ):
            required_scope = "release:publish"
    authorize_upload(required_scope)

    if is_release_catalog_path is not None:
        release_upload = is_release_catalog_path(normalized)
        if release_upload or (relative_path != resolved_path and is_release_catalog_path(resolved_path.as_posix())):
            if relative_path != resolved_path:
                raise UploadWorkflowError("Forbidden release upload path", 403)
            _validate_managed_upload_path(storage, relative_path, "Forbidden release upload path")

    is_plugin_package = bool(plugin_id and target.suffix.lower() == ".cvxp")
    if plugin_id and not validate_plugin_id(plugin_id):
        raise UploadWorkflowError("Invalid plugin_id in upload path", 400)
    if is_plugin_package:
        version = extract_package_version(target.name, plugin_id)
        if not version:
            raise UploadWorkflowError("Invalid plugin package filename", 400)

    if publish_latest_version is not None and publishing_latest_release:
        target.parent.mkdir(parents=True, exist_ok=True)
        total = _store_latest_release(target, stream, max_size, publish_latest_version)
    elif publish_plugin_version is not None and publishing_plugin_release and plugin_id is not None:
        try:
            _validate_managed_upload_path(storage, relative_path, "Forbidden plugin release upload path")
            total = _store_latest_release(
                target, stream, max_size, lambda version: publish_plugin_version(plugin_id, version),
                publication_lock=_guard_plugin_write(plugin_id, ensure_plugin_writable),
                prepare_staging=lambda: _private_upload_staging(storage, target, _PLUGIN_UPLOAD_STAGING),
            )
        except OSError as exc:
            _logger.warning("Unable to store plugin release marker for %s", plugin_id, exc_info=True)
            raise UploadWorkflowError("Plugin publication is temporarily unavailable", 503) from exc
        _clear_plugin_first_release_marker(_plugin_first_release_marker(storage, plugin_id))
    elif publish_download_assistant is not None and publishing_assistant:
        total = _store_download_assistant(storage, target, stream, max_size, publish_download_assistant)
    elif publish_changelog is not None and publishing_changelog:
        total = _store_app_changelog(storage, target, stream, max_size, publish_changelog)
    elif is_plugin_package:
        canonical = len(parts) == 3 and resolved_path.parts == parts
        archive = plugin_history_dir(storage, plugin_id) / target.name
        total = _commit_staged_upload(
            target,
            lambda staged: _stage_plugin_package(stream, staged, max_size),
            lambda _total: reconcile_plugin_package_history(plugin_id),
            staging_directory=_private_upload_staging(storage, target, _PLUGIN_UPLOAD_STAGING),
            publication_lock=_lock_plugin_package_upload(
                storage, target, plugin_id, extract_package_version,
                detect_first_release=publish_plugin_version is not None and canonical,
                ensure_plugin_writable=ensure_plugin_writable,
            ),
            rollback_on_failure=False,
            verify_staged=(lambda staged, size: _verify_archived_plugin_replay(archive, staged, size)) if canonical else None,
        )
    else:
        resolved_parts = resolved_path.parts
        target_plugin_id = resolved_parts[1] if resolved_top == "plugins" and len(resolved_parts) >= 3 else plugin_id
        if resolved_top == "history" and len(resolved_parts) >= 4 and resolved_parts[1].casefold() == "plugins":
            target_plugin_id = resolved_parts[2]
        upload_lock = _guard_plugin_write(target_plugin_id, ensure_plugin_writable) if target_plugin_id else nullcontext()
        with upload_lock:
            target.parent.mkdir(parents=True, exist_ok=True)
            try:
                with target.open("wb") as file_handle:
                    total = _stream_upload(stream, file_handle, max_size)
            except UploadTooLargeError:
                target.unlink(missing_ok=True)
                raise

    if reconcile_app_release_history is not None and is_root_release_file is not None and is_root_release_file(target):
        reconcile_app_release_history()
    if prune_update_packages is not None and parts and parts[0] == "Update":
        prune_update_packages(storage)
    refresh_related_caches(
        plugin_id=plugin_id,
        relative_path=normalized,
    )

    if on_upload_complete is not None and not publishing_plugin_release:
        try:
            on_upload_complete(normalized)
        except Exception as exc:
            print(f"[upload] on_upload_complete callback failed: {exc}")

    return LegacyUploadResult(
        normalized_path=normalized,
        target=target,
        plugin_id=plugin_id,
        bytes_written=total,
    )


