from __future__ import annotations

import json
import re
from dataclasses import dataclass
from pathlib import Path
from typing import Any, Callable


@dataclass(frozen=True)
class PackageUploadRequest:
    plugin_id: str
    version: str
    safe_filename: str


class PackageValidationError(ValueError):
    pass


def extract_package_version(
    filename: str,
    plugin_id: str,
    *,
    sanitize_filename: Callable[[str], str],
    validate_version: Callable[[str], bool],
) -> str | None:
    safe_filename = sanitize_filename(filename)
    if safe_filename != filename or not safe_filename.lower().endswith(".cvxp"):
        return None

    match = re.match(
        rf"^{re.escape(plugin_id)}-([0-9]+(?:\.[0-9]+)*)\.cvxp$",
        safe_filename,
        re.IGNORECASE,
    )
    if not match:
        return None
    version = match.group(1)
    return version if validate_version(version) else None


def load_manifest(manifest_path: Path) -> dict[str, Any]:
    if not manifest_path.exists():
        return {}
    try:
        with open(manifest_path, encoding="utf-8") as file_handle:
            return json.load(file_handle)
    except (json.JSONDecodeError, OSError):
        return {}


def update_latest_release_file(
    plugin_dir: Path,
    version: str,
    *,
    read_text_file: Callable[[Path], str | None],
    version_tuple: Callable[[str], tuple],
) -> str:
    latest_path = plugin_dir / "LATEST_RELEASE"
    existing = read_text_file(latest_path)
    try:
        if existing and version_tuple(version) < version_tuple(existing):
            return existing
    except ValueError:
        pass
    latest_path.write_text(version, encoding="utf-8")
    return version


def validate_api_publish_request(
    package_file: Any,
    plugin_id: str,
    version: str,
    *,
    sanitize_filename: Callable[[str], str],
    validate_plugin_id: Callable[[str], bool],
    validate_version: Callable[[str], bool],
) -> PackageUploadRequest:
    if not package_file or not getattr(package_file, "filename", ""):
        raise PackageValidationError("Package file is required")
    if not plugin_id:
        raise PackageValidationError("PluginId is required")
    if not version:
        raise PackageValidationError("Version is required")
    if not validate_plugin_id(plugin_id):
        raise PackageValidationError("PluginId contains invalid characters")
    if not validate_version(version):
        raise PackageValidationError("Version must be digits separated by dots")
    if not sanitize_filename(package_file.filename).lower().endswith(".cvxp"):
        raise PackageValidationError("Package file must have a .cvxp extension")

    return PackageUploadRequest(
        plugin_id=plugin_id,
        version=version,
        safe_filename=f"{plugin_id}-{version}.cvxp",
    )


def persist_plugin_metadata(
    plugin_dir: Path,
    *,
    plugin_id: str,
    version: str,
    name: str,
    description: str = "",
    author: str = "",
    category: str = "",
    requires_version: str = "",
    changelog_text: str = "",
    icon_file: Any = None,
    manifest_loader: Callable[[Path], dict[str, Any]] = load_manifest,
) -> None:
    manifest_path = plugin_dir / "manifest.json"
    manifest = manifest_loader(manifest_path)

    manifest["id"] = plugin_id
    manifest["name"] = name or plugin_id
    if description:
        manifest["description"] = description
    if author:
        manifest["author"] = author
    if category:
        manifest["category"] = category
    if requires_version:
        manifest["requires"] = requires_version
    manifest["version"] = version

    with open(manifest_path, "w", encoding="utf-8") as file_handle:
        json.dump(manifest, file_handle, indent=2, ensure_ascii=False)

    if changelog_text:
        (plugin_dir / "CHANGELOG.md").write_text(changelog_text, encoding="utf-8")

    if icon_file and getattr(icon_file, "filename", ""):
        icon_file.save(str(plugin_dir / "PackageIcon.png"))
