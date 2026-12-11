from __future__ import annotations

import os
import stat
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Callable
from urllib.parse import quote


def storage_relative(storage: Path, path: Path) -> str:
    try:
        return path.relative_to(storage).as_posix()
    except ValueError:
        return path.name


def _format_modified_timestamps(timestamp: float) -> tuple[str, str]:
    dt = datetime.fromtimestamp(timestamp, tz=timezone.utc)
    return dt.isoformat(), dt.strftime("%Y-%m-%d %H:%M")


def _build_listing_item(entry: Path | os.DirEntry[str], relative_path: str) -> dict[str, Any] | None:
    try:
        if isinstance(entry, os.DirEntry) and _is_windows_reparse_point(entry):
            metadata = Path(entry.path).stat()
        else:
            metadata = entry.stat()
    except OSError:
        return None

    modified_iso, modified_display = _format_modified_timestamps(metadata.st_mtime)
    item: dict[str, Any] = {
        "name": entry.name,
        "is_dir": stat.S_ISDIR(metadata.st_mode),
        "path": relative_path,
        "relative_path": relative_path,
        "modified": modified_display,
        "modified_iso": modified_iso,
    }
    if not item["is_dir"]:
        item["size"] = metadata.st_size
    return item


def _fast_directory_file_count(entry: Path) -> int:
    try:
        return sum(1 for child in entry.iterdir() if child.is_file())
    except OSError:
        return 0


def build_entry_record(storage: Path, entry: Path, relative_path: str) -> dict[str, Any]:
    item = _build_listing_item(entry, relative_path) or {
        "name": entry.name,
        "is_dir": entry.is_dir(),
        "path": relative_path,
        "relative_path": relative_path,
        "modified": "",
        "modified_iso": "",
    }
    item["modified_display"] = item["modified"]
    if item["is_dir"]:
        item["file_count"] = _fast_directory_file_count(entry)
    return item


def _is_windows_reparse_point(entry: os.DirEntry[str]) -> bool:
    return os.name == "nt" and bool(entry.stat(follow_symlinks=False).st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT)


def _entry_matches_type(entry: os.DirEntry[str], *, directory: bool) -> bool:
    try:
        # Windows directory entries can report a dangling junction as a directory.
        # Classify reparse points with the same Path methods used before the scan.
        if os.name != "nt" or not entry.stat(follow_symlinks=False).st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
            return entry.is_dir() if directory else entry.is_file()
    except OSError:
        pass
    path = Path(entry.path)
    return path.is_dir() if directory else path.is_file()


def list_directory_contents(
    target: Path,
    subpath: str,
    *,
    limit: int | None = None,
    offset: int = 0,
    include_entry: Callable[[str], bool] | None = None,
    query: str = "",
    item_type: str = "all",
) -> tuple[list[dict[str, Any]], int, int]:
    # Use the directory scan's type information for filtering and sorting.
    # Fetch detailed metadata only for the entries on the requested page.
    prefix = f"{subpath}/" if subpath else ""
    with os.scandir(target) as scan:
        entries = [entry for entry in scan if not entry.name.startswith(".")]
    if include_entry is not None:
        entries = [entry for entry in entries if include_entry(prefix + entry.name)]
    available_count = len(entries)
    normalized_query = query.strip().casefold()
    if normalized_query:
        entries = [entry for entry in entries if normalized_query in entry.name.casefold()]
    if item_type in {"directory", "file"}:
        directory_only = item_type == "directory"
        entries = [entry for entry in entries if _entry_matches_type(entry, directory=directory_only)]
        entries.sort(key=lambda entry: entry.name.casefold())
    else:
        entries.sort(key=lambda entry: (_entry_matches_type(entry, directory=False), entry.name.casefold()))
    total_count = len(entries)
    if limit is not None:
        entries = entries[offset:offset + limit]
    elif offset:
        entries = entries[offset:]

    items: list[dict[str, Any]] = []
    for entry in entries:
        info = _build_listing_item(entry, prefix + entry.name)
        if info:
            items.append(info)
    return items, total_count, available_count


def build_breadcrumbs(subpath: str, *, root_label: str = "Home") -> list[tuple[str, str]]:
    parts = [p for p in subpath.split("/") if p]
    breadcrumbs = [(root_label, "/browse")]
    for index, part in enumerate(parts):
        breadcrumbs.append((part, "/browse/" + quote("/".join(parts[: index + 1]), safe="/")))
    return breadcrumbs


def build_storage_summary(overview: list[dict[str, Any]]) -> dict[str, int]:
    directory_count = sum(1 for item in overview if item["type"] == "dir")
    top_level_file_count = sum(1 for item in overview if item["type"] == "file")
    nested_file_count = sum(item.get("file_count", 0) for item in overview if item["type"] == "dir")
    top_level_size = sum(int(item.get("size", 0) or 0) for item in overview if item["type"] == "file")
    return {
        "item_count": len(overview),
        "directory_count": directory_count,
        "top_level_file_count": top_level_file_count,
        "total_file_count": top_level_file_count + nested_file_count,
        "top_level_size": top_level_size,
        "estimated_directory_count": sum(1 for item in overview if item.get("file_count_estimated")),
    }


def summarize_directory_items(items: list[dict[str, Any]]) -> dict[str, int]:
    file_count = sum(1 for item in items if not item["is_dir"])
    directory_count = sum(1 for item in items if item["is_dir"])
    total_size = sum(int(item.get("size", 0) or 0) for item in items if not item["is_dir"])
    return {
        "item_count": len(items),
        "file_count": file_count,
        "directory_count": directory_count,
        "total_size": total_size,
    }


def build_storage_page_context(
    storage: Path,
    relative_path: str,
    *,
    limit: int | None = None,
    offset: int = 0,
    include_entry: Callable[[str], bool] | None = None,
    query: str = "",
    item_type: str = "all",
) -> dict[str, Any]:
    target = storage / Path(*[part for part in relative_path.split("/") if part])
    if target.exists() and target.is_dir():
        items, total_count, available_count = list_directory_contents(
            target,
            relative_path,
            limit=limit,
            offset=offset,
            include_entry=include_entry,
            query=query,
            item_type=item_type,
        )
    else:
        items = []
        total_count = 0
        available_count = 0
    return {
        "target": target,
        "items": items,
        "summary": summarize_directory_items(items),
        "total_count": total_count,
        "available_count": available_count,
        "query": query,
        "item_type": item_type,
        "subpath": relative_path,
        "breadcrumbs": build_breadcrumbs(relative_path),
        "exists": target.exists(),
        "parent_subpath": "/".join(relative_path.split("/")[:-1]) if relative_path else "",
        "limit": limit,
        "offset": offset,
    }
