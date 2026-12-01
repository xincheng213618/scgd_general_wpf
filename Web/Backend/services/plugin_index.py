"""
Plugin index service for ColorVision Marketplace.

Maintains persistent plugin_index and package_index tables in SQLite
so that API requests read from the database instead of scanning the
file system on every call.

Three sync triggers:
  1. Startup:   refresh_all_plugin_index if no catalog has been recorded
  2. Publish:   refresh_plugin_index(plugin_id) after upload
  3. Periodic:  lightweight signature check → targeted refresh
"""

from __future__ import annotations

import json
import os
import sqlite3
import stat
import time
import zipfile
from contextlib import closing
from datetime import datetime, timezone
from pathlib import Path
from threading import Lock
from typing import Any, Callable

from db_cache import CacheManager, now_iso
from plugin_marketplace import PluginCatalogInventory, read_plugin_catalog_signature, scan_plugin_catalog
from plugin_queries import paginate_plugin_summaries
from services.plugin_publication_recovery import has_pending_plugin_publication, mark_plugin_publication_committed


_PLUGIN_FULL_REFRESH_LOCK = Lock()


class PluginCatalogUnavailable(RuntimeError):
    """Public plugin metadata cannot yet be served from the SQLite catalog."""


class PluginPublicationConflict(ValueError):
    """The requested release has no eligible uploaded artifact."""


def _has_plugin_catalog_snapshot(db: sqlite3.Connection, storage: Path) -> bool:
    from services.plugin_package_requirements import package_requirement_storage_key

    return db.execute(
        "SELECT 1 FROM plugin_catalog_state WHERE singleton = 1 AND storage_key = ?",
        (package_requirement_storage_key(storage),),
    ).fetchone() is not None


def has_plugin_catalog_snapshot(cache: CacheManager, storage: Path) -> bool:
    """Whether a complete inventory, including an empty inventory, was verified."""
    with closing(cache.get_read_db()) as db:
        return _has_plugin_catalog_snapshot(db, storage)


def _discard_other_catalog_marker(db: sqlite3.Connection, storage: Path) -> None:
    from services.plugin_package_requirements import package_requirement_storage_key

    db.execute("DELETE FROM plugin_catalog_state WHERE storage_key != ?", (package_requirement_storage_key(storage),))


def _now_iso() -> str:
    return datetime.now(timezone.utc).isoformat()


# ---------------------------------------------------------------------------
# Disk scanning (reuses plugin_marketplace internals)
# ---------------------------------------------------------------------------

def build_plugin_summary_from_disk(
    storage: Path,
    plugin_id: str,
    *,
    download_counts: dict[str, int] | None = None,
) -> dict[str, Any] | None:
    """Scan a single plugin directory and return summary dict."""
    from plugin_marketplace import (
        _archive_member_map,
        _load_manifest,
        _normalize_manifest_keys,
        _read_zip_text_file,
        _select_preferred_package_path,
        is_safe_plugin_id,
        read_text_file,
        scan_plugin_package_sets,
    )
    from storage_uploads import is_plugin_first_release_pending

    if not is_safe_plugin_id(plugin_id):
        return None

    plugin_dir = storage / "Plugins" / plugin_id
    if not plugin_dir.is_dir():
        return None

    if download_counts is None:
        download_counts = {}

    # Build summary directly (no cache layer)
    latest_version = read_text_file(plugin_dir / "LATEST_RELEASE") or ""
    if not latest_version and is_plugin_first_release_pending(storage, plugin_id):
        return None
    manifest = _load_manifest(plugin_dir / "manifest.json")
    readme = read_text_file(plugin_dir / "README.md")
    changelog = read_text_file(plugin_dir / "CHANGELOG.md")
    archive_metadata: dict[str, Any] = {}
    if not manifest or not readme or not changelog:
        package_path = _select_preferred_package_path(storage, plugin_id, latest_version)
        if package_path:
            try:
                relative_path = package_path.relative_to(storage).as_posix()
                with zipfile.ZipFile(package_path) as archive:
                    members = _archive_member_map(archive)
                    if not manifest and (manifest_name := members.get("manifest.json")):
                        manifest_text = _read_zip_text_file(archive, manifest_name)
                        if manifest_text:
                            try:
                                raw = json.loads(manifest_text)
                                if isinstance(raw, dict):
                                    manifest = _normalize_manifest_keys(raw)
                            except json.JSONDecodeError:
                                pass
                    if not readme and (readme_name := members.get("readme.md")):
                        readme = _read_zip_text_file(archive, readme_name)
                    if not changelog and (changelog_name := members.get("changelog.md")):
                        changelog = _read_zip_text_file(archive, changelog_name)
                    archive_metadata = {
                        "has_icon": "packageicon.png" in members,
                        "sourceArchive": relative_path,
                    }
            except (OSError, RuntimeError, zipfile.BadZipFile):
                pass

    current_packages, historical_packages = scan_plugin_package_sets(
        storage, plugin_id, include_hash=False,
    )
    latest_package = current_packages[0] if current_packages else None
    modified = (
        latest_package["modified"]
        if latest_package
        else _dir_mtime_iso(plugin_dir)
    )

    return {
        "id": manifest.get("id", plugin_id),
        "plugin_id": plugin_id,
        "name": manifest.get("name", plugin_id),
        "description": manifest.get("description", ""),
        "author": manifest.get("author", ""),
        "url": manifest.get("url", ""),
        "version": latest_version or (latest_package["version"] if latest_package else ""),
        "latest_version": latest_version or (latest_package["version"] if latest_package else ""),
        "requires": manifest.get("requires", ""),
        "requires_version": manifest.get("requires", ""),
        "category": manifest.get("category", ""),
        "has_icon": (plugin_dir / "PackageIcon.png").exists() or bool(archive_metadata.get("has_icon")),
        "total_downloads": download_counts.get(plugin_id, 0),
        "modified": modified,
        "current_package_count": len(current_packages),
        "historical_package_count": len(historical_packages),
        "current_packages": current_packages,
        "historical_packages": historical_packages,
        "readme": readme or "",
        "changelog": changelog or "",
        "source_manifest_path": str(plugin_dir / "manifest.json") if (plugin_dir / "manifest.json").exists() else "",
        "source_archive_path": str(archive_metadata.get("sourceArchive", "")),
    }


def _dir_mtime_iso(path: Path) -> str:
    try:
        return datetime.fromtimestamp(path.stat().st_mtime, tz=timezone.utc).isoformat()
    except OSError:
        return _now_iso()


def _prepare_package_hashes(
    cache: CacheManager,
    storage: Path,
    plugin_id: str,
    packages: list[dict[str, Any]],
    *, force_path: str | None = None,
) -> None:
    """Populate hashes before the package-index write transaction starts."""
    db = cache.get_db()
    try:
        rows = db.execute(
            """SELECT relative_path, file_hash, file_signature
               FROM package_index WHERE plugin_id = ?""",
            (plugin_id,),
        ).fetchall()
        existing = {
            str(row["relative_path"]): (str(row["file_hash"] or ""), str(row["file_signature"] or ""))
            for row in rows
        }
    finally:
        db.close()

    from plugin_marketplace import _compute_file_hash

    for pkg in packages:
        relative_path = str(pkg.get("relative_path") or "")
        if not relative_path:
            continue
        file_path = storage / relative_path
        try:
            metadata = file_path.stat()
        except OSError:
            pkg["fileSignature"] = ""
            continue

        if not stat.S_ISREG(metadata.st_mode):
            pkg["fileSignature"] = ""
            continue
        signature = f"{metadata.st_mtime_ns}:{metadata.st_size}"
        pkg["size"] = metadata.st_size
        pkg["fileSignature"] = signature
        previous_hash, previous_signature = existing.get(relative_path, ("", ""))
        if relative_path != force_path and previous_hash and previous_signature == signature:
            pkg["fileHash"] = previous_hash
            continue

        file_hash = _compute_file_hash(file_path)
        if file_hash:
            try:
                after = file_path.stat()
            except OSError:
                pkg["fileSignature"] = ""
                continue
            if not os.path.samestat(metadata, after) or (metadata.st_mtime_ns, metadata.st_size) != (after.st_mtime_ns, after.st_size):
                pkg["fileSignature"] = ""
                continue
            pkg["fileHash"] = file_hash


# ---------------------------------------------------------------------------
# Index refresh: single plugin
# ---------------------------------------------------------------------------

def refresh_plugin_index(
    cache: CacheManager,
    storage: Path,
    plugin_id: str,
    *,
    download_counts: dict[str, int] | None = None,
    publication_version: str | None = None,
    expected_latest_version: str | None = None,
    publication_transaction_id: str = "",
) -> dict[str, Any] | None:
    """Refresh one plugin's summaries, packages and icon as a single write."""
    from plugin_marketplace import is_safe_plugin_id
    from services.plugin_icon_snapshot import plugin_index_write_lock

    if not is_safe_plugin_id(plugin_id):
        return None
    with plugin_index_write_lock(plugin_id):
        if has_pending_plugin_publication(cache, storage, plugin_id, excluding=publication_transaction_id):
            raise PluginCatalogUnavailable("Plugin publication is being recovered")
        return _refresh_plugin_index(
            cache, storage, plugin_id, download_counts, publication_version, expected_latest_version, publication_transaction_id,
        )


def _plugin_directory_exists(storage: Path, plugin_id: str) -> bool:
    plugin_dir = storage / "Plugins" / plugin_id
    try:
        return stat.S_ISDIR(plugin_dir.stat().st_mode)
    except FileNotFoundError:
        parent = plugin_dir.parent
        try:
            parent.stat()
        except FileNotFoundError:
            if not stat.S_ISDIR(storage.stat().st_mode):
                raise NotADirectoryError(storage)
            try:
                parent.lstat()
            except FileNotFoundError:
                pass
            else:
                raise
        return False


def _refresh_plugin_index(
    cache: CacheManager, storage: Path, plugin_id: str, download_counts: dict[str, int] | None,
    publication_version: str | None, expected_latest_version: str | None, publication_transaction_id: str,
) -> dict[str, Any] | None:
    from services.plugin_icon_snapshot import capture_plugin_icon, read_plugin_icon_snapshot, write_plugin_icon_snapshot
    from services.plugin_package_requirements import prepare_package_requirements, write_package_requirements

    started = time.monotonic()

    if publication_version is not None and not has_plugin_catalog_snapshot(cache, storage):
        raise PluginCatalogUnavailable("Plugin catalog has not been initialized")
    if not _plugin_directory_exists(storage, plugin_id):
        if publication_version is not None:
            raise PluginPublicationConflict("Upload the plugin package before publishing this version")
        # Mark as deleted in index
        _mark_plugin_deleted(cache, plugin_id, storage=storage)
        return None

    summary = build_plugin_summary_from_disk(storage, plugin_id, download_counts=download_counts)
    if not summary:
        if publication_version is not None:
            raise PluginPublicationConflict("Upload the plugin package before publishing this version")
        _mark_plugin_deleted(cache, plugin_id, storage=storage)
        return None

    packages = list(summary.get("current_packages", [])) + list(summary.get("historical_packages", []))
    expected_latest = expected_latest_version or publication_version
    published_path = published_relative_path = None
    if publication_version is not None:
        if summary["latest_version"] != expected_latest:
            raise PluginPublicationConflict("Plugin release marker does not match the requested version")
        published_package = _select_plugin_publication_package(plugin_id, publication_version, packages)
        published_relative_path = published_package["relative_path"]
        published_path = storage / published_relative_path
        published_before = published_path.lstat()
        if (
            not stat.S_ISREG(published_before.st_mode) or not published_before.st_size
            or getattr(published_before, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
        ):
            raise PluginPublicationConflict("Upload the plugin package before publishing this version")

    _prepare_package_hashes(cache, storage, plugin_id, packages, force_path=published_relative_path)
    if published_path is not None:
        published_signature = f"{published_before.st_mtime_ns}:{published_before.st_size}"
        if not published_package.get("fileHash") or published_package.get("fileSignature") != published_signature:
            raise PluginCatalogUnavailable("Plugin package integrity is being verified")
    requirements = prepare_package_requirements(cache, storage, plugin_id, packages, force_path=published_relative_path)
    if published_path is not None and published_relative_path not in requirements:
        raise PluginCatalogUnavailable("Package host requirements are being verified")
    signature = _plugin_dir_signature(storage, plugin_id)
    snapshot = capture_plugin_icon(storage, plugin_id, summary.get("latest_version", ""), packages)
    available = snapshot if snapshot is not None else read_plugin_icon_snapshot(cache, storage, plugin_id)
    if available is not None:
        summary["has_icon"] = available.has_icon

    if published_path is not None:
        published_after = published_path.lstat()
        if not os.path.samestat(published_before, published_after) or (
            published_before.st_size, published_before.st_mtime_ns, published_before.st_ctime_ns,
        ) != (published_after.st_size, published_after.st_mtime_ns, published_after.st_ctime_ns):
            raise PluginCatalogUnavailable("Plugin package changed during publication")

    now = _now_iso()

    db = cache.get_db()
    try:
        _discard_other_catalog_marker(db, storage)
        db.execute(
            """INSERT INTO plugin_index
               (plugin_id, name, description, author, category, latest_version,
                requires_version, url, has_icon, current_package_count,
                historical_package_count, total_downloads, modified,
                readme, changelog,
                source_manifest_path, source_archive_path, file_signature,
                indexed_at, is_deleted)
               VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, 0)
               ON CONFLICT(plugin_id) DO UPDATE SET
                   name = excluded.name,
                   description = excluded.description,
                   author = excluded.author,
                   category = excluded.category,
                   latest_version = excluded.latest_version,
                   requires_version = excluded.requires_version,
                   url = excluded.url,
                   has_icon = excluded.has_icon,
                   current_package_count = excluded.current_package_count,
                   historical_package_count = excluded.historical_package_count,
                   total_downloads = excluded.total_downloads,
                   modified = excluded.modified,
                   readme = excluded.readme,
                   changelog = excluded.changelog,
                   source_manifest_path = excluded.source_manifest_path,
                   source_archive_path = excluded.source_archive_path,
                   file_signature = excluded.file_signature,
                   indexed_at = excluded.indexed_at,
                   is_deleted = 0
            """,
            (
                plugin_id,
                summary.get("name", ""),
                summary.get("description", ""),
                summary.get("author", ""),
                summary.get("category", ""),
                summary.get("latest_version", ""),
                summary.get("requires_version", ""),
                summary.get("url", ""),
                1 if summary.get("has_icon") else 0,
                summary.get("current_package_count", 0),
                summary.get("historical_package_count", 0),
                summary.get("total_downloads", 0),
                summary.get("modified", ""),
                summary.get("readme", ""),
                summary.get("changelog", ""),
                summary.get("source_manifest_path", ""),
                summary.get("source_archive_path", ""),
                signature,
                now,
            ),
        )

        # Update package_index: mark old entries deleted, insert fresh
        db.execute(
            "UPDATE package_index SET is_deleted = 1, indexed_at = ? WHERE plugin_id = ?",
            (now, plugin_id),
        )
        for pkg in summary.get("current_packages", []):
            _upsert_package(db, plugin_id, pkg, "current", now, storage)
        for pkg in summary.get("historical_packages", []):
            _upsert_package(db, plugin_id, pkg, "archive", now, storage)
        write_package_requirements(db, storage, packages, requirements)
        if snapshot is not None:
            write_plugin_icon_snapshot(db, storage, plugin_id, signature, snapshot)

        if publication_version is not None:
            _verify_plugin_publication(db, storage, plugin_id, expected_latest, summary["requires_version"])
        if publication_transaction_id:
            mark_plugin_publication_committed(db, storage, plugin_id, publication_transaction_id)
        db.commit()
    except Exception as exc:
        db.rollback()
        print(f"[plugin_index] refresh failed for {plugin_id}: {exc}")
        raise
    finally:
        db.close()

    # Invalidate related caches
    cache.invalidate_cache_prefix("plugin_catalog:")
    cache.invalidate_cache_prefix(f"plugin_summary:v1:{plugin_id}")
    cache.invalidate_cache_prefix(f"plugin_detail:v1:{plugin_id}")
    elapsed_ms = int((time.monotonic() - started) * 1000)
    summary["_refresh_ms"] = elapsed_ms
    return summary


def _read_indexed_packages(db: sqlite3.Connection, storage: Path, plugin_id: str) -> list[sqlite3.Row]:
    from services.plugin_package_requirements import package_requirement_storage_key

    return db.execute(
        """SELECT p.*, r.relative_path AS requirement_checked, r.requires_text
           FROM package_index AS p LEFT JOIN plugin_package_requirements AS r
             ON r.storage_key = ? AND r.relative_path = p.relative_path AND r.file_signature = p.file_signature
           WHERE p.plugin_id = ? AND p.is_deleted = 0""",
        (package_requirement_storage_key(storage), plugin_id),
    ).fetchall()


def _read_package_requirements(
    plugin_id: str, packages: list[sqlite3.Row], latest: str, requires: str,
    *, visible_paths: set[str] | None = None,
) -> dict[str, str]:
    from services.plugin_package_requirements import is_plugin_package_requirement_path

    requirements = {}
    for row in packages:
        if row["version"] == latest and requires:
            continue
        relative_path = row["relative_path"]
        if visible_paths is not None and relative_path not in visible_paths:
            continue
        if not is_plugin_package_requirement_path(plugin_id, relative_path):
            continue
        if row["requirement_checked"] is None:
            raise PluginCatalogUnavailable("Package host requirements are being verified")
        if row["requires_text"] is not None:
            requirements[relative_path] = row["requires_text"]
    return requirements


def _select_plugin_publication_package(plugin_id: str, version: str, packages: list[dict[str, Any]]) -> dict[str, Any]:
    filename = f"{plugin_id}-{version}.cvxp"
    paths = (f"Plugins/{plugin_id}/{filename}", f"History/Plugins/{plugin_id}/{filename}")
    by_path = {os.path.normcase(row["relative_path"]): row for row in packages}
    published = by_path.get(os.path.normcase(paths[0])) or by_path.get(os.path.normcase(paths[1]))
    if published is None or published["version"] != version or not published["size"]:
        raise PluginPublicationConflict("Upload the plugin package before publishing this version")
    return published


def _verify_plugin_publication(
    db: sqlite3.Connection, storage: Path, plugin_id: str, expected_latest: str, requires_version: str,
) -> None:
    if not _has_plugin_catalog_snapshot(db, storage):
        raise PluginCatalogUnavailable("Plugin catalog has not been initialized")
    _read_package_requirements(
        plugin_id, _read_indexed_packages(db, storage, plugin_id), expected_latest, requires_version,
    )


def _upsert_package(
    db: Any,
    plugin_id: str,
    pkg: dict[str, Any],
    source: str,
    now: str,
    storage: Path,
):
    """Insert or update a single row in package_index."""
    relative_path = pkg.get("relative_path", "")
    if not relative_path:
        return
    db.execute(
        """INSERT INTO package_index
           (plugin_id, version, filename, relative_path, size, source,
            modified, file_hash, file_signature, indexed_at, is_deleted)
           VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, 0)
           ON CONFLICT(relative_path) DO UPDATE SET
               plugin_id = excluded.plugin_id,
               version = excluded.version,
               filename = excluded.filename,
               size = excluded.size,
               source = excluded.source,
               modified = excluded.modified,
               file_hash = CASE
                   WHEN excluded.file_hash != '' THEN excluded.file_hash
                   WHEN excluded.file_signature != ''
                        AND excluded.file_signature != package_index.file_signature THEN ''
                   ELSE package_index.file_hash
               END,
               file_signature = CASE WHEN excluded.file_signature != '' THEN excluded.file_signature ELSE package_index.file_signature END,
               indexed_at = excluded.indexed_at,
               is_deleted = 0
        """,
        (
            plugin_id,
            pkg.get("version", ""),
            pkg.get("filename", ""),
            relative_path,
            pkg.get("size", 0),
            pkg.get("source", source),
            pkg.get("modified", ""),
            pkg.get("fileHash", ""),
            pkg.get("fileSignature", ""),
            now,
        ),
    )


def _mark_plugin_deleted(cache: CacheManager, plugin_id: str, *, storage: Path, require_catalog_root: bool = False) -> bool:
    from services.plugin_icon_snapshot import delete_plugin_icon_snapshot, plugin_index_write_lock

    with plugin_index_write_lock(plugin_id):
        if has_pending_plugin_publication(cache, storage, plugin_id):
            raise PluginCatalogUnavailable("Plugin publication is being recovered")
        if require_catalog_root:
            if not stat.S_ISDIR((storage / "Plugins").stat().st_mode):
                raise NotADirectoryError(storage / "Plugins")
            if _plugin_directory_exists(storage, plugin_id):
                return False
        now = _now_iso()
        with closing(cache.get_db()) as db, db:
            _discard_other_catalog_marker(db, storage)
            db.execute(
                """INSERT INTO plugin_index (plugin_id, name, is_deleted, indexed_at)
                   VALUES (?, ?, 1, ?) ON CONFLICT(plugin_id) DO UPDATE SET is_deleted = 1, indexed_at = ?""",
                (plugin_id, plugin_id, now, now),
            )
            db.execute(
                "UPDATE package_index SET is_deleted = 1, indexed_at = ? WHERE plugin_id = ?",
                (now, plugin_id),
            )
            delete_plugin_icon_snapshot(db, storage, plugin_id)
        return True


def _plugin_dir_signature(storage: Path, plugin_id: str) -> str:
    """Lightweight signature for a plugin directory."""
    from plugin_marketplace import plugin_summary_signature
    return plugin_summary_signature(storage, plugin_id)


# ---------------------------------------------------------------------------
# Index refresh: all plugins
# ---------------------------------------------------------------------------

def refresh_all_plugin_index(
    cache: CacheManager,
    storage: Path,
    *,
    download_counts: dict[str, int] | None = None,
    patrol_inventory: PluginCatalogInventory | None = None,
) -> dict[str, Any]:
    """Scan all plugins and refresh the full index.

    Returns: {indexed_count, deleted_count, duration_ms, errors}
    """
    if not _PLUGIN_FULL_REFRESH_LOCK.acquire(blocking=False):
        return {
            "indexed_count": 0,
            "deleted_count": 0,
            "duration_ms": 0,
            "errors": [],
            "status": "skipped",
            "reason": "refresh_in_progress",
            "changed_during_refresh": False,
        }

    try:
        return _refresh_all_plugin_index(
            cache,
            storage,
            download_counts=download_counts,
            patrol_inventory=patrol_inventory,
        )
    finally:
        _PLUGIN_FULL_REFRESH_LOCK.release()


def _plugin_refresh_storage_failure(
    cache: CacheManager, started: float, started_at: str, errors: list[str], *, indexed_count: int = 0,
) -> dict[str, Any]:
    elapsed_ms = int((time.monotonic() - started) * 1000)
    with closing(cache.get_read_db()) as db:
        active_count = db.execute("SELECT COUNT(*) FROM plugin_index WHERE is_deleted = 0").fetchone()[0]
    cache.index_states.update(
        "plugins", status="error", started_at=started_at, finished_at=_now_iso(),
        item_count=active_count, duration_ms=elapsed_ms, error="; ".join(errors[-3:]),
    )
    return {
        "indexed_count": indexed_count,
        "deleted_count": 0,
        "duration_ms": elapsed_ms,
        "errors": errors,
        "status": "error",
        "changed_during_refresh": False,
    }


def _refresh_all_plugin_index(
    cache: CacheManager,
    storage: Path,
    *,
    download_counts: dict[str, int] | None = None,
    patrol_inventory: PluginCatalogInventory | None = None,
) -> dict[str, Any]:
    """Run one full refresh while the caller owns the scope lock."""
    started = time.monotonic()
    now = _now_iso()
    try:
        inventory = patrol_inventory if patrol_inventory is not None else scan_plugin_catalog(storage)
    except OSError as exc:
        return _plugin_refresh_storage_failure(cache, started, now, [str(exc)])

    previous_digests = None
    if patrol_inventory is not None:
        state = cache.index_states.get("plugins")
        if state and state["status"] == "ready" and has_plugin_catalog_snapshot(cache, storage):
            previous_digests = read_plugin_catalog_signature(state["signature"])

    errors: list[str] = []
    indexed_count = 0
    deleted_count = 0

    # The plugin rows belong to one effective storage root per database.
    try:
        with closing(cache.get_db()) as db, db:
            _discard_other_catalog_marker(db, storage)
            existing = {row["plugin_id"]: row for row in db.execute(
                """SELECT p.plugin_id, p.file_signature, EXISTS (
                       SELECT 1 FROM package_index AS a WHERE a.plugin_id = p.plugin_id AND a.is_deleted = 0
                       AND (COALESCE(a.file_hash, '') = '' OR COALESCE(a.file_signature, '') = '')
                   ) AS missing_file_metadata
                   FROM plugin_index AS p WHERE p.is_deleted = 0""",
            )}
    except (OSError, sqlite3.Error) as exc:
        return _plugin_refresh_storage_failure(cache, started, now, [str(exc)])

    cache.index_states.update("plugins", status="refreshing", started_at=now, item_count=len(existing))

    for plugin_id, file_signature in inventory.signatures.items():
        indexed = existing.get(plugin_id)
        if (
            previous_digests is not None and indexed is not None and not indexed["missing_file_metadata"]
            and previous_digests.get(plugin_id) == inventory.digests[plugin_id]
            and indexed["file_signature"] == file_signature
        ):
            continue
        try:
            result = refresh_plugin_index(cache, storage, plugin_id, download_counts=download_counts)
            if result:
                indexed_count += 1
        except Exception as exc:
            errors.append(f"{plugin_id}: {exc}")

    # Verify the inventory before tombstoning. The pre-scan digests remain the
    # baseline after a race so the next patrol visits every changed plugin.
    try:
        post_inventory = scan_plugin_catalog(storage)
    except OSError as exc:
        errors.append(str(exc))
        return _plugin_refresh_storage_failure(cache, started, now, errors, indexed_count=indexed_count)

    for plugin_id in existing.keys() - inventory.signatures.keys() - post_inventory.signatures.keys():
        try:
            deleted_count += int(_mark_plugin_deleted(cache, plugin_id, storage=storage, require_catalog_root=True))
        except (OSError, sqlite3.Error, PluginCatalogUnavailable) as exc:
            errors.append(f"{plugin_id}: {exc}")

    elapsed_ms = int((time.monotonic() - started) * 1000)
    finished_at = _now_iso()

    changed_during_refresh = inventory.signature != post_inventory.signature
    if not errors and not changed_during_refresh:
        from services.plugin_package_requirements import package_requirement_storage_key

        with closing(cache.get_db()) as db, db:
            db.execute(
                """INSERT INTO plugin_catalog_state (singleton, storage_key, completed_at) VALUES (1, ?, ?)
                   ON CONFLICT(singleton) DO UPDATE SET storage_key = excluded.storage_key,
                   completed_at = excluded.completed_at""",
                (package_requirement_storage_key(storage), finished_at),
            )
    with closing(cache.get_read_db()) as db:
        active_count = db.execute("SELECT COUNT(*) FROM plugin_index WHERE is_deleted = 0").fetchone()[0]
    status = "error" if errors else "ready"
    cache.index_states.update(
        "plugins",
        status=status,
        signature=inventory.signature,
        finished_at=finished_at,
        item_count=active_count,
        duration_ms=elapsed_ms,
        error="; ".join(errors[-3:]) if errors else "",
    )
    return {
        "indexed_count": indexed_count,
        "deleted_count": deleted_count,
        "duration_ms": elapsed_ms,
        "errors": errors,
        "status": status,
        "changed_during_refresh": changed_during_refresh,
    }


# ---------------------------------------------------------------------------
# Read from index
# ---------------------------------------------------------------------------

def get_plugin_catalog_from_index(
    cache: CacheManager,
    download_counts: dict[str, int] | None,
    *,
    summary_only: bool = False,
    storage: Path | None = None,
) -> list[dict[str, Any]] | None:
    """Read plugin records. Public callers require a verified inventory."""
    columns = (
        "plugin_id, name, description, author, category, latest_version, requires_version, has_icon, modified"
        if summary_only else "*"
    )
    if download_counts is None:
        columns += ", (SELECT COUNT(*) FROM download_log WHERE plugin_id = plugin_index.plugin_id) AS counted_downloads"
    try:
        with closing(cache.get_read_db()) as db:
            db.execute("BEGIN")
            if storage is not None and not _has_plugin_catalog_snapshot(db, storage):
                raise PluginCatalogUnavailable("Plugin catalog has not been initialized")
            rows = db.execute(
                f"SELECT {columns} FROM plugin_index WHERE is_deleted = 0 ORDER BY plugin_id"
            ).fetchall()
        if not rows and storage is None:
            return None

        items: list[dict[str, Any]] = []
        for row in rows:
            item = dict(row)
            item["id"] = item["plugin_id"]
            # Disk-scanned catalog items expose ``version`` and ``requires``.
            # Keep the indexed read model shape identical so public list views
            # do not silently lose version metadata when the index is ready.
            item["version"] = item.get("latest_version", "")
            item["requires"] = item.get("requires_version", "")
            item["has_icon"] = bool(item.get("has_icon", 0))
            item["total_downloads"] = (
                download_counts.get(item["plugin_id"], 0) if download_counts is not None else item.pop("counted_downloads")
            )
            items.append(item)
        return items
    except (OSError, sqlite3.Error) as exc:
        if storage is not None:
            raise PluginCatalogUnavailable("Plugin catalog is temporarily unavailable") from exc
        print(f"[plugin_index] get_plugin_catalog_from_index failed: {exc}")
        return None


def get_plugin_detail_from_index(
    cache: CacheManager,
    plugin_id: str,
    *,
    storage: Path,
    archive_page: int | None = None,
    archive_page_size: int = 20,
) -> dict[str, Any] | None:
    """Read plugin detail from plugin_index + package_index tables.

    Returns a dict compatible with the old get_plugin_detail API including:
    id, version, latest_version, requires, requires_version, readme, changelog,
    current_packages, historical_packages, all_packages, has_icon, total_downloads,
    name, description, author, url, category, modified, etc.

    Missing hashes stay pending. A requirement that has not been verified
    cannot be substituted with the plugin's current host requirement. A paged
    detail requires verification of its current and visible archived packages.
    """
    try:
        with closing(cache.get_read_db()) as db:
            db.execute("BEGIN")
            if not _has_plugin_catalog_snapshot(db, storage):
                raise PluginCatalogUnavailable("Plugin catalog has not been initialized")
            row = db.execute(
                "SELECT * FROM plugin_index WHERE plugin_id = ? AND is_deleted = 0",
                (plugin_id,),
            ).fetchone()
            if not row:
                return None
            downloads = db.execute(
                "SELECT COUNT(*) FROM download_log WHERE plugin_id = ?", (plugin_id,),
            ).fetchone()[0]
            pkg_rows = _read_indexed_packages(db, storage, plugin_id)

        detail = dict(row)
        # Ensure all fields the old API returned are present
        detail["id"] = detail["plugin_id"]
        # "version" alias for latest_version
        detail["version"] = detail.get("latest_version", "")
        # "requires" alias for requires_version
        detail["requires"] = detail.get("requires_version", "")
        detail["total_downloads"] = downloads
        # Convert has_icon from int to bool
        detail["has_icon"] = bool(detail.get("has_icon", 0))

        current_packages = []
        historical_packages = []
        for pkg_row in pkg_rows:
            pkg = {
                "version": pkg_row["version"],
                "filename": pkg_row["filename"],
                "size": pkg_row["size"],
                "source": pkg_row["source"],
                "relative_path": pkg_row["relative_path"],
                "modified": pkg_row["modified"],
            }
            if pkg_row["file_hash"]:
                pkg["fileHash"] = pkg_row["file_hash"]
            else:
                pkg["hashPending"] = True
            if pkg_row["source"] == "current":
                current_packages.append(pkg)
            else:
                historical_packages.append(pkg)

        # SQLite text ordering puts 1.1.7.8 between 1.1.7.80 and 1.1.7.79.
        # Reuse the filesystem scanner's numeric version ordering so indexed
        # and fallback responses expose the same newest-first contract.
        from plugin_marketplace import package_sort_key
        current_packages.sort(key=package_sort_key, reverse=True)
        historical_packages.sort(key=package_sort_key, reverse=True)

        detail["packages"] = current_packages
        detail["current_packages"] = current_packages
        detail["historical_packages"] = historical_packages
        detail["all_packages"] = current_packages + historical_packages
        visible_paths = None
        if archive_page is not None:
            archive_items, _, _, _ = paginate_plugin_summaries(
                historical_packages, page=archive_page, page_size=archive_page_size,
            )
            visible_paths = {pkg["relative_path"] for pkg in current_packages + archive_items}
        detail["package_requirements"] = _read_package_requirements(
            plugin_id, pkg_rows, detail["version"], detail["requires"], visible_paths=visible_paths,
        )
        # readme/changelog already in detail from plugin_index row
        detail["readme"] = detail.get("readme", "")
        detail["changelog"] = detail.get("changelog", "")

        return detail
    except (OSError, sqlite3.Error) as exc:
        raise PluginCatalogUnavailable("Plugin metadata is temporarily unavailable") from exc


def is_plugin_index_populated(cache: CacheManager) -> bool:
    """Check if plugin_index has any entries."""
    db = cache.get_db()
    try:
        row = db.execute(
            "SELECT COUNT(*) AS cnt FROM plugin_index WHERE is_deleted = 0"
        ).fetchone()
        return bool(row and row["cnt"] > 0)
    except Exception:
        return False
    finally:
        db.close()


def has_active_packages_missing_file_metadata(cache: CacheManager) -> bool:
    """Return whether startup refresh must repair legacy package metadata."""
    db = cache.get_db()
    try:
        row = db.execute(
            """SELECT 1 FROM package_index
               WHERE is_deleted = 0 AND (file_hash IS NULL OR file_hash = ''
                                         OR file_signature IS NULL OR file_signature = '')
               LIMIT 1"""
        ).fetchone()
        return row is not None
    except Exception:
        return False
    finally:
        db.close()


def get_plugin_index_state(cache: CacheManager) -> dict[str, Any] | None:
    """Get the current index_state for 'plugins' scope."""
    return cache.index_states.get("plugins")
