from __future__ import annotations

import os
import sqlite3
from contextlib import closing
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Callable

from db_cache import CacheManager


GetDb = Callable[[], Any]
GetUploadAuth = Callable[[], tuple[str, str]]


def probe_public_catalogs(cache: CacheManager, storage: Path) -> dict[str, Any]:
    """Inspect committed public catalogs without initializing or probing artifact storage."""
    from services.app_publication import read_published_app_version
    from services.artifact_index import has_tool_index_snapshot
    from services.cvws_catalog import has_cvws_catalog
    from services.plugin_index import has_plugin_catalog_snapshot
    from services.release_catalog import has_release_catalog
    from services.update_catalog import has_update_catalog

    version = None
    ready = dict.fromkeys(("published_version", "releases", "updates", "tools", "plugins", "cvwindowsservice"), False)
    error = None
    try:
        with closing(cache.get_read_db()) as db:
            tables = {row[0] for row in db.execute("SELECT name FROM sqlite_schema WHERE type = 'table'")}
            version = read_published_app_version(db, storage)
        ready["published_version"] = version is not None
        if {"index_state", "release_catalog_state", "release_index"} <= tables:
            ready["releases"] = has_release_catalog(cache, storage)
        if {"index_state", "update_catalog_state", "update_index", "update_other_file_index"} <= tables:
            ready["updates"] = has_update_catalog(cache, storage)
        if {"index_state", "tool_index"} <= tables:
            ready["tools"] = has_tool_index_snapshot(cache, storage)
        if {"plugin_catalog_state", "plugin_index"} <= tables:
            ready["plugins"] = has_plugin_catalog_snapshot(cache, storage)
        if {"cvws_catalog_state", "cvws_package_index"} <= tables:
            ready["cvwindowsservice"] = has_cvws_catalog(cache, storage)
    except (OSError, sqlite3.Error) as exc:
        error = str(exc)

    checks = {
        scope: {"ready": available, "status": "ready" if available else "unavailable" if error else "not_initialized"}
        for scope, available in ready.items()
    }
    checks["published_version"]["version"] = version
    result = {"ready": all(ready.values()) and error is None, "checks": checks}
    if error is not None:
        result["error"] = error
    return result


def prepare_plugin_catalog(cache: CacheManager, storage: Path) -> None:
    """Prepare the storage-bound plugin catalog before checking per-package metadata."""
    from db.schema_version import CURRENT_SCHEMA_VERSION, read_schema_version
    from services.plugin_index import has_plugin_catalog_snapshot, refresh_all_plugin_index

    with closing(cache.get_read_db()) as db:
        schema = read_schema_version(db)
        tables = {
            row[0] for row in db.execute(
                "SELECT name FROM sqlite_schema WHERE type = 'table' AND name IN (?, ?)",
                ("plugin_catalog_state", "plugin_publication_recovery"),
            )
        }
    if schema != CURRENT_SCHEMA_VERSION:
        raise ValueError(f"Plugin catalog preparation requires schema {CURRENT_SCHEMA_VERSION}, found {schema}")
    if len(tables) != 2:
        cache.init_db()
    if has_plugin_catalog_snapshot(cache, storage):
        return

    plugins = storage / "Plugins"
    try:
        plugins.stat()
    except FileNotFoundError:
        # An empty installation can lack this leaf. Do not create an unavailable root.
        with os.scandir(storage) as entries:
            next(entries, None)
        plugins.mkdir(exist_ok=True)

    outcome = refresh_all_plugin_index(cache, storage)
    if outcome.get("changed_during_refresh") and not outcome["errors"]:
        outcome = refresh_all_plugin_index(cache, storage)
    if outcome["status"] != "ready" or outcome["errors"] or not has_plugin_catalog_snapshot(cache, storage):
        detail = "; ".join(outcome["errors"]) or outcome.get("reason") or "no complete storage snapshot was recorded"
        raise RuntimeError(f"Could not initialize the plugin catalog: {detail}")


def probe_android_release_integrity(cache: CacheManager, storage: Path) -> bool:
    """Check that the selected APK has a committed manifest or that no APK is offered."""
    from services.android_update import AndroidUpdateUnavailable, build_indexed_android_update_manifest

    try:
        build_indexed_android_update_manifest(cache, storage)
    except AndroidUpdateUnavailable:
        return False
    return True


def probe_changelog_catalog(cache: CacheManager, storage: Path) -> bool:
    from services.changelog_catalog import has_changelog_catalog

    try:
        return has_changelog_catalog(cache, storage)
    except (OSError, sqlite3.Error):
        return False


def probe_home_overview(cache: CacheManager, storage: Path) -> bool:
    from services.home_overview import has_home_overview

    try:
        return has_home_overview(cache, storage)
    except (OSError, sqlite3.Error):
        return False


def _prepare_published_metadata(cache: CacheManager, storage: Path) -> None:
    from services.changelog_publication import refresh_changelog_catalog
    from services.home_overview import refresh_home_overview
    from services.release_catalog import backfill_android_release_integrity

    android_ready = probe_android_release_integrity(cache, storage)
    changelog_ready = probe_changelog_catalog(cache, storage)
    home_overview_ready = probe_home_overview(cache, storage)
    if android_ready and changelog_ready and home_overview_ready:
        return
    with closing(cache.get_read_db()) as db:
        tables = {row[0] for row in db.execute("SELECT name FROM sqlite_schema WHERE type = 'table'")}
    metadata_tables = {"android_release_integrity", "app_changelog_snapshot", "app_changelog_section", "home_overview_snapshot"}
    if not metadata_tables <= tables:
        cache.init_db()
    if not android_ready:
        backfill_android_release_integrity(cache, storage)
        if not probe_android_release_integrity(cache, storage):
            raise RuntimeError("Could not prepare the Android update manifest")
    if not changelog_ready:
        refresh_changelog_catalog(cache, storage)
        if not probe_changelog_catalog(cache, storage):
            raise RuntimeError("Could not prepare the changelog catalog")
    if not home_overview_ready:
        refresh_home_overview(cache, storage)
        if not probe_home_overview(cache, storage):
            raise RuntimeError("Could not prepare the legacy home overview")


def prepare_public_catalogs(cache: CacheManager, storage: Path) -> dict[str, Any]:
    """Initialize missing public catalogs on a supported existing database."""
    from db.schema_version import CURRENT_SCHEMA_VERSION, read_schema_version
    from services.app_publication import initialize_app_publication
    from services.artifact_index import refresh_release_index, refresh_tool_index, refresh_update_index

    with closing(cache.get_read_db()) as db:
        schema = read_schema_version(db)
    if schema != CURRENT_SCHEMA_VERSION:
        raise ValueError(f"Public catalog preparation requires schema {CURRENT_SCHEMA_VERSION}, found {schema}")

    status = probe_public_catalogs(cache, storage)
    if status["ready"]:
        _prepare_published_metadata(cache, storage)
        return status
    if "error" in status:
        raise RuntimeError(f"Could not inspect public catalogs: {status['error']}")

    checks = status["checks"]
    if not all(checks[scope]["ready"] for scope in ("releases", "updates", "tools", "cvwindowsservice")):
        # The exact schema check above leaves only additive CREATE IF NOT EXISTS statements.
        cache.init_db()
    if not checks["published_version"]["ready"]:
        initialize_app_publication(cache, storage)
    if not checks["plugins"]["ready"]:
        prepare_plugin_catalog(cache, storage)

    for scope, refresh in (
        ("releases", refresh_release_index), ("updates", refresh_update_index), ("tools", refresh_tool_index),
    ):
        if not checks[scope]["ready"] or (scope == "tools" and not checks["cvwindowsservice"]["ready"]):
            outcome = refresh(cache, storage, wait_for_running=True)
            if outcome["errors"] or outcome.get("skipped"):
                detail = "; ".join(outcome["errors"]) or outcome.get("skip_reason", "refresh skipped")
                raise RuntimeError(f"Could not initialize the {scope} catalog: {detail}")

    status = probe_public_catalogs(cache, storage)
    if not status["ready"]:
        missing = ", ".join(scope for scope, check in status["checks"].items() if not check["ready"])
        raise RuntimeError(f"Public catalogs still unready: {status.get('error') or missing}")
    _prepare_published_metadata(cache, storage)
    return status


def validate_runtime_config(
    config: dict[str, Any],
    *,
    default_secret_key: str,
    default_upload_auth: dict[str, Any],
) -> list[str]:
    issues: list[str] = []
    if str(config.get("secret_key", "")).strip() == default_secret_key:
        issues.append("secret_key must be changed from the default value")

    auth_config = config.get("upload_auth") or {}
    if not isinstance(auth_config, dict):
        auth_config = {}
    username = str(auth_config.get("username", "")).strip()
    password = str(auth_config.get("password", ""))
    if (
        username == str(default_upload_auth.get("username", "")).strip()
        and password == str(default_upload_auth.get("password", ""))
    ):
        issues.append("upload_auth.username/password must be changed from the default values")
    if not username or not password:
        issues.append("upload_auth.username and upload_auth.password must be configured")
    try:
        from services.access_analytics import reporting_utc_offset_minutes
        reporting_utc_offset_minutes(config)
    except ValueError as exc:
        issues.append(str(exc))
    try:
        from services.app_download_replicas import configured_app_download_replica_root
        configured_app_download_replica_root(config)
    except ValueError as exc:
        issues.append(str(exc))
    return issues


def probe_database(get_db: GetDb) -> tuple[bool, str | None]:
    try:
        db = get_db()
        db.execute("SELECT 1").fetchone()
        db.close()
        return True, None
    except Exception as exc:  # pragma: no cover - defensive wrapper
        return False, str(exc)


def directory_check(path: Path, *, ensure: bool = False) -> dict[str, Any]:
    error = ""
    if ensure:
        try:
            path.mkdir(parents=True, exist_ok=True)
        except OSError as exc:
            error = str(exc)

    exists = path.exists()
    is_dir = path.is_dir()
    probe_path = path if exists else path.parent
    writable = probe_path.exists() and os.access(probe_path, os.W_OK)
    ok = exists and is_dir and writable and not error
    return {
        "path": str(path),
        "exists": exists,
        "isDir": is_dir,
        "writable": writable,
        "ok": ok,
        "error": error,
    }


def build_health_payload(
    *,
    storage: Path,
    db_path: Path,
    config: dict[str, Any],
) -> dict[str, Any]:
    return {
        "status": "ok",
        "service": "ColorVision Marketplace",
        "time": datetime.now(timezone.utc).isoformat(),
        "storagePath": str(storage),
        "dbPath": str(db_path),
        "debug": bool(config.get("debug")),
    }


def build_public_ready_payload(cache: CacheManager, storage: Path) -> dict[str, Any]:
    catalogs = probe_public_catalogs(cache, storage)
    ready = catalogs["ready"]
    payload = {
        "status": "ready" if ready else "degraded",
        "scope": "public",
        "ready": ready,
        "time": datetime.now(timezone.utc).isoformat(),
        "checks": catalogs["checks"],
    }
    if "error" in catalogs:
        payload["issues"] = ["public catalog database is unavailable"]
    return payload


def build_ready_payload(
    *,
    storage: Path,
    db_path: Path,
    config: dict[str, Any],
    get_db: GetDb,
    get_upload_auth: GetUploadAuth,
    cache_manager: Any = None,
) -> dict[str, Any]:
    storage_check = directory_check(storage, ensure=True)
    plugins_check = directory_check(storage / "Plugins", ensure=True)
    db_ok, db_error = probe_database(get_db)
    username, password = get_upload_auth()
    auth_ok = bool(username and password)

    issues: list[str] = []
    if not storage_check["ok"]:
        issues.append("storage path is not ready for uploads")
    if not plugins_check["ok"]:
        issues.append("Plugins directory is not ready for uploads")
    if not db_ok:
        issues.append("database is not ready")
    if not auth_ok:
        issues.append("upload authentication is not configured")
    if cache_manager is not None and db_ok:
        from services.plugin_publication_recovery import has_unrecovered_plugin_publications

        try:
            if has_unrecovered_plugin_publications(cache_manager, storage):
                issues.append("plugin publication recovery is pending")
        except (OSError, sqlite3.Error):
            issues.append("plugin publication recovery status is unavailable")

    # Index status summary (non-breaking addition)
    index_summary: dict[str, Any] = {}
    if cache_manager is not None and db_ok:
        try:
            db = cache_manager.get_db()
            for scope in ("plugins", "releases", "updates", "tools"):
                row = db.execute("SELECT status, item_count, last_error FROM index_state WHERE scope = ?", (scope,)).fetchone()
                index_summary[scope] = {
                    "status": row["status"] if row else "not_initialized",
                    "item_count": row["item_count"] if row else 0,
                    "has_error": bool(row and row["last_error"]),
                }
            db.close()
        except Exception:
            pass

    ready = not issues
    payload: dict[str, Any] = {
        "status": "ready" if ready else "degraded",
        "ready": ready,
        "time": datetime.now(timezone.utc).isoformat(),
        "checks": {
            "storage": storage_check,
            "plugins": plugins_check,
            "database": {
                "path": str(db_path),
                "ok": db_ok,
                "error": db_error or "",
            },
            "uploadAuth": {
                "ok": auth_ok,
                "usernameConfigured": bool(username),
                "passwordConfigured": bool(password),
            },
        },
        "issues": issues,
    }
    if index_summary:
        payload["indexes"] = index_summary
    return payload

