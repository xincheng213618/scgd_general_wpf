from __future__ import annotations

import filecmp
import re
import stat
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

_UPDATE_PACKAGE_RE = re.compile(r"^ColorVision-Update-\[(\d+\.\d+\.\d+\.\d+)]\.cvx$", re.IGNORECASE)


def parse_version_tuple(version: str) -> tuple[int, ...]:
    return tuple(int(part) for part in version.split("."))


def parse_update_filename(name: str) -> dict[str, Any] | None:
    match = _UPDATE_PACKAGE_RE.match(name)
    if not match:
        return None
    version = match.group(1)
    version_parts = parse_version_tuple(version)
    return {
        "filename": name,
        "version": version,
        "version_tuple": version_parts,
        "branch": ".".join(str(part) for part in version_parts[:3]),
        "fix": version_parts[3],
    }


def parse_update_package(path: Path, storage: Path | None = None) -> dict[str, Any] | None:
    parsed = parse_update_filename(path.name)
    if not parsed or not path.is_file():
        return None

    try:
        stat = path.stat()
    except OSError:
        return None

    relative_path = path.name
    if storage is not None:
        try:
            relative_path = path.relative_to(storage).as_posix()
        except ValueError:
            relative_path = path.name

    return {
        **parsed,
        "size": stat.st_size,
        "modified": datetime.fromtimestamp(stat.st_mtime, tz=timezone.utc).isoformat(),
        "relative_path": relative_path,
        "path": path,
    }


def _is_regular_layout_entry(metadata, predicate) -> bool:
    return predicate(metadata.st_mode) and not getattr(metadata, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT


def repair_update_storage_layout(storage: Path) -> list[dict[str, str]]:
    legacy_root = storage / "ColorVision"
    legacy_update_dir = legacy_root / "Update"
    canonical_update_dir = storage / "Update"
    moved: list[dict[str, str]] = []
    try:
        if not all(_is_regular_layout_entry(directory.lstat(), stat.S_ISDIR) for directory in (legacy_root, legacy_update_dir)):
            return moved
    except FileNotFoundError:
        return moved

    canonical_update_dir.mkdir(exist_ok=True)
    if not _is_regular_layout_entry(canonical_update_dir.lstat(), stat.S_ISDIR):
        raise OSError(f"Update directory is unavailable or an alias: {canonical_update_dir}")
    for entry in sorted(legacy_update_dir.iterdir(), key=lambda item: item.name.lower()):
        source = entry.lstat()
        if not _is_regular_layout_entry(source, stat.S_ISREG):
            continue

        target = canonical_update_dir / entry.name
        try:
            current = target.lstat()
        except FileNotFoundError:
            current = None
        if current is not None:
            try:
                if (_is_regular_layout_entry(current, stat.S_ISREG) and current.st_size == source.st_size
                        and filecmp.cmp(entry, target, shallow=False)):
                    entry.unlink(missing_ok=True)
                    moved.append(
                        {
                            "from": entry.relative_to(storage).as_posix(),
                            "to": target.relative_to(storage).as_posix(),
                        }
                    )
                    continue
            except OSError:
                continue

            stamp = datetime.now(timezone.utc).strftime("%Y%m%d%H%M%S%f")
            target = canonical_update_dir / f"{entry.stem}-{stamp}{entry.suffix}"

        entry.replace(target)
        moved.append(
            {
                "from": entry.relative_to(storage).as_posix(),
                "to": target.relative_to(storage).as_posix(),
            }
        )

    try:
        if legacy_update_dir.exists() and not any(legacy_update_dir.iterdir()):
            legacy_update_dir.rmdir()
    except OSError:
        pass

    try:
        if legacy_root.exists() and not any(legacy_root.iterdir()):
            legacy_root.rmdir()
    except OSError:
        pass

    return moved


def scan_update_packages(storage: Path) -> tuple[list[dict[str, Any]], list[dict[str, Any]]]:
    repair_update_storage_layout(storage)
    update_dir = storage / "Update"
    canonical: list[dict[str, Any]] = []
    others: list[dict[str, Any]] = []
    if not update_dir.is_dir():
        return canonical, others

    for entry in sorted(update_dir.iterdir(), key=lambda item: item.name.lower()):
        if entry.name.startswith("."):
            continue
        package = parse_update_package(entry, storage)
        if package:
            canonical.append(package)
        elif entry.is_file():
            stat = entry.stat()
            others.append(
                {
                    "filename": entry.name,
                    "relative_path": entry.relative_to(storage).as_posix(),
                    "size": stat.st_size,
                    "modified": datetime.fromtimestamp(stat.st_mtime, tz=timezone.utc).isoformat(),
                }
            )

    canonical.sort(key=lambda item: (item["version_tuple"], item["modified"]), reverse=True)
    others.sort(key=lambda item: item["modified"], reverse=True)
    return canonical, others


def _read_published_version(storage: Path) -> tuple[int, ...] | None:
    try:
        return parse_published_update_version((storage / "LATEST_RELEASE").read_text(encoding="utf-8").strip())
    except (OSError, ValueError):
        return None


def parse_published_update_version(version: str | None) -> tuple[int, ...] | None:
    return parse_version_tuple(version) if version and re.fullmatch(r"\d+(?:\.\d+){3}", version) else None


def determine_retained_update_filenames(
    packages: list[dict[str, Any]], *, published_version: tuple[int, ...] | None = None,
) -> set[str]:
    if not packages:
        return set()

    retained = {packages[0]["filename"]}
    retained.update(package["filename"] for package in packages if package["fix"] == 1)
    if published_version is not None:
        # Keep the offered package and the preceding one for clients with an existing update plan.
        package_versions = [(package["filename"], parse_version_tuple(package["version"])) for package in packages]
        published_versions = sorted({version for _, version in package_versions if version <= published_version}, reverse=True)
        retained.update(filename for filename, version in package_versions if version in published_versions[:2])
    return retained


def prune_update_packages(storage: Path) -> dict[str, Any]:
    canonical_packages, other_files = scan_update_packages(storage)
    retained_filenames = determine_retained_update_filenames(
        canonical_packages, published_version=_read_published_version(storage),
    )
    deleted: list[str] = []

    for package in canonical_packages:
        if package["filename"] in retained_filenames:
            continue
        try:
            package["path"].unlink(missing_ok=True)
            deleted.append(package["filename"])
        except OSError:
            continue

    retained_packages = [
        package for package in canonical_packages if package["filename"] in retained_filenames
    ]
    retained_packages.sort(key=lambda item: (item["version_tuple"], item["modified"]), reverse=True)

    return {
        "retained": retained_packages,
        "deleted": deleted,
        "other_files": other_files,
    }


def build_update_summary(
    canonical_packages: list[dict[str, Any]], other_files: list[dict[str, Any]], *, storage: Path | None = None,
    published_version: str | None = None,
) -> dict[str, Any]:
    version_tuple = _read_published_version(storage) if storage is not None else parse_published_update_version(published_version)
    retained_filenames = determine_retained_update_filenames(canonical_packages, published_version=version_tuple)
    retained_count = sum(1 for package in canonical_packages if package["filename"] in retained_filenames)
    return {
        "canonical_count": len(canonical_packages),
        "retained_count": retained_count,
        "other_file_count": len(other_files),
        "latest_version": canonical_packages[0]["version"] if canonical_packages else "",
    }


