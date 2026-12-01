from __future__ import annotations

import re
import stat
from pathlib import Path, PurePosixPath

from flask import abort


_SAFE_ID_RE = re.compile(r"^[A-Za-z0-9_\-]+$")
_SAFE_VERSION_RE = re.compile(r"^[0-9]+(\.[0-9]+)*$")


def is_safe_id(value: str) -> bool:
    return bool(value) and _SAFE_ID_RE.match(value) is not None


def is_safe_version(value: str) -> bool:
    return bool(value) and _SAFE_VERSION_RE.match(value) is not None


def sanitize_filename(filename: str) -> str:
    name = Path(filename).name
    return re.sub(r'[/\\:*?"<>|]', "_", name)


def normalize_relative_path(relative_path: str) -> str:
    normalized_input = (relative_path or "").replace("\\", "/").strip()
    if not normalized_input:
        return ""

    pure_path = PurePosixPath(normalized_input)
    if pure_path.is_absolute() or ":" in normalized_input:
        abort(403)

    parts: list[str] = []
    for part in pure_path.parts:
        if part in ("", "."):
            continue
        if part == "..":
            abort(403)
        parts.append(part)
    return "/".join(parts)


def storage_target(storage: Path, relative_path: str) -> Path:
    normalized = normalize_relative_path(relative_path)
    return storage / Path(*PurePosixPath(normalized).parts)


def resolve_legacy_update_file(storage: Path, relative_path: str) -> Path | None:
    """Read one file in the old update layout without moving anything."""
    parts = PurePosixPath(relative_path).parts
    if len(parts) != 2 or Path(parts[0]) != Path("Update") or parts[1].startswith("."):
        return None

    try:
        root = storage.resolve(strict=True)
        legacy_root = root / "ColorVision"
        update_directory = legacy_root / "Update"
        for directory in (legacy_root, update_directory):
            metadata = directory.lstat()
            if not stat.S_ISDIR(metadata.st_mode) or (
                getattr(metadata, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
            ):
                return None

        candidate = update_directory / parts[1]
        metadata = candidate.lstat()
        if (
            not stat.S_ISREG(metadata.st_mode)
            or metadata.st_nlink > 1
            or getattr(metadata, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
            or candidate.resolve(strict=True) != candidate
        ):
            return None
        return candidate
    except (FileNotFoundError, NotADirectoryError):
        return None


def resolve_storage_file(
    storage: Path,
    relative_path: str,
    *,
    legacy_update_fallback: bool = False,
) -> Path:
    normalized = normalize_relative_path(relative_path)
    target = storage / Path(*PurePosixPath(normalized).parts)

    try:
        target.resolve().relative_to(storage.resolve())
    except ValueError:
        abort(403)

    if not target.exists():
        if legacy_update_fallback:
            legacy_update = resolve_legacy_update_file(storage, normalized)
            if legacy_update is not None:
                return legacy_update
        abort(404)
    if not target.is_file():
        abort(404)
    return target

