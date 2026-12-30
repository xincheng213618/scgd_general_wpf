"""Read workstation scope and package metadata from one committed SQLite snapshot."""

from __future__ import annotations

import json
import sqlite3
from contextlib import closing
from pathlib import Path

from db.repositories.workstations import station_groups, station_page
from db_cache import CacheManager
from services.app_publication import read_published_app_version
from services.plugin_index import (
    PluginCatalogUnavailable, PluginPublicationConflict, _has_plugin_catalog_snapshot,
    _read_indexed_packages, _read_package_requirements, _select_plugin_publication_package,
)
from services.plugin_package_requirements import is_plugin_package_requirement_path, package_requirement_storage_key
from services.plugin_publication_recovery import _pending_plugin
from services.workstations import version_parts


def _package_preview(plugin_id: str, version: str, copies: list[dict], requirements: dict, fallback: str) -> dict:
    """One download URL addresses one textual version, regardless of the metadata row's source."""
    def requirement(row: dict) -> str:
        return requirements.get(row["relative_path"], fallback).strip()

    problem = None
    try:
        # Match resolve_download: prefer Plugins/ over History/ even when
        # the archive has a newer timestamp or the first file is empty.
        package = _select_plugin_publication_package(plugin_id, version, copies)
    except PluginPublicationConflict:
        package = copies[0]
        problem = "unavailable"
    else:
        if version != version.strip() or package["size"] <= 0:
            problem = "unavailable"
        elif len(copies) > 1:
            hashes = {(row["file_hash"] or "").strip().lower() for row in copies}
            if (len(hashes - {""}) > 1 or len({row["size"] for row in copies}) > 1
                    or len({requirement(row) for row in copies}) > 1):
                problem = "copyConflict"
            elif "" in hashes:
                problem = "copiesPending"
    return {
        "version": version, "source": "current" if package["source"] == "current" else "archive",
        "requiresVersion": requirement(package), "hashPending": not package["file_hash"],
        **({"problem": problem} if problem else {}),
    }


def _packages(db: sqlite3.Connection, storage: Path, component_ids: set[str]) -> dict:
    """Resolve each requested component once, using the marketplace's exact host-requirement rules."""
    if not component_ids:
        return {}
    storage_key = package_requirement_storage_key(storage)
    catalog = {}
    plugins = db.execute("""
        SELECT plugin_id, latest_version, requires_version FROM plugin_index
        WHERE is_deleted = 0 AND plugin_id COLLATE NOCASE IN (SELECT value FROM json_each(?))
    """, (json.dumps(sorted(component_ids)),))
    for plugin in plugins:
        plugin_id = plugin["plugin_id"]
        key = plugin_id.casefold()
        if key in catalog:
            # Case-only aliases cannot be matched unambiguously to a workstation manifest.
            catalog[key] = {"state": "ambiguous", "packages": []}
            continue
        if _pending_plugin(db, storage_key, plugin_id):
            catalog[key] = {"state": "pending", "packages": []}
            continue
        latest = plugin["latest_version"] or ""
        fallback = plugin["requires_version"] or ""
        rows = _read_indexed_packages(db, storage, plugin_id)
        try:
            requirements = _read_package_requirements(plugin_id, rows, latest, fallback)
        except PluginCatalogUnavailable:
            catalog[key] = {"state": "pending", "packages": []}
            continue
        by_version = {}
        # Preserve desktop metadata order for numeric ties. The package
        # downloader only receives plugin ID and version, never a source.
        for package in sorted(rows, key=lambda p: (p["modified"] or "", p["source"] == "current"), reverse=True):
            path = package["relative_path"]
            if not is_plugin_package_requirement_path(plugin_id, path) or not version_parts(package["version"]):
                continue
            by_version.setdefault(package["version"], []).append(dict(package))
        packages = [_package_preview(plugin_id, version, copies, requirements, fallback)
                    for version, copies in by_version.items()]
        packages.sort(key=lambda p: version_parts(p["version"]), reverse=True)
        catalog[key] = {"id": plugin_id, "state": "ready", "latestVersion": latest.strip(), "packages": packages}
        if version_parts(latest) and not any(p["version"] == latest for p in packages):
            # Desktop may fall back to latestVersion. A version pointer alone
            # cannot certify the existence or integrity of a downloadable file.
            catalog[key]["marker"] = {"version": latest, "requiresVersion": fallback.strip()}
    return catalog


def preview_catalog(cache: CacheManager, storage: Path, component_id: str, query: str) -> dict:
    with closing(cache.get_read_db()) as db:
        db.execute("BEGIN")
        ready = _has_plugin_catalog_snapshot(db, storage)
        snapshot = {
            **station_groups(db),
            "appVersion": read_published_app_version(db, storage),
            "catalogReady": ready, "components": [], "moreComponents": False, "component": None,
        }
        if ready:
            components = db.execute("""
                SELECT plugin_id AS id, name, latest_version AS latestVersion
                FROM plugin_index WHERE NOT is_deleted
                AND (INSTR(LOWER(plugin_id), LOWER(?)) OR INSTR(LOWER(name), LOWER(?)))
                ORDER BY plugin_id LIMIT 201
            """, (query, query)).fetchall()
            snapshot["components"] = [dict(row) for row in components[:200]]
            snapshot["moreComponents"] = len(components) > 200
            if component_id:
                target = _packages(db, storage, {component_id}).get(component_id.casefold())
                if target:
                    snapshot["component"] = {**target, "morePackages": len(target["packages"]) > 100,
                                             "packages": target["packages"][:100]}
        return snapshot


def preview_inputs(cache: CacheManager, storage: Path, filters: dict, component_id: str,
                   *, page: int, page_size: int) -> tuple[dict, dict]:
    with closing(cache.get_read_db()) as db:
        db.execute("BEGIN")
        scope = station_page(db, filters, page=page, page_size=page_size, component_id=component_id, impact=True)
        scope["catalogReady"] = _has_plugin_catalog_snapshot(db, storage)
        scope["publishedAppVersion"] = read_published_app_version(db, storage)
        ids = {component_id} if component_id else set()
        for item in scope["items"]:
            raw = item.pop("baseline_json")
            baseline = json.loads(raw) if raw is not None else None
            item["baselineVersion"] = baseline["appVersion"] if baseline else None
            item["acceptedOn"] = baseline["acceptedOn"] if baseline else None
            item["components"] = [
                component for component in (baseline["components"] if baseline else [])
                if not component_id or component["id"].casefold() == component_id.casefold()
            ]
            ids.update(component["id"] for component in item["components"])
        catalog = _packages(db, storage, ids) if scope["catalogReady"] else {}
        return scope, catalog
