"""
Lightweight task scheduler for ColorVision Marketplace.

Provides periodic background jobs for:
  - plugin_index_check: verify Plugins directory signature
  - cache_cleanup: delete expired cache_entry rows
  - password_recovery_cleanup: bound transient account-security state
  - job_history_retention: bound completed scheduler history
  - admin_data_retention: bound audit rows and recognized database snapshots
  - database_backup: create a daily privacy-cleaned database snapshot
  - setup_download_check: verify the published download assistant
  - app_download_replica_check: maintain the opt-in desktop package replicas
  - startup_index_check: ensure plugin_index is populated
"""

from __future__ import annotations

import json
import sqlite3
import threading
import time
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any, Callable

from db_cache import CacheManager


CATALOG_VERIFY_INTERVAL_SECONDS = 86400
CATALOG_RETRY_SECONDS = 3600
CATALOG_CHANGED_RETRY_SECONDS = 300
_CATALOG_DEFAULT_CONFIG = json.dumps({"default_interval_seconds": CATALOG_VERIFY_INTERVAL_SECONDS})


@dataclass(frozen=True)
class _CatalogCheck:
    summary: str
    retry_interval_seconds: int | None = None


def _now_iso() -> str:
    return datetime.now(timezone.utc).isoformat()


# ---------------------------------------------------------------------------
# Job registry
# ---------------------------------------------------------------------------

DEFAULT_JOBS = [
    {
        "id": "plugin_index_check",
        "name": "Plugin Index Check",
        "job_type": "index_check",
        "interval_seconds": CATALOG_VERIFY_INTERVAL_SECONDS,
        "legacy_default_interval_seconds": 300,
        "config": _CATALOG_DEFAULT_CONFIG,
    },
    {
        "id": "release_index_check",
        "name": "Release Index Check",
        "job_type": "index_check",
        "interval_seconds": 86400,
        "config": "{}",
    },
    {
        "id": "update_index_check",
        "name": "Update Index Check",
        "job_type": "index_check",
        "interval_seconds": 86400,
        "config": "{}",
    },
    {
        "id": "tool_index_check",
        "name": "Tool Index Check",
        "job_type": "index_check",
        "interval_seconds": CATALOG_VERIFY_INTERVAL_SECONDS,
        "legacy_default_interval_seconds": 600,
        "config": _CATALOG_DEFAULT_CONFIG,
    },
    {
        "id": "setup_download_check",
        "name": "Setup Download Check",
        "job_type": "index_check",
        "interval_seconds": 86400,
        "config": "{}",
    },
    {
        "id": "app_download_replica_check",
        "name": "Desktop Package Replica Check",
        "job_type": "index_check",
        "interval_seconds": 86400,
        "config": "{}",
    },
    {
        "id": "cache_cleanup",
        "name": "Cache Cleanup",
        "job_type": "cache_cleanup",
        "interval_seconds": 3600,
        "config": "{}",
    },
    {
        "id": "password_recovery_cleanup",
        "name": "Account Security Cleanup",
        "job_type": "security_cleanup",
        "interval_seconds": 3600,
        "config": "{}",
    },
    {
        "id": "access_analytics_retention",
        "name": "Access Analytics Retention",
        "job_type": "analytics_retention",
        "interval_seconds": 86400,
        "config": "{}",
    },
    {
        "id": "job_history_retention",
        "name": "Job History Retention",
        "job_type": "history_retention",
        "interval_seconds": 86400,
        "config": "{}",
    },
    {
        "id": "admin_data_retention",
        "name": "Admin Data Retention",
        "job_type": "data_retention",
        "interval_seconds": 86400,
        "config": "{}",
    },
    {
        "id": "database_backup",
        "name": "Database Backup",
        "job_type": "database_backup",
        "interval_seconds": 86400,
        "config": "{}",
    },
    {
        "id": "startup_index_check",
        "name": "Startup Index Check",
        "job_type": "startup_check",
        "interval_seconds": 0,  # run once
        "config": "{}",
    },
]


def ensure_default_jobs(cache: CacheManager):
    """Register scheduled jobs and update known legacy defaults."""
    cache.jobs.ensure_defaults(DEFAULT_JOBS, _now_iso())


# ---------------------------------------------------------------------------
# Job execution
# ---------------------------------------------------------------------------

def run_job_now(
    cache: CacheManager,
    storage: Path,
    config_getter: Callable[[], dict[str, Any]],
    get_db: Callable[[], Any],
    job_id: str,
    *,
    scheduled: bool = False,
) -> dict[str, Any]:
    """Execute a job immediately and record the run."""
    started = time.monotonic()
    started_at = _now_iso()

    # Record job run start
    run_id = cache.jobs.start_run(job_id, started_at)
    if run_id is None:
        return {
            "job_id": job_id,
            "run_id": None,
            "status": "skipped",
            "duration_ms": 0,
            "summary": "Job is already running",
            "error": "Job is already running",
        }

    status = "success"
    summary = ""
    error = ""
    retry_interval_seconds = None

    try:
        if job_id == "plugin_index_check":
            check = _run_plugin_index_check(cache, storage, get_db)
            summary, retry_interval_seconds = check.summary, check.retry_interval_seconds
        elif job_id == "release_index_check":
            from services.changelog_publication import refresh_changelog_catalog
            from services.home_overview import refresh_home_overview
            from services.release_catalog import VERIFY_INTERVAL_SECONDS

            summary = _run_artifact_index_check(cache, storage, "releases", scheduled=scheduled).summary
            if refresh_changelog_catalog(cache, storage, minimum_interval=VERIFY_INTERVAL_SECONDS if scheduled else 0):
                summary += ". Updated the changelog catalog"
            try:
                if refresh_home_overview(cache, storage, minimum_interval=CATALOG_VERIFY_INTERVAL_SECONDS if scheduled else 0):
                    summary += ". Verified the Home overview"
            except (OSError, sqlite3.Error) as exc:
                summary += f". Kept the previous Home overview ({exc})"
                retry_interval_seconds = CATALOG_RETRY_SECONDS
        elif job_id == "update_index_check":
            summary = _run_artifact_index_check(cache, storage, "updates", scheduled=scheduled).summary
        elif job_id == "tool_index_check":
            tools = _run_artifact_index_check(cache, storage, "tools")
            spectrum = _check_spectrum_tool_snapshot(cache, storage, scheduled=scheduled)
            summary = f"{tools.summary}. {spectrum.summary}"
            retry_interval_seconds = min(
                (check.retry_interval_seconds for check in (tools, spectrum) if check.retry_interval_seconds is not None),
                default=None,
            )
        elif job_id == "setup_download_check":
            from services.setup_download import verify_download_assistant
            available = verify_download_assistant(cache, storage)
            summary = "Published download assistant verified" if available else "No verified download assistant available"
        elif job_id == "app_download_replica_check":
            from services.app_download_replicas import maintain_app_download_replicas
            summary = maintain_app_download_replicas(cache, storage, config_getter())
        elif job_id == "cache_cleanup":
            summary = _run_cache_cleanup(cache)
        elif job_id == "password_recovery_cleanup":
            summary = _run_password_recovery_cleanup(cache)
        elif job_id == "transfer_file_cleanup":
            # Existing databases can still contain the retired cleanup job.
            summary = "Transfer files are retained; expired shares are hidden and unavailable"
        elif job_id == "access_analytics_retention":
            summary = _run_access_analytics_retention(cache, get_db, config_getter)
        elif job_id == "job_history_retention":
            summary = _run_job_history_retention(cache, config_getter)
        elif job_id == "admin_data_retention":
            summary = _run_admin_data_retention(cache, config_getter)
        elif job_id == "database_backup":
            summary = _run_database_backup(cache, config_getter)
        elif job_id == "startup_index_check":
            summary = _run_startup_check(cache, storage, get_db)
        else:
            summary = f"Unknown job type: {job_id}"
            status = "error"
    except Exception as exc:
        status = "error"
        error = str(exc)
        summary = f"Job failed: {exc}"
        if job_id in {"plugin_index_check", "tool_index_check"}:
            retry_interval_seconds = CATALOG_RETRY_SECONDS
        print(f"[scheduler] job {job_id} failed: {exc}")

    elapsed_ms = int((time.monotonic() - started) * 1000)
    finished_at = _now_iso()

    # Update job run record
    cache.jobs.complete_run(
        run_id,
        job_id,
        status=status,
        finished_at=finished_at,
        duration_ms=elapsed_ms,
        summary=summary,
        error=error,
        now_epoch_seconds=time.time(),
        retry_interval_seconds=retry_interval_seconds,
    )

    return {
        "job_id": job_id,
        "run_id": run_id,
        "status": status,
        "duration_ms": elapsed_ms,
        "summary": summary,
        "error": error,
    }


def _backfill_plugin_metadata(cache: CacheManager, storage: Path) -> _CatalogCheck:
    from services.plugin_icon_snapshot import backfill_plugin_icons
    from services.plugin_package_requirements import backfill_package_requirements

    messages = []
    retry_interval_seconds = None
    for label, backfill in (("plugin icons", backfill_plugin_icons), ("package host requirements", backfill_package_requirements)):
        try:
            count = backfill(cache, storage)
        except (OSError, sqlite3.Error) as exc:
            messages.append(f"{label}: backfill deferred ({exc})")
            retry_interval_seconds = CATALOG_RETRY_SECONDS
        else:
            if count:
                messages.append(f"{label}: {count} backfilled")
    return _CatalogCheck(". ".join(messages), retry_interval_seconds)


def _run_plugin_index_check(cache: CacheManager, storage: Path, get_db: Callable) -> _CatalogCheck:
    """Verify the plugin inventory and refresh changed entries."""
    from plugin_marketplace import scan_plugin_catalog
    from services.plugin_index import has_active_packages_missing_file_metadata, has_plugin_catalog_snapshot, refresh_all_plugin_index
    from services.plugin_package_requirements import has_pending_package_requirements
    from services.plugin_publication_recovery import has_unrecovered_plugin_publications

    if has_unrecovered_plugin_publications(cache, storage):
        raise OSError("Plugin publication recovery is pending")

    state = cache.index_states.get("plugins")
    try:
        inventory = scan_plugin_catalog(storage)
    except OSError as exc:
        cache.index_states.update("plugins", status="error", item_count=state["item_count"] if state else 0, error=str(exc))
        raise
    stored_sig = state["signature"] if state else ""
    stored_status = state["status"] if state else ""

    if (inventory.signature == stored_sig and stored_status == "ready" and has_plugin_catalog_snapshot(cache, storage)
            and not has_active_packages_missing_file_metadata(cache)):
        metadata = _backfill_plugin_metadata(cache, storage)
        summary = f"No changes detected; {metadata.summary}" if metadata.summary else "No changes detected"
        retry = CATALOG_RETRY_SECONDS if has_pending_package_requirements(cache, storage) else metadata.retry_interval_seconds
        return _CatalogCheck(summary, retry)

    download_counts: dict[str, int] = {}
    try:
        from download_stats import get_download_counts
        download_counts = get_download_counts(get_db)
    except Exception:
        pass

    result = refresh_all_plugin_index(cache, storage, download_counts=download_counts, patrol_inventory=inventory)
    if result.get("status") == "skipped":
        return _CatalogCheck("Plugin refresh already in progress", CATALOG_CHANGED_RETRY_SECONDS)
    if result.get("status") == "error":
        raise OSError("; ".join(result["errors"]))
    summary = f"Refreshed: {result['indexed_count']} indexed, {result['deleted_count']} deleted"
    if result.get("changed_during_refresh"):
        return _CatalogCheck(f"{summary}. Changes queued for next check", CATALOG_CHANGED_RETRY_SECONDS)
    pending = has_active_packages_missing_file_metadata(cache) or has_pending_package_requirements(cache, storage)
    return _CatalogCheck(summary, CATALOG_RETRY_SECONDS if pending else None)


def _run_artifact_index_check(cache: CacheManager, storage: Path, scope: str, *, scheduled: bool = False) -> _CatalogCheck:
    """Verify registered releases/updates or check the tools directory signature."""
    from services.artifact_index import (
        get_index_state,
        refresh_release_index,
        refresh_update_index,
        refresh_tool_index,
    )

    if scope in {"releases", "updates"}:
        from services import release_catalog, update_catalog

        if scope == "releases":
            has_catalog = release_catalog.has_release_catalog
            verify = release_catalog.verify_release_catalog
            refresh = refresh_release_index
            interval = release_catalog.VERIFY_INTERVAL_SECONDS
        else:
            has_catalog = update_catalog.has_update_catalog
            verify = update_catalog.verify_update_catalog
            refresh = refresh_update_index
            interval = update_catalog.VERIFY_INTERVAL_SECONDS
        if not has_catalog(cache, storage):
            result = refresh(cache, storage)
            if result.get("errors"):
                raise OSError("; ".join(result["errors"]))
            if result.get("skipped"):
                return _CatalogCheck(f"{scope}: Refresh already in progress")
            return _CatalogCheck(f"{scope}: Imported {result['indexed_count']} artifacts")
        try:
            changed = verify(cache, storage, minimum_interval=interval if scheduled else 0)
        except OSError as exc:
            state = get_index_state(cache, scope) or {}
            cache.index_states.update(scope, status="error", item_count=state.get("item_count", 0), error=str(exc))
            raise
        if changed is None:
            summary = f"{scope}: Next verification is not due"
        else:
            summary = f"{scope}: Verified {changed} availability changes" if changed else f"{scope}: No changes detected"
        if scope == "releases" and release_catalog.backfill_android_release_integrity(cache, storage):
            summary += ". Registered Android update digest"
        return _CatalogCheck(summary)

    if scope != "tools":
        return _CatalogCheck(f"Unknown scope: {scope}")

    result = refresh_tool_index(cache, storage, only_if_changed=True)
    if result["errors"]:
        raise OSError("; ".join(result["errors"]))
    if result.get("skipped"):
        return _CatalogCheck(f"{scope}: Refresh already in progress", CATALOG_CHANGED_RETRY_SECONDS)
    if result.get("unchanged"):
        return _CatalogCheck(f"{scope}: No changes detected")
    summary = f"{scope}: Refreshed {result['indexed_count']} items in {result['duration_ms']}ms"
    if result.get("changed_during_refresh"):
        return _CatalogCheck(f"{summary}. Changes queued for next check", CATALOG_CHANGED_RETRY_SECONDS)
    return _CatalogCheck(summary)


def _run_cache_cleanup(cache: CacheManager) -> str:
    deleted = cache.cleanup_expired_cache()
    return f"Cleaned {deleted} expired cache entries"


def _run_password_recovery_cleanup(cache: CacheManager) -> str:
    from services.account_security_cleanup import cleanup_account_security_data

    result = cleanup_account_security_data(cache)
    return (
        f"Expired {result['password_recovery_expired']} password recovery requests; "
        f"expired {result['sessions_expired']} inactive sessions; "
        f"deleted {result['sessions_deleted']} revoked sessions, "
        f"{result['login_attempts_deleted']} login attempts, "
        f"{result['registration_limits_deleted']} registration limits, "
        f"{result['password_recovery_limits_deleted']} recovery limits, and "
        f"{result['password_recovery_deleted']} resolved recovery requests"
    )


def _run_access_analytics_retention(
    cache: CacheManager,
    get_db: Callable[[], Any],
    config_getter: Callable[[], dict[str, Any]],
) -> str:
    from services.access_analytics import (
        prune_access_analytics,
        prune_access_analytics_backups,
        reporting_utc_offset_minutes,
    )

    config = config_getter()
    retention_days = int(config.get("access_analytics_retention_days", 90) or 90)
    utc_offset_minutes = reporting_utc_offset_minutes(config)
    result = prune_access_analytics(
        get_db,
        retention_days=retention_days,
        utc_offset_minutes=utc_offset_minutes,
    )
    backup_result = prune_access_analytics_backups(
        cache.db_path.parent,
        retention_days=retention_days,
        utc_offset_minutes=utc_offset_minutes,
    )
    if backup_result["errors"]:
        raise RuntimeError("; ".join(backup_result["errors"][:3]))
    return (
        f"Pruned {result['deleted']} live and {backup_result['deleted']} backup "
        f"access analytics rows before {result['cutoffDay']} "
        f"across {backup_result['backups']} backups"
    )


def _run_job_history_retention(
    cache: CacheManager,
    config_getter: Callable[[], dict[str, Any]],
) -> str:
    from services.access_analytics import parse_bounded_int

    config = config_getter()
    retention_days = parse_bounded_int(
        config.get("job_run_retention_days"),
        name="job_run_retention_days",
        default=30,
        minimum=1,
        maximum=3650,
    )
    cutoff = datetime.now(timezone.utc) - timedelta(days=retention_days)
    deleted = cache.jobs.prune_history_before(cutoff.isoformat())
    return (
        f"Pruned {deleted} job runs before {cutoff.date().isoformat()} "
        f"({retention_days} days retained)"
    )


def _run_admin_data_retention(
    cache: CacheManager,
    config_getter: Callable[[], dict[str, Any]],
) -> str:
    from services.admin_data_retention import run_admin_data_retention

    result = run_admin_data_retention(
        cache.get_db,
        cache.db_path.parent,
        config_getter(),
    )
    if result["errors"]:
        raise RuntimeError("; ".join(result["errors"][:3]))
    return (
        f"Pruned {result['audit']['deleted']} audit rows and "
        f"{result['backupAudit']['deleted']} snapshot audit rows; "
        f"invalidated {result['backupSecurity']['accountsInvalidated']} snapshot accounts and "
        f"scrubbed {result['backupSecurity']['deleted']} transient security rows; "
        f"removed {result['backupFiles']['removedCount']} old database backups "
        f"(limit {result['backupFiles']['keepCount']})"
    )


def _run_database_backup(
    cache: CacheManager,
    config_getter: Callable[[], dict[str, Any]],
) -> str:
    from services.database_backup import create_database_backup

    result = create_database_backup(cache, config_getter())
    retention = result["backup_retention"]
    warning_count = len(retention["errors"])
    warning = f"; {warning_count} retention warning(s)" if warning_count else ""
    return (
        f"Created {result['backup_name']} ({result['backup_size_bytes']} bytes); "
        f"invalidated {result['security_accounts_invalidated']} snapshot accounts and "
        f"scrubbed {result['security_rows_deleted']} transient security rows; "
        f"retained {retention['afterCount']} of {retention['keepCount']} backups"
        f"{warning}"
    )


def _check_spectrum_tool_snapshot(
    cache: CacheManager, storage: Path, *, scheduled: bool, initialize_only: bool = False,
) -> _CatalogCheck:
    from services.spectrum_release import (
        TOOL_SNAPSHOT_VERIFY_INTERVAL_SECONDS,
        TOOL_SNAPSHOT_RETRY_INTERVAL_SECONDS,
        SpectrumReleaseError,
        refresh_spectrum_tool_snapshot,
        spectrum_tool_retry_interval,
    )

    try:
        refreshed = refresh_spectrum_tool_snapshot(
            cache, storage, minimum_interval=TOOL_SNAPSHOT_VERIFY_INTERVAL_SECONDS if scheduled else 0,
            initialize_only=initialize_only,
        )
    except (OSError, SpectrumReleaseError) as exc:
        return _CatalogCheck(f"Spectrum: kept previous snapshot ({exc})", TOOL_SNAPSHOT_RETRY_INTERVAL_SECONDS)
    if refreshed:
        return _CatalogCheck("Spectrum: verified snapshot")
    retry = spectrum_tool_retry_interval(cache, storage)
    return _CatalogCheck("Spectrum: verification retry pending" if retry else "Spectrum: next verification is not due", retry)


def _run_startup_check(cache: CacheManager, storage: Path, get_db: Callable) -> str:
    """If plugin_index is empty, do a full refresh. Also check artifact indexes."""
    from services.android_update import AndroidUpdateUnavailable
    from services.artifact_index import has_tool_index_snapshot, startup_check_all_indexes
    from services.changelog_catalog import has_changelog_catalog
    from services.changelog_publication import refresh_changelog_catalog
    from services.cvws_catalog import has_cvws_catalog
    from services.home_overview import has_home_overview, refresh_home_overview
    from services.plugin_index import has_active_packages_missing_file_metadata, has_plugin_catalog_snapshot
    from services.plugin_package_requirements import has_pending_package_requirements
    from services.plugin_publication_recovery import has_unrecovered_plugin_publications
    from services.release_catalog import backfill_android_release_integrity, has_release_catalog

    parts = []
    retries: dict[str, int] = {}

    # Plugin index
    plugin_index_missing = not has_plugin_catalog_snapshot(cache, storage)
    package_metadata_missing = has_active_packages_missing_file_metadata(cache)
    if has_unrecovered_plugin_publications(cache, storage):
        parts.append("plugins: kept previous index (publication recovery pending)")
        retries["plugin_index_check"] = CATALOG_CHANGED_RETRY_SECONDS
    elif plugin_index_missing or package_metadata_missing:
        from services.plugin_index import refresh_all_plugin_index
        download_counts: dict[str, int] = {}
        try:
            from download_stats import get_download_counts
            download_counts = get_download_counts(get_db)
        except Exception:
            pass
        result = refresh_all_plugin_index(cache, storage, download_counts=download_counts)
        if result.get("status") == "error":
            parts.append(f"plugins: kept previous index ({'; '.join(result['errors'])})")
            retries["plugin_index_check"] = CATALOG_RETRY_SECONDS
        else:
            action = "hashes backfilled" if package_metadata_missing and not plugin_index_missing else "indexed"
            parts.append(f"plugins: {result['indexed_count']} {action}")
            if result.get("status") == "skipped" or result.get("changed_during_refresh"):
                retries["plugin_index_check"] = CATALOG_CHANGED_RETRY_SECONDS
            elif has_active_packages_missing_file_metadata(cache) or has_pending_package_requirements(cache, storage):
                retries["plugin_index_check"] = CATALOG_RETRY_SECONDS
    else:
        parts.append("plugins: already populated")
        metadata = _backfill_plugin_metadata(cache, storage)
        if metadata.summary:
            parts.append(metadata.summary)
        if metadata.retry_interval_seconds or has_pending_package_requirements(cache, storage):
            retries["plugin_index_check"] = CATALOG_RETRY_SECONDS

    # Artifact indexes
    artifact_summary = startup_check_all_indexes(cache, storage)
    parts.append(artifact_summary)
    try:
        if has_release_catalog(cache, storage) and backfill_android_release_integrity(cache, storage):
            parts.append("Android: registered published update digest")
    except (OSError, sqlite3.Error, AndroidUpdateUnavailable) as exc:
        parts.append(f"Android: update digest preparation deferred ({exc})")
    try:
        if not has_changelog_catalog(cache, storage) and refresh_changelog_catalog(cache, storage):
            parts.append("Changelog: registered snapshot")
    except (OSError, ValueError, sqlite3.Error, RuntimeError) as exc:
        parts.append(f"Changelog: snapshot preparation deferred ({exc})")
    try:
        if not has_home_overview(cache, storage) and refresh_home_overview(cache, storage):
            parts.append("Home: registered directory overview")
    except (OSError, sqlite3.Error) as exc:
        parts.append(f"Home: directory overview preparation deferred ({exc})")
        retries["release_index_check"] = CATALOG_RETRY_SECONDS
    spectrum = _check_spectrum_tool_snapshot(cache, storage, scheduled=True, initialize_only=True)
    parts.append(spectrum.summary)
    if not has_tool_index_snapshot(cache, storage) or not has_cvws_catalog(cache, storage):
        retries["tool_index_check"] = CATALOG_RETRY_SECONDS
    if spectrum.retry_interval_seconds is not None:
        retries["tool_index_check"] = min(retries.get("tool_index_check", spectrum.retry_interval_seconds), spectrum.retry_interval_seconds)
    for job_id, delay in retries.items():
        deadline = datetime.now(timezone.utc) + timedelta(seconds=delay)
        cache.jobs.schedule_earlier(job_id, deadline.isoformat())

    return "; ".join(parts)


# ---------------------------------------------------------------------------
# Background scheduler thread
# ---------------------------------------------------------------------------

class SchedulerThread(threading.Thread):
    """Background thread that runs scheduled jobs."""

    def __init__(
        self,
        cache: CacheManager,
        storage_getter: Callable[[], Path],
        config_getter: Callable[[], dict[str, Any]],
        get_db: Callable[[], Any],
    ):
        super().__init__(daemon=True, name="marketplace-scheduler")
        self._cache = cache
        self._storage_getter = storage_getter
        self._config_getter = config_getter
        self._get_db = get_db
        self._stop_event = threading.Event()

    def stop(self):
        self._stop_event.set()

    def run(self):
        recovered = self._cache.jobs.recover_running_runs(_now_iso())
        if recovered:
            print(f"[scheduler] recovered {recovered} interrupted job run(s)")

        # Run startup check immediately
        try:
            run_job_now(
                self._cache,
                self._storage_getter(),
                self._config_getter,
                self._get_db,
                "startup_index_check",
            )
        except Exception as exc:
            print(f"[scheduler] startup check failed: {exc}")

        if not self._stop_event.is_set():
            try:
                from services.docs_site import get_docs_index
                get_docs_index(self._cache, refresh_if_missing=True)
            except Exception as exc:
                print(f"[scheduler] docs index warm failed: {exc}")

        while not self._stop_event.is_set():
            try:
                self._tick()
            except Exception as exc:
                print(f"[scheduler] tick error: {exc}")

            if self._stop_event.wait(30):
                return

    def _tick(self):
        now = datetime.now(timezone.utc)
        jobs = self._cache.jobs.list_enabled()

        for job in jobs:
            next_run = job.get("next_run_at")
            if next_run:
                try:
                    next_dt = datetime.fromisoformat(next_run)
                    if next_dt.tzinfo is None:
                        from datetime import timezone as tz
                        next_dt = next_dt.replace(tzinfo=tz.utc)
                    if now < next_dt:
                        continue
                except (ValueError, TypeError):
                    pass

            # Skip startup check after first run
            if job["id"] == "startup_index_check":
                if self._cache.jobs.has_successful_run("startup_index_check"):
                    continue

            try:
                run_job_now(
                    self._cache,
                    self._storage_getter(),
                    self._config_getter,
                    self._get_db,
                    job["id"],
                    scheduled=True,
                )
            except Exception as exc:
                print(f"[scheduler] job {job['id']} failed: {exc}")
