from __future__ import annotations

import hashlib
import json
import os
import re
import shutil
import uuid
import zipfile
from dataclasses import dataclass
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Callable

_SAFE_ID_RE = re.compile(r"^[A-Za-z0-9_\-]+$")
_PACKAGE_HASH_CACHE_TTL_SECONDS = 7 * 24 * 60 * 60
_MAX_PACKAGE_MANIFEST_BYTES = 1024 * 1024
_PLUGIN_CATALOG_CACHE_KEY = "plugin_catalog:v1"
_PLUGIN_CATALOG_CACHE_TTL_SECONDS = 30 * 24 * 60 * 60
_PLUGIN_CATALOG_SIGNATURE_PREFIX = "plugin-catalog:v2:"


def is_safe_plugin_id(value: str) -> bool:
    return bool(value) and _SAFE_ID_RE.match(value) is not None


def read_text_file(path: Path) -> str | None:
    try:
        return path.read_text(encoding="utf-8").strip()
    except (OSError, UnicodeDecodeError):
        return None


def version_tuple(version_string: str) -> tuple[int, ...]:
    return tuple(int(part) for part in version_string.split(".") if part.isdigit())


def plugin_history_dir(storage: Path, plugin_id: str) -> Path:
    return storage / "History" / "Plugins" / plugin_id


def _compute_file_hash(file_path: Path) -> str | None:
    file_hash = hashlib.sha256()
    try:
        with open(file_path, "rb") as fh:
            for chunk in iter(lambda: fh.read(8192), b""):
                file_hash.update(chunk)
    except OSError:
        return None
    return file_hash.hexdigest()


def _package_hash_cache_key(relative_path: str) -> str:
    return f"plugin_package_hash:v1:{relative_path}"


def _get_cached_file_hash(
    file_path: Path,
    relative_path: str,
    stat,
    *,
    get_cache_entry: Callable[..., dict[str, Any] | None] | None,
    set_cache_entry: Callable[..., None] | None,
) -> str | None:
    if get_cache_entry is None or set_cache_entry is None:
        return _compute_file_hash(file_path)

    signature = f"{stat.st_mtime_ns}:{stat.st_size}"
    cached = get_cache_entry(_package_hash_cache_key(relative_path), signature=signature)
    if cached:
        cached_value = cached.get("value")
        if isinstance(cached_value, str) and cached_value:
            return cached_value

    file_hash = _compute_file_hash(file_path)
    if file_hash:
        set_cache_entry(
            _package_hash_cache_key(relative_path),
            file_hash,
            ttl_seconds=_PACKAGE_HASH_CACHE_TTL_SECONDS,
            signature=signature,
        )
    return file_hash


def plugin_package_from_file(
    storage: Path,
    file_path: Path,
    plugin_id: str,
    source: str,
    *,
    include_hash: bool = False,
    get_cache_entry: Callable[..., dict[str, Any] | None] | None = None,
    set_cache_entry: Callable[..., None] | None = None,
) -> dict[str, Any] | None:
    if file_path.suffix.lower() != ".cvxp":
        return None

    match = re.match(rf"^{re.escape(plugin_id)}-(.+)\.cvxp$", file_path.name, re.IGNORECASE)
    version = match.group(1) if match else file_path.stem
    try:
        stat = file_path.stat()
    except OSError:
        return None

    try:
        relative_path = file_path.relative_to(storage).as_posix()
    except ValueError:
        relative_path = file_path.name

    package: dict[str, Any] = {
        "version": version,
        "filename": file_path.name,
        "size": stat.st_size,
        "source": source,
        "relative_path": relative_path,
        "modified": datetime.fromtimestamp(stat.st_mtime, tz=timezone.utc).isoformat(),
    }
    if include_hash:
        file_hash = _get_cached_file_hash(
            file_path,
            relative_path,
            stat,
            get_cache_entry=get_cache_entry,
            set_cache_entry=set_cache_entry,
        )
        if file_hash:
            package["fileHash"] = file_hash
    return package


def package_sort_key(package: dict[str, Any]) -> tuple[tuple[int, ...], str, str]:
    return (
        version_tuple(str(package.get("version") or "")),
        str(package.get("modified") or ""),
        str(package.get("filename") or "").lower(),
    )


def scan_plugin_package_sets(
    storage: Path,
    plugin_id: str,
    *,
    include_hash: bool = False,
    get_cache_entry: Callable[..., dict[str, Any] | None] | None = None,
    set_cache_entry: Callable[..., None] | None = None,
) -> tuple[list[dict[str, Any]], list[dict[str, Any]]]:
    plugin_dir = storage / "Plugins" / plugin_id
    history_dir = plugin_history_dir(storage, plugin_id)
    current_packages: list[dict[str, Any]] = []
    historical_packages: list[dict[str, Any]] = []
    latest_release = read_text_file(plugin_dir / "LATEST_RELEASE") if plugin_dir.is_dir() else None

    if plugin_dir.is_dir():
        for file_path in plugin_dir.iterdir():
            package = plugin_package_from_file(
                storage,
                file_path,
                plugin_id,
                "current",
                include_hash=include_hash,
                get_cache_entry=get_cache_entry,
                set_cache_entry=set_cache_entry,
            )
            if package:
                if latest_release and package["version"] != latest_release:
                    package["source"] = "archive"
                    historical_packages.append(package)
                else:
                    current_packages.append(package)

    if history_dir.is_dir():
        for file_path in history_dir.iterdir():
            package = plugin_package_from_file(
                storage,
                file_path,
                plugin_id,
                "archive",
                include_hash=include_hash,
                get_cache_entry=get_cache_entry,
                set_cache_entry=set_cache_entry,
            )
            if package:
                historical_packages.append(package)

    current_packages.sort(key=package_sort_key, reverse=True)
    historical_packages.sort(key=package_sort_key, reverse=True)
    return current_packages, historical_packages


def plugin_signature(storage: Path, plugin_id: str) -> str:
    plugin_dir = storage / "Plugins" / plugin_id
    history_dir = plugin_history_dir(storage, plugin_id)
    parts: list[str] = []
    try:
        dir_stat = plugin_dir.stat()
        parts.append(f"dir:{dir_stat.st_mtime_ns}")
    except OSError:
        return "missing"

    try:
        entries = sorted(plugin_dir.iterdir(), key=lambda item: item.name.lower())
    except OSError:
        return "unreadable"

    for entry in entries:
        if entry.name.startswith("."):
            continue
        try:
            stat = entry.stat()
        except OSError:
            continue
        parts.append(f"{entry.name}:{'d' if entry.is_dir() else 'f'}:{stat.st_mtime_ns}:{stat.st_size}")

    if history_dir.is_dir():
        try:
            history_entries = sorted(history_dir.iterdir(), key=lambda item: item.name.lower())
        except OSError:
            history_entries = []
        for entry in history_entries:
            if entry.name.startswith("."):
                continue
            try:
                stat = entry.stat()
            except OSError:
                continue
            parts.append(f"history:{entry.name}:{stat.st_mtime_ns}:{stat.st_size}")

    return "|".join(parts)


def _signature_directory_entries(directory: Path, *, strict: bool, required: bool = False) -> list[os.DirEntry] | None:
    try:
        with os.scandir(directory) as entries:
            return list(entries)
    except FileNotFoundError:
        if required:
            raise
    except OSError:
        if strict:
            raise
    return None


def _signature_entry_stat(entry: os.DirEntry, *, strict: bool) -> os.stat_result | None:
    try:
        # NTFS directory enumeration can lag a just-completed same-name overwrite.
        return Path(entry.path).stat()
    except FileNotFoundError:
        return None
    except OSError:
        if strict:
            raise
        return None


def plugin_summary_signature(storage: Path, plugin_id: str, *, strict: bool = False) -> str:
    """Return a metadata-only signature for every summary input.

    Package contents are intentionally never opened or hashed here.  The
    catalog checker only needs a cheap change detector; package hashing stays
    in the index refresh path where it can be cached and accounted for.
    """
    plugin_dir = storage / "Plugins" / plugin_id
    history_dir = plugin_history_dir(storage, plugin_id)
    current_entries = _signature_directory_entries(plugin_dir, strict=strict, required=strict) or []
    entries_by_name = {os.path.normcase(entry.name): entry for entry in current_entries}
    parts: list[str] = []
    for name in (
        "LATEST_RELEASE",
        "manifest.json",
        "PackageIcon.png",
        "README.md",
        "CHANGELOG.md",
    ):
        entry = entries_by_name.get(os.path.normcase(name))
        metadata = _signature_entry_stat(entry, strict=strict) if entry is not None else None
        parts.append(f"{name}:{metadata.st_size}:{metadata.st_mtime_ns}" if metadata is not None else f"{name}:missing")

    history_entries = _signature_directory_entries(history_dir, strict=strict)
    for label, entries in (("current", current_entries), ("history", history_entries or [])):
        packages = sorted(
            (entry for entry in entries if os.path.normcase(entry.name).endswith(".cvxp")),
            key=lambda entry: entry.name.lower(),
        )
        for entry in packages:
            metadata = _signature_entry_stat(entry, strict=strict)
            if metadata is not None:
                parts.append(f"{label}:{entry.name}:{metadata.st_size}:{metadata.st_mtime_ns}")
    if history_entries is None:
        parts.append("history:missing")

    return "|".join(parts)


@dataclass(frozen=True)
class PluginCatalogInventory:
    signatures: dict[str, str]
    digests: dict[str, str]
    signature: str


def scan_plugin_catalog(storage: Path) -> PluginCatalogInventory:
    """Capture a complete metadata inventory without opening package or sidecar contents."""
    with os.scandir(storage / "Plugins") as entries:
        plugin_ids = sorted((entry.name for entry in entries if entry.is_dir()), key=str.lower)
    signatures = {plugin_id: plugin_summary_signature(storage, plugin_id, strict=True) for plugin_id in plugin_ids}
    digests = {plugin_id: hashlib.sha256(signature.encode()).hexdigest() for plugin_id, signature in signatures.items()}
    signature = _PLUGIN_CATALOG_SIGNATURE_PREFIX + json.dumps(digests, ensure_ascii=True, sort_keys=True, separators=(",", ":"))
    return PluginCatalogInventory(signatures, digests, signature)


def read_plugin_catalog_signature(signature: str | None) -> dict[str, str] | None:
    """Read the verified inventory digests, or request a full refresh for old signatures."""
    if not isinstance(signature, str) or not signature.startswith(_PLUGIN_CATALOG_SIGNATURE_PREFIX):
        return None
    try:
        value = json.loads(signature[len(_PLUGIN_CATALOG_SIGNATURE_PREFIX):])
    except ValueError:
        return None
    if not isinstance(value, dict) or not all(isinstance(digest, str) and re.fullmatch(r"[0-9a-f]{64}", digest) for digest in value.values()):
        return None
    return value


def plugin_catalog_signature(storage: Path) -> str:
    try:
        return scan_plugin_catalog(storage).signature
    except FileNotFoundError:
        return "missing"


def _apply_download_counts(
    items: list[dict[str, Any]],
    download_counts: dict[str, int],
) -> list[dict[str, Any]]:
    counted_items: list[dict[str, Any]] = []
    for item in items:
        counted_item = dict(item)
        plugin_id = str(counted_item.get("id") or "")
        counted_item["total_downloads"] = download_counts.get(plugin_id, 0)
        counted_items.append(counted_item)
    return counted_items


def _cached_catalog_items(cached: dict[str, Any] | None) -> list[dict[str, Any]] | None:
    if not cached:
        return None
    raw_items = cached.get("value")
    if not isinstance(raw_items, list):
        return None
    return [dict(item) for item in raw_items if isinstance(item, dict)]


def _set_plugin_catalog_cache(
    items: list[dict[str, Any]],
    *,
    set_cache_entry: Callable[..., None],
) -> None:
    set_cache_entry(
        _PLUGIN_CATALOG_CACHE_KEY,
        items,
        ttl_seconds=_PLUGIN_CATALOG_CACHE_TTL_SECONDS,
    )


def _iter_package_files(directory: Path) -> list[Path]:
    if not directory.is_dir():
        return []

    files: list[Path] = []
    try:
        for file_path in directory.iterdir():
            if file_path.suffix.lower() != ".cvxp":
                continue
            if file_path.is_file():
                files.append(file_path)
    except OSError:
        return []
    return files


def _latest_current_package(storage: Path, plugin_id: str) -> dict[str, Any] | None:
    plugin_dir = storage / "Plugins" / plugin_id
    latest: dict[str, Any] | None = None
    for file_path in _iter_package_files(plugin_dir):
        package = plugin_package_from_file(storage, file_path, plugin_id, "current", include_hash=False)
        if not package:
            continue
        if latest is None or (package["modified"], package["version"]) > (latest["modified"], latest["version"]):
            latest = package
    return latest


def _count_plugin_packages(directory: Path) -> int:
    return len(_iter_package_files(directory))


def _latest_package_path(directory: Path) -> Path | None:
    latest_path: Path | None = None
    latest_key: tuple[int, str] | None = None
    for file_path in _iter_package_files(directory):
        try:
            stat = file_path.stat()
        except OSError:
            continue
        candidate_key = (stat.st_mtime_ns, file_path.name.lower())
        if latest_key is None or candidate_key > latest_key:
            latest_key = candidate_key
            latest_path = file_path
    return latest_path


def _load_manifest(manifest_path: Path) -> dict[str, Any]:
    if not manifest_path.exists():
        return {}
    try:
        with open(manifest_path, encoding="utf-8") as f:
            return json.load(f)
    except (json.JSONDecodeError, OSError):
        return {}


def _normalize_manifest_keys(manifest: dict[str, Any]) -> dict[str, Any]:
    normalized: dict[str, Any] = {}
    for key, value in manifest.items():
        if not isinstance(key, str):
            continue
        lowered = key.lower()
        if lowered == "pluginid":
            lowered = "id"
        if lowered == "requiresversion":
            lowered = "requires"
        normalized[lowered] = value
    return normalized


def _archive_cache_key(relative_path: str) -> str:
    return f"plugin_archive_meta:v1:{relative_path}"


def _read_zip_text_file(archive: zipfile.ZipFile, member_name: str) -> str | None:
    try:
        raw = archive.read(member_name)
    except KeyError:
        return None
    for encoding in ("utf-8-sig", "utf-8", "gb18030"):
        try:
            return raw.decode(encoding).strip()
        except UnicodeDecodeError:
            continue
    return raw.decode("utf-8", errors="ignore").strip()


def _archive_member_map(archive: zipfile.ZipFile) -> dict[str, str]:
    member_map: dict[str, str] = {}
    for name in archive.namelist():
        if name.endswith("/"):
            continue
        basename = Path(name).name.lower()
        member_map.setdefault(basename, name)
    return member_map


def read_package_manifest_requirement(archive: zipfile.ZipFile) -> str | None:
    manifest_name = _archive_member_map(archive).get("manifest.json")
    if manifest_name is None or archive.getinfo(manifest_name).file_size > _MAX_PACKAGE_MANIFEST_BYTES:
        return None
    manifest_text = _read_zip_text_file(archive, manifest_name)
    manifest = json.loads(manifest_text) if manifest_text else None
    if not isinstance(manifest, dict):
        return None
    requirement = _normalize_manifest_keys(manifest).get("requires")
    return requirement.strip() if isinstance(requirement, str) else None


def _read_package_requirement(package_path: Path) -> str | None:
    try:
        with zipfile.ZipFile(package_path) as archive:
            return read_package_manifest_requirement(archive)
    except (OSError, RuntimeError, zipfile.BadZipFile, json.JSONDecodeError):
        return None


def get_plugin_package_requirements(
    storage: Path,
    plugin_id: str,
    detail: dict[str, Any],
    *,
    get_cache_entry: Callable[..., dict[str, Any] | None],
    set_cache_entry: Callable[..., None],
) -> dict[str, str]:
    # The current release's sidecar may supply the publisher's requirement.
    # Historical packages have to carry their own requirement.
    packages = [
        package for package in detail["all_packages"]
        if package["version"] != detail["version"] or not detail["requires"]
    ]
    if not packages:
        return {}

    signature_fields = [
        (package["relative_path"], package["modified"], package["size"], package.get("fileHash"))
        for package in packages
    ]
    signature = hashlib.sha256(json.dumps(signature_fields).encode("utf-8")).hexdigest()
    cache_key = f"plugin_package_requires:v1:{plugin_id}"
    cached = get_cache_entry(cache_key, signature=signature)
    if cached is not None:
        return dict(cached["value"])

    root = storage.resolve()
    parents = {Path("Plugins") / plugin_id, Path("History") / "Plugins" / plugin_id}
    requirements: dict[str, str] = {}
    for package in packages:
        relative_path = package["relative_path"]
        path = Path(relative_path)
        if path.parent not in parents or path.suffix.lower() != ".cvxp":
            continue
        package_path = root / path
        try:
            if package_path.resolve() != package_path:
                continue
        except (OSError, RuntimeError):
            continue
        requirement = _read_package_requirement(package_path)
        if requirement is not None:
            requirements[relative_path] = requirement

    set_cache_entry(cache_key, requirements, ttl_seconds=86400, signature=signature)
    return requirements


def _select_preferred_package_path(storage: Path, plugin_id: str, latest_version: str) -> Path | None:
    plugin_dir = storage / "Plugins" / plugin_id
    history_dir = plugin_history_dir(storage, plugin_id)
    preferred_name = f"{plugin_id}-{latest_version}.cvxp" if latest_version else ""

    if preferred_name and (plugin_dir / preferred_name).is_file():
        return plugin_dir / preferred_name

    current_latest = None
    current_key = None
    for file_path in _iter_package_files(plugin_dir):
        package = plugin_package_from_file(storage, file_path, plugin_id, "current", include_hash=False)
        if not package:
            continue
        candidate_key = package_sort_key(package)
        if current_key is None or candidate_key > current_key:
            current_key = candidate_key
            current_latest = file_path
    if current_latest:
        return current_latest

    history_latest = None
    history_key = None
    for file_path in _iter_package_files(history_dir):
        package = plugin_package_from_file(storage, file_path, plugin_id, "archive", include_hash=False)
        if not package:
            continue
        candidate_key = package_sort_key(package)
        if history_key is None or candidate_key > history_key:
            history_key = candidate_key
            history_latest = file_path
    return history_latest


def load_plugin_icon_payload(storage: Path, plugin_id: str) -> tuple[bytes | None, str | None]:
    if not is_safe_plugin_id(plugin_id):
        return None, None

    plugin_dir = storage / "Plugins" / plugin_id
    icon_path = plugin_dir / "PackageIcon.png"
    if icon_path.is_file():
        try:
            return icon_path.read_bytes(), "image/png"
        except OSError:
            return None, None

    latest_version = read_text_file(plugin_dir / "LATEST_RELEASE") or ""
    package_path = _select_preferred_package_path(storage, plugin_id, latest_version)
    if not package_path:
        return None, None

    icon_basename = "packageicon.png"
    try:
        with zipfile.ZipFile(package_path) as archive:
            for member in archive.infolist():
                name = member.filename
                if (
                    icon_basename in name.lower()
                    and not name.endswith("/")
                    and Path(name).name.lower() == icon_basename
                ):
                    return archive.read(name), "image/png"
    except (OSError, KeyError, zipfile.BadZipFile):
        pass
    return None, None


def _read_archive_metadata(
    storage: Path,
    package_path: Path,
    *,
    get_cache_entry: Callable[..., dict[str, Any] | None],
    set_cache_entry: Callable[..., None],
) -> dict[str, Any]:
    try:
        stat = package_path.stat()
        relative_path = package_path.relative_to(storage).as_posix()
    except (OSError, ValueError):
        return {}

    cache_key = _archive_cache_key(relative_path)
    signature = f"{stat.st_mtime_ns}:{stat.st_size}"
    cached = get_cache_entry(cache_key, signature=signature)
    if cached:
        return dict(cached["value"])

    try:
        with zipfile.ZipFile(package_path) as archive:
            members = _archive_member_map(archive)
            manifest_name = members.get("manifest.json")
            readme_name = members.get("readme.md")
            changelog_name = members.get("changelog.md")
            icon_name = members.get("packageicon.png")

            manifest_payload = {}
            if manifest_name:
                manifest_text = _read_zip_text_file(archive, manifest_name)
                if manifest_text:
                    try:
                        manifest_payload = _normalize_manifest_keys(json.loads(manifest_text))
                    except json.JSONDecodeError:
                        manifest_payload = {}

            metadata = {
                "manifest": manifest_payload,
                "readme": _read_zip_text_file(archive, readme_name) if readme_name else "",
                "changelog": _read_zip_text_file(archive, changelog_name) if changelog_name else "",
                "has_icon": bool(icon_name),
                "sourceArchive": relative_path,
            }
    except (OSError, zipfile.BadZipFile):
        return {}

    set_cache_entry(cache_key, metadata, ttl_seconds=86400, signature=signature)
    return metadata


def _get_archive_metadata_for_plugin(
    storage: Path,
    plugin_id: str,
    latest_version: str,
    *,
    get_cache_entry: Callable[..., dict[str, Any] | None],
    set_cache_entry: Callable[..., None],
) -> dict[str, Any]:
    package_path = _select_preferred_package_path(storage, plugin_id, latest_version)
    if not package_path:
        return {}
    return _read_archive_metadata(
        storage,
        package_path,
        get_cache_entry=get_cache_entry,
        set_cache_entry=set_cache_entry,
    )


def get_plugin_summary(
    storage: Path,
    plugin_id: str,
    *,
    download_counts: dict[str, int],
    get_cache_entry: Callable[..., dict[str, Any] | None],
    set_cache_entry: Callable[..., None],
    ttl_seconds: int,
) -> dict[str, Any] | None:
    if not is_safe_plugin_id(plugin_id):
        return None

    plugin_dir = storage / "Plugins" / plugin_id
    if not plugin_dir.is_dir():
        return None

    signature = plugin_summary_signature(storage, plugin_id)
    cache_key = f"plugin_summary:v1:{plugin_id}"
    cached = get_cache_entry(cache_key, signature=signature)
    if cached:
        summary = dict(cached["value"])
        summary["total_downloads"] = download_counts.get(plugin_id, 0)
        return summary

    manifest = _load_manifest(plugin_dir / "manifest.json")
    latest_version = read_text_file(plugin_dir / "LATEST_RELEASE") or ""
    archive_metadata = {}
    if not manifest:
        archive_metadata = _get_archive_metadata_for_plugin(
            storage,
            plugin_id,
            latest_version,
            get_cache_entry=get_cache_entry,
            set_cache_entry=set_cache_entry,
        )
        manifest = dict(archive_metadata.get("manifest") or {})
    current_packages, historical_packages = scan_plugin_package_sets(
        storage,
        plugin_id,
        include_hash=False,
    )
    latest_package = current_packages[0] if current_packages else None
    current_package_count = len(current_packages)
    historical_package_count = len(historical_packages)
    modified = (
        latest_package["modified"]
        if latest_package
        else datetime.fromtimestamp(plugin_dir.stat().st_mtime, tz=timezone.utc).isoformat()
    )

    summary = {
        "id": manifest.get("id", plugin_id),
        "name": manifest.get("name", plugin_id),
        "description": manifest.get("description", ""),
        "author": manifest.get("author", ""),
        "url": manifest.get("url", ""),
        "version": latest_version or (latest_package["version"] if latest_package else ""),
        "requires": manifest.get("requires", ""),
        "category": manifest.get("category", ""),
        "has_icon": (plugin_dir / "PackageIcon.png").exists() or bool(archive_metadata.get("has_icon")),
        "total_downloads": download_counts.get(plugin_id, 0),
        "modified": modified,
        "current_package_count": current_package_count,
        "historical_package_count": historical_package_count,
    }
    set_cache_entry(cache_key, summary, ttl_seconds=ttl_seconds, signature=signature)
    return summary


def scan_plugin_summaries(
    storage: Path,
    *,
    download_counts: dict[str, int],
    get_cache_entry: Callable[..., dict[str, Any] | None],
    set_cache_entry: Callable[..., None],
    ttl_seconds: int,
) -> list[dict[str, Any]]:
    cached_items = _cached_catalog_items(get_cache_entry(_PLUGIN_CATALOG_CACHE_KEY))
    if cached_items is not None:
        return _apply_download_counts(cached_items, download_counts)

    plugins_dir = storage / "Plugins"
    if not plugins_dir.is_dir():
        return []

    items: list[dict[str, Any]] = []
    for entry in sorted(plugins_dir.iterdir(), key=lambda item: item.name.lower()):
        if not entry.is_dir():
            continue
        summary = get_plugin_summary(
            storage,
            entry.name,
            download_counts=download_counts,
            get_cache_entry=get_cache_entry,
            set_cache_entry=set_cache_entry,
            ttl_seconds=ttl_seconds,
        )
        if summary:
            items.append(summary)
    _set_plugin_catalog_cache(items, set_cache_entry=set_cache_entry)
    return items


def get_plugin_detail(
    storage: Path,
    plugin_id: str,
    *,
    download_counts: dict[str, int],
    get_cache_entry: Callable[..., dict[str, Any] | None],
    set_cache_entry: Callable[..., None],
    ttl_seconds: int,
) -> dict[str, Any] | None:
    if not is_safe_plugin_id(plugin_id):
        return None

    plugin_dir = storage / "Plugins" / plugin_id
    if not plugin_dir.is_dir():
        return None

    signature = plugin_signature(storage, plugin_id)
    cache_key = f"plugin_detail:v1:{plugin_id}"
    cached = get_cache_entry(cache_key, signature=signature)
    if cached:
        detail = dict(cached["value"])
        detail["total_downloads"] = download_counts.get(plugin_id, 0)
        return detail

    summary = get_plugin_summary(
        storage,
        plugin_id,
        download_counts=download_counts,
        get_cache_entry=get_cache_entry,
        set_cache_entry=set_cache_entry,
        ttl_seconds=ttl_seconds,
    )
    if not summary:
        return None

    current_packages, historical_packages = scan_plugin_package_sets(
        storage,
        plugin_id,
        include_hash=True,
        get_cache_entry=get_cache_entry,
        set_cache_entry=set_cache_entry,
    )
    archive_metadata = _get_archive_metadata_for_plugin(
        storage,
        plugin_id,
        str(summary.get("version") or ""),
        get_cache_entry=get_cache_entry,
        set_cache_entry=set_cache_entry,
    )
    detail = {
        **summary,
        "readme": read_text_file(plugin_dir / "README.md") or str(archive_metadata.get("readme") or ""),
        "changelog": read_text_file(plugin_dir / "CHANGELOG.md") or str(archive_metadata.get("changelog") or ""),
        "packages": list(current_packages),
        "current_packages": current_packages,
        "historical_packages": historical_packages,
        "all_packages": current_packages + historical_packages,
    }
    set_cache_entry(cache_key, detail, ttl_seconds=ttl_seconds, signature=signature)
    return detail


def reconcile_plugin_package_history(
    storage: Path,
    plugin_id: str,
    *,
    keep_latest: int,
    on_changed: Callable[[str], None] | None = None,
    move_package: Callable[[Path, Path], None] | None = None,
    remove_duplicate: Callable[[Path], None] | None = None,
) -> list[dict[str, str]]:
    plugin_dir = storage / "Plugins" / plugin_id
    if not plugin_dir.is_dir():
        return []

    keep_latest = max(int(keep_latest), 1)
    candidates: list[tuple[tuple[int, ...], str, Path]] = []
    for entry in plugin_dir.iterdir():
        package = plugin_package_from_file(storage, entry, plugin_id, "current", include_hash=False)
        if not package:
            continue
        candidates.append((version_tuple(package["version"]), package["modified"], entry))

    candidates.sort(key=lambda item: (item[0], item[1]), reverse=True)
    moved: list[dict[str, str]] = []
    history_dir = plugin_history_dir(storage, plugin_id)
    if move_package is None:
        history_dir.mkdir(parents=True, exist_ok=True)
    published_version = read_text_file(plugin_dir / "LATEST_RELEASE")
    published_filename = os.path.normcase(f"{plugin_id}-{published_version}.cvxp")

    for _, _, source_path in candidates[keep_latest:]:
        if published_version and os.path.normcase(source_path.name) == published_filename:
            continue
        target_path = history_dir / source_path.name
        if target_path.exists():
            duplicate = False
            try:
                if target_path.stat().st_size == source_path.stat().st_size:
                    archive_hash = _compute_file_hash(target_path)
                    duplicate = bool(archive_hash and archive_hash == _compute_file_hash(source_path))
                if duplicate and remove_duplicate is None:
                    source_path.unlink(missing_ok=True)
            except OSError:
                duplicate = False
            if duplicate:
                if remove_duplicate is not None:
                    remove_duplicate(source_path)
                moved.append({"from": source_path.name, "to": target_path.relative_to(storage).as_posix()})
                continue
            stamp = datetime.now(timezone.utc).strftime("%Y%m%d%H%M%S")
            target_path = history_dir / f"{source_path.stem}-{stamp}{source_path.suffix}"
            if target_path.exists():
                target_path = history_dir / f"{source_path.stem}-{stamp}-{uuid.uuid4().hex}{source_path.suffix}"

        if move_package is None:
            shutil.move(str(source_path), str(target_path))
        else:
            move_package(source_path, target_path)
        moved.append(
            {
                "from": source_path.name,
                "to": target_path.relative_to(storage).as_posix(),
            }
        )

    if moved and on_changed:
        on_changed(plugin_id)
    return moved


def reconcile_all_plugin_package_histories(
    storage: Path,
    *,
    keep_latest: int,
    on_changed: Callable[[str], None] | None = None,
) -> dict[str, list[dict[str, str]]]:
    plugins_dir = storage / "Plugins"
    if not plugins_dir.is_dir():
        return {}

    results: dict[str, list[dict[str, str]]] = {}
    for entry in sorted(plugins_dir.iterdir(), key=lambda item: item.name.lower()):
        if not entry.is_dir():
            continue
        moved = reconcile_plugin_package_history(
            storage,
            entry.name,
            keep_latest=keep_latest,
            on_changed=on_changed,
        )
        if moved:
            results[entry.name] = moved
    return results





