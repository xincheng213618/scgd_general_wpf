"""
Artifact index service for ColorVision Marketplace.

Maintains persistent release_index, update_index, and tool_index tables
in SQLite so that API requests read from the database instead of scanning
the file system on every call.

Follows the same pattern as plugin_index.py.
"""

from __future__ import annotations

import hashlib
import os
import sqlite3
import stat
import threading
import time
from contextlib import closing, nullcontext
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, ContextManager

from db_cache import CacheManager, now_iso
from services.cvws_catalog import CVWSCatalog, has_cvws_catalog, scan_cvws_catalog, store_cvws_catalog


_REFRESH_LOCKS = {
    "releases": threading.Lock(),
    "updates": threading.Lock(),
    "tools": threading.Lock(),
}


def _now_iso() -> str:
    return datetime.now(timezone.utc).isoformat()


def _dir_signature_hash(entries: list[tuple[str, int, int]]) -> str:
    """Compute a lightweight hash from (name, size, mtime_ns) tuples."""
    if not entries:
        return "empty"
    raw = "|".join(f"{n}:{s}:{m}" for n, s, m in sorted(entries))
    return hashlib.md5(raw.encode("utf-8")).hexdigest()[:16]


def _version_sort_tuple(version: str) -> tuple[int, ...]:
    try:
        return tuple(int(part) for part in str(version).split("."))
    except (TypeError, ValueError):
        return ()


def _update_sort_key(item: dict[str, Any]) -> tuple[tuple[int, ...], str]:
    return (_version_sort_tuple(str(item.get("version", ""))), str(item.get("modified", "")))


def _active_index_count(cache: CacheManager, table: str) -> int:
    db = cache.get_db()
    try:
        row = db.execute(f"SELECT COUNT(*) AS cnt FROM {table} WHERE is_deleted = 0").fetchone()
        return int(row["cnt"] if row else 0)
    except Exception:
        return 0
    finally:
        db.close()


def _refresh_failure_result(
    cache: CacheManager,
    *,
    scope: str,
    table: str,
    started: float,
    errors: list[str],
) -> dict[str, Any]:
    elapsed_ms = int((time.monotonic() - started) * 1000)
    cache.index_states.update(
        scope,
        status="error",
        finished_at=_now_iso(),
        item_count=_active_index_count(cache, table),
        duration_ms=elapsed_ms,
        error="; ".join(errors[-3:]),
    )
    return {"indexed_count": 0, "duration_ms": elapsed_ms, "errors": errors}


# ---------------------------------------------------------------------------
# Release index
# ---------------------------------------------------------------------------

def _scan_release_artifacts(storage: Path) -> list[dict[str, Any]]:
    from services.release_catalog import scan_release_catalog

    return scan_release_catalog(storage)


def _release_signature(storage: Path) -> str:
    """Lightweight signature for release artifacts.

    Uses a two-level directory walk instead of rglob to avoid deep recursion.
    History layout: History/{major.minor}/{major.minor.patch}/file
    Directory mtimes are intentionally excluded because Windows may publish
    them after the child write, causing an unrelated later scan to look changed.
    """
    from app_releases import is_app_release_history_bucket

    entries: list[tuple[str, int, int]] = [("release-index-contract-v3", 0, 0)]
    if storage.is_dir():
        for entry in storage.iterdir():
            if entry.is_file():
                try:
                    st = entry.stat()
                    entries.append((entry.name, st.st_size, st.st_mtime_ns))
                except OSError:
                    pass
    history_dir = storage / "History"
    if history_dir.is_dir():
        try:
            with os.scandir(history_dir) as major_entries:
                for major_entry in major_entries:
                    if (
                        not major_entry.is_dir(follow_symlinks=False)
                        or not is_app_release_history_bucket(major_entry.name)
                    ):
                        continue
                    try:
                        with os.scandir(major_entry.path) as branch_entries:
                            for branch_entry in branch_entries:
                                if not branch_entry.is_dir(follow_symlinks=False):
                                    continue
                                with os.scandir(branch_entry.path) as children:
                                    for child in children:
                                        child_stat = child.stat(follow_symlinks=False)
                                        child_kind = "d" if child.is_dir(follow_symlinks=False) else "f"
                                        entries.append((
                                            f"History/{major_entry.name}/{branch_entry.name}/{child.name}:{child_kind}",
                                            child_stat.st_size,
                                            child_stat.st_mtime_ns,
                                        ))
                    except OSError:
                        continue
        except OSError:
            pass
    return _dir_signature_hash(entries)


def refresh_release_index(cache: CacheManager, storage: Path, *, wait_for_running: bool = False) -> dict[str, Any]:
    """Refresh the release index once per process without blocking duplicate runs."""
    lock = _REFRESH_LOCKS["releases"]
    acquired = lock.acquire(timeout=5) if wait_for_running else lock.acquire(blocking=False)
    if not acquired:
        return {
            "indexed_count": 0,
            "duration_ms": 0,
            "errors": [],
            "skipped": True,
            "skip_reason": "refresh already running",
        }
    try:
        return _refresh_release_index_unlocked(cache, storage)
    finally:
        lock.release()


def _refresh_release_index_unlocked(
    cache: CacheManager, storage: Path, *, exclude_relative_path: str | None = None,
) -> dict[str, Any]:
    """Commit a complete release import from one pre-scan signature."""
    from services.release_catalog import CATALOG_SIGNATURE_PREFIX, replace_release_catalog

    started = time.monotonic()
    now = _now_iso()
    cache.index_states.update("releases", status="refreshing", started_at=now)

    errors: list[str] = []
    try:
        if not storage.is_dir():
            raise OSError(f"Storage root unavailable: {storage}")
        # Persist the pre-scan signature with the rows produced by this scan.
        # If files change during scanning, the next periodic check necessarily
        # sees a mismatch instead of accepting an old snapshot under a new sig.
        sig = _release_signature(storage)
        artifacts = _scan_release_artifacts(storage)
        if exclude_relative_path is not None:
            artifacts = [item for item in artifacts if item["relative_path"] != exclude_relative_path]
        replace_release_catalog(cache, storage, artifacts, now)
    except Exception as exc:
        errors.append(str(exc))
        return _refresh_failure_result(
            cache, scope="releases", table="release_index", started=started, errors=errors,
        )

    elapsed_ms = int((time.monotonic() - started) * 1000)
    finished_at = _now_iso()

    cache.index_states.update(
        "releases",
        status="ready",
        signature=CATALOG_SIGNATURE_PREFIX + sig,
        finished_at=finished_at,
        item_count=len(artifacts),
        duration_ms=elapsed_ms,
        error="; ".join(errors[-3:]) if errors else "",
    )

    cache.invalidate_cache_prefix("app_releases:")
    cache.invalidate_cache_prefix("home_release_snapshot:")
    cache.invalidate_cache_prefix("release_timeline:")

    post_scan_signature = _release_signature(storage)
    return {
        "indexed_count": len(artifacts),
        "duration_ms": elapsed_ms,
        "errors": errors,
        "changed_during_refresh": post_scan_signature != sig,
    }


def get_releases_from_index(cache: CacheManager) -> list[dict[str, Any]] | None:
    """Read releases from release_index. Returns None if empty."""
    db = cache.get_db()
    try:
        rows = db.execute(
            "SELECT * FROM release_index WHERE is_deleted = 0 ORDER BY version DESC, modified DESC"
        ).fetchall()
        if not rows:
            return None
        return [dict(r) for r in rows]
    except Exception:
        return None
    finally:
        db.close()


_RELEASE_SELECT_COLUMNS = """
    relative_path, version, filename, size, kind, kind_label, era, era_label,
    source, major_minor, branch, modified, modified_display, display_title
"""
_RELEASE_ORDER_SQL = (
    "release_version_key(version) DESC, modified DESC, relative_path DESC"
)


def _release_version_sql_key(value: Any) -> str:
    parts = str(value or "").split(".")
    if not parts or any(not part.isdigit() for part in parts):
        return ""
    return ".".join(f"{int(part):012d}" for part in parts)


def _prepare_release_read_db(db) -> None:
    db.create_function("release_version_key", 1, _release_version_sql_key)


def _release_snapshot_available(cache: CacheManager, db: sqlite3.Connection, storage: Path | None) -> bool:
    from services.release_catalog import CATALOG_SIGNATURE_PREFIX, release_catalog_state

    state = cache.index_states.get("releases", connection=db)
    signature = str(state["signature"] or "") if state else ""
    return bool(signature and (
        storage is None or not signature.startswith(CATALOG_SIGNATURE_PREFIX) or release_catalog_state(db, storage) is not None
    ))


def _release_row_payload(row: Any) -> dict[str, Any]:
    from app_releases import enrich_release_artifact

    item = enrich_release_artifact(dict(row))
    if not item.get("modified_date"):
        item["modified_date"] = str(item.get("modified_display", ""))[:10]
    return item


def _select_release_rows(
    db,
    where_sql: str,
    params: list[Any] | tuple[Any, ...],
    *,
    limit: int,
    offset: int = 0,
    prefer_current: bool = False,
) -> list[dict[str, Any]]:
    current_order = "CASE WHEN source = 'current' THEN 1 ELSE 0 END DESC, " if prefer_current else ""
    rows = db.execute(
        f"""SELECT {_RELEASE_SELECT_COLUMNS}
            FROM release_index
            WHERE is_deleted = 0 AND ({where_sql})
            ORDER BY {current_order}{_RELEASE_ORDER_SQL}
            LIMIT ? OFFSET ?""",
        (*params, max(0, int(limit)), max(0, int(offset))),
    ).fetchall()
    return [_release_row_payload(row) for row in rows]


def _release_counts(db) -> dict[str, int]:
    row = db.execute(
        """SELECT
            SUM(CASE WHEN source = 'current' AND UPPER(COALESCE(kind, '')) != 'APK' THEN 1 ELSE 0 END) AS current_count,
            SUM(CASE WHEN source = 'archive' AND UPPER(COALESCE(kind, '')) != 'APK' THEN 1 ELSE 0 END) AS archive_count,
            SUM(CASE WHEN source = 'current' AND UPPER(COALESCE(kind, '')) = 'APK' THEN 1 ELSE 0 END) AS current_android_count,
            SUM(CASE WHEN source = 'archive' AND UPPER(COALESCE(kind, '')) = 'APK' THEN 1 ELSE 0 END) AS archive_android_count,
            COUNT(DISTINCT CASE
                WHEN source = 'archive' AND UPPER(COALESCE(kind, '')) != 'APK'
                THEN COALESCE(major_minor, '') || CHAR(31) || COALESCE(branch, '')
            END) AS archive_timeline_count,
            COUNT(DISTINCT CASE
                WHEN UPPER(COALESCE(kind, '')) != 'APK' AND COALESCE(branch, '') != ''
                THEN branch
            END) AS release_branch_count
        FROM release_index
        WHERE is_deleted = 0"""
    ).fetchone()
    values = {key: int(row[key] or 0) for key in row.keys()}
    values["android_count"] = (
        values["current_android_count"] + values["archive_android_count"]
    )
    values["archive_more_count"] = max(values["archive_count"] - 120, 0)
    return values


def _latest_release(db, *, android: bool) -> dict[str, Any] | None:
    operator = "=" if android else "!="
    items = _select_release_rows(
        db,
        f"UPPER(COALESCE(kind, '')) {operator} 'APK'",
        (),
        limit=1,
        prefer_current=True,
    )
    return items[0] if items else None


def _published_desktop_release(db, version: str | None, default: dict[str, Any] | None) -> dict[str, Any] | None:
    if version is None:
        return default
    if not version:
        return None
    if default and default["version"] == version and default.get("kind") == "EXE":
        return default
    candidates = _select_release_rows(db, "version = ? AND UPPER(kind) = 'EXE'", (version,), limit=1, prefer_current=True)
    if not candidates:
        candidates = _select_release_rows(db, "version = ? AND UPPER(kind) != 'APK'", (version,), limit=1, prefer_current=True)
    return candidates[0] if candidates else None


def get_home_downloads_from_index(
    cache: CacheManager, storage: Path,
) -> dict[str, dict[str, Any] | None] | None:
    """Read the three homepage choices from one committed database snapshot."""
    from services.app_publication import read_published_app_version
    from services.setup_download import get_indexed_download_assistant

    try:
        with closing(cache.get_read_db()) as db:
            db.execute("BEGIN")
            if not _release_snapshot_available(cache, db, storage):
                return None
            _prepare_release_read_db(db)
            version = read_published_app_version(db, storage)
            legacy_latest = _latest_release(db, android=False) if version is None else None
            return {
                "latest_release": _published_desktop_release(db, version, legacy_latest),
                "latest_android_release": _latest_release(db, android=True),
                "download_assistant": get_indexed_download_assistant(db, storage),
            }
    except Exception as exc:
        print(f"[release_index] latest downloads read failed: {exc}")
        return None


def get_full_releases_from_index(
    cache: CacheManager, storage: Path, *, select_published_desktop: bool = True,
) -> tuple[dict[str, Any], dict | None] | None:
    """Read the full legacy release payload without a filesystem fallback."""
    from app_releases import build_app_release_context
    from services.app_publication import read_published_app_version
    from services.setup_download import get_indexed_download_assistant

    try:
        with closing(cache.get_read_db()) as db:
            db.execute("BEGIN")
            if not _release_snapshot_available(cache, db, storage):
                return None
            records = db.execute(f"SELECT {_RELEASE_SELECT_COLUMNS} FROM release_index WHERE is_deleted = 0").fetchall()
            app_info = build_app_release_context([_release_row_payload(row) for row in records])
            version = read_published_app_version(db, storage)
            app_info["latest_version"] = version or ""
            if select_published_desktop:
                _prepare_release_read_db(db)
                app_info["latest_release"] = _published_desktop_release(db, version, app_info["latest_release"])
            return app_info, get_indexed_download_assistant(db, storage)
    except Exception as exc:
        print(f"[release_index] full releases read failed: {exc}")
        return None


def get_compact_home_releases_from_index(
    cache: CacheManager,
    *,
    storage: Path | None = None,
) -> dict[str, Any] | None:
    """Return the bounded release read-model consumed by the compact home API."""
    from services.app_publication import read_published_app_version

    try:
        with closing(cache.get_read_db()) as db:
            db.execute("BEGIN")
            if not _release_snapshot_available(cache, db, storage):
                return None
            _prepare_release_read_db(db)
            counts = _release_counts(db)
            current_releases = _select_release_rows(
                db,
                "source = 'current' AND UPPER(COALESCE(kind, '')) != 'APK'",
                (),
                limit=6,
            )
            archive_recent = _select_release_rows(
                db,
                "source = 'archive' AND UPPER(COALESCE(kind, '')) != 'APK'",
                (),
                limit=4,
            )
            payload = {
                "latest_release": current_releases[0] if current_releases else _latest_release(db, android=False),
                "latest_android_release": _latest_release(db, android=True),
                "current_releases": current_releases,
                "archive_recent": archive_recent,
                "current_preview": current_releases,
                **counts,
            }
            if storage is not None:
                payload["latest_version"] = read_published_app_version(db, storage) or ""
            return payload
    except Exception as exc:
        print(f"[release_index] compact home read failed: {exc}")
        return None


def _release_archive_where(
    *,
    major_minor: str,
    branch: str,
    kind: str,
    era: str,
) -> tuple[str, list[Any]]:
    clauses = ["source = 'archive'", "UPPER(COALESCE(kind, '')) != 'APK'"]
    params: list[Any] = []
    if major_minor:
        clauses.append("major_minor = ?")
        params.append(major_minor)
    if branch:
        clauses.append("branch = ?")
        params.append(branch)
    if kind:
        clauses.append("UPPER(COALESCE(kind, '')) = ?")
        params.append(kind)
    if era:
        clauses.append("LOWER(COALESCE(era, '')) = ?")
        params.append(era)
    return " AND ".join(clauses), params


def _selected_option(value: str, selected: str, label: str | None = None) -> dict[str, Any]:
    return {"value": value, "label": label or value, "selected": value == selected}


def _release_filter_options_from_index(
    db,
    *,
    major_minor: str,
    branch: str,
    kind: str,
    era: str,
) -> dict[str, list[dict[str, Any]]]:
    base = (
        "is_deleted = 0 AND source = 'archive' "
        "AND UPPER(COALESCE(kind, '')) != 'APK'"
    )

    def distinct(column: str) -> list[str]:
        rows = db.execute(
            f"""SELECT DISTINCT {column} AS value FROM release_index
                WHERE {base} AND COALESCE({column}, '') != '' ORDER BY value"""
        ).fetchall()
        return [str(row["value"]) for row in rows]

    major_values = distinct("major_minor")
    branch_values = distinct("branch")
    kind_values = [value.upper() for value in distinct("kind")]
    era_values = distinct("era")
    era_labels = {
        "archive": "压缩归档时代",
        "installer": "安装包时代",
        "other": "其他记录",
    }
    return {
        "archive_major_minor_options": [_selected_option("", major_minor, "所有主线")]
        + [_selected_option(value, major_minor) for value in major_values],
        "archive_branch_options": [_selected_option("", branch, "所有阶段")]
        + [_selected_option(value, branch) for value in branch_values],
        "archive_kind_options": [_selected_option("", kind, "所有类型")]
        + [_selected_option(value, kind) for value in kind_values],
        "archive_era_options": [_selected_option("", era, "所有时代")]
        + [_selected_option(value, era, era_labels.get(value, value)) for value in era_values],
    }


def _group_key_where(keys: list[tuple[str, str]]) -> tuple[str, list[Any]]:
    clauses: list[str] = []
    params: list[Any] = []
    for major_minor, branch in keys:
        clauses.append("(COALESCE(major_minor, '') = ? AND COALESCE(branch, '') = ?)")
        params.extend((major_minor, branch))
    return " OR ".join(clauses) or "0", params


def _release_group_aggregates(
    db,
    keys: list[tuple[str, str]],
    *,
    filtered_where: str,
    filtered_params: list[Any],
) -> tuple[dict[tuple[str, str], dict[str, Any]], dict[tuple[str, str], dict[str, Any]]]:
    key_where, key_params = _group_key_where(keys)
    full_rows = db.execute(
        f"""SELECT major_minor, branch, COUNT(*) AS group_count,
                MAX(modified) AS latest_modified, MAX(modified_display) AS latest_modified_display,
                MIN(modified) AS earliest_modified, MIN(modified_display) AS earliest_modified_display,
                SUM(CASE WHEN UPPER(COALESCE(kind, '')) IN ('ZIP', 'RAR') THEN 1 ELSE 0 END) AS archive_formats,
                SUM(CASE WHEN UPPER(COALESCE(kind, '')) = 'EXE' THEN 1 ELSE 0 END) AS installers,
                GROUP_CONCAT(DISTINCT UPPER(COALESCE(kind, ''))) AS kind_keys
            FROM release_index
            WHERE is_deleted = 0 AND source = 'archive'
              AND UPPER(COALESCE(kind, '')) != 'APK' AND ({key_where})
            GROUP BY major_minor, branch""",
        key_params,
    ).fetchall()
    visible_rows = db.execute(
        f"""SELECT major_minor, branch, COUNT(*) AS visible_count,
                GROUP_CONCAT(DISTINCT COALESCE(kind_label, kind, '')) AS kind_labels,
                GROUP_CONCAT(DISTINCT COALESCE(era_label, era, '')) AS era_labels
            FROM release_index
            WHERE is_deleted = 0 AND ({filtered_where}) AND ({key_where})
            GROUP BY major_minor, branch""",
        (*filtered_params, *key_params),
    ).fetchall()

    def keyed(rows) -> dict[tuple[str, str], dict[str, Any]]:
        return {
            (str(row["major_minor"] or ""), str(row["branch"] or "")): dict(row)
            for row in rows
        }

    return keyed(full_rows), keyed(visible_rows)


def _time_range_display(earliest: str, latest: str) -> str:
    if not earliest:
        return latest
    if not latest or earliest == latest:
        return earliest
    return f"{earliest} → {latest}"


def get_compact_releases_from_index(
    cache: CacheManager,
    *,
    storage: Path | None = None,
    major_minor: str = "",
    branch: str = "",
    kind: str = "",
    era: str = "",
    page: int = 1,
    page_size: int = 100,
    android_page: int = 1,
    android_page_size: int = 100,
) -> dict[str, Any] | None:
    """Return an independently paged compact releases read-model from SQLite."""
    major_minor = major_minor.strip()
    branch = branch.strip()
    kind = kind.strip().upper()
    era = era.strip().lower()
    page = max(1, int(page))
    page_size = max(1, int(page_size))
    android_page = max(1, int(android_page))
    android_page_size = max(1, int(android_page_size))
    has_filters = any((major_minor, branch, kind, era))

    from services.app_publication import read_published_app_version
    from services.setup_download import get_indexed_download_assistant

    db = None
    try:
        db = cache.get_read_db()
        db.execute("BEGIN")
        _prepare_release_read_db(db)
        if not _release_snapshot_available(cache, db, storage):
            return None

        counts = _release_counts(db)
        filtered_where, filtered_params = _release_archive_where(
            major_minor=major_minor,
            branch=branch,
            kind=kind,
            era=era,
        )
        if has_filters:
            visible_row = db.execute(
                f"""SELECT COUNT(*) AS item_count,
                        COUNT(DISTINCT COALESCE(major_minor, '') || CHAR(31) || COALESCE(branch, '')) AS group_count
                    FROM release_index WHERE is_deleted = 0 AND ({filtered_where})""",
                filtered_params,
            ).fetchone()
            visible_item_count = int(visible_row["item_count"] or 0)
            visible_group_count = int(visible_row["group_count"] or 0)
        else:
            visible_item_count = counts["archive_count"]
            visible_group_count = counts["archive_timeline_count"]
        total_pages = (
            (visible_item_count + page_size - 1) // page_size if visible_item_count else 0
        )
        effective_page = min(page, max(total_pages, 1))
        page_items = _select_release_rows(
            db,
            filtered_where,
            filtered_params,
            limit=page_size,
            offset=(effective_page - 1) * page_size,
        )

        grouped_page_items: dict[tuple[str, str], list[dict[str, Any]]] = {}
        for item in page_items:
            key = (str(item.get("major_minor", "")), str(item.get("branch", "")))
            grouped_page_items.setdefault(key, []).append(item)
        keys = list(grouped_page_items)
        full_aggregates, visible_aggregates = _release_group_aggregates(
            db,
            keys,
            filtered_where=filtered_where,
            filtered_params=filtered_params,
        ) if keys else ({}, {})

        visible_groups: list[dict[str, Any]] = []
        for index, key in enumerate(keys):
            items = grouped_page_items[key]
            full = full_aggregates.get(key, {})
            visible = visible_aggregates.get(key, {})
            kind_labels = sorted(filter(None, str(visible.get("kind_labels") or "").split(",")))
            era_labels = sorted(filter(None, str(visible.get("era_labels") or "").split(",")))
            kind_keys = sorted(filter(None, str(full.get("kind_keys") or "").split(",")))
            earliest_display = str(full.get("earliest_modified_display") or "")
            latest_display = str(full.get("latest_modified_display") or "")
            visible_groups.append({
                "major_minor": key[0],
                "branch": key[1],
                "count": int(full.get("group_count") or 0),
                "latest_modified": str(full.get("latest_modified") or ""),
                "latest_modified_display": latest_display,
                "earliest_modified": str(full.get("earliest_modified") or ""),
                "earliest_modified_display": earliest_display,
                "time_range_display": _time_range_display(earliest_display, latest_display),
                "kind_summary": " · ".join(kind_labels),
                "kind_keys": kind_keys,
                "contains_archive_only_formats": bool(full.get("archive_formats")),
                "contains_installer_artifacts": bool(full.get("installers")),
                "latest_relative_path": str(items[0].get("relative_path", "")),
                "visible_items": items,
                "visible_count": int(visible.get("visible_count") or 0),
                "page_item_count": len(items),
                "visible_kind_summary": " · ".join(kind_labels),
                "visible_era_summary": " · ".join(era_labels),
                "is_expanded": has_filters or index == 0,
            })

        android_total_item_count = counts["archive_android_count"]
        android_total_pages = (
            (android_total_item_count + android_page_size - 1) // android_page_size
            if android_total_item_count else 0
        )
        effective_android_page = min(android_page, max(android_total_pages, 1))
        archived_android_releases = _select_release_rows(
            db,
            "source = 'archive' AND UPPER(COALESCE(kind, '')) = 'APK'",
            (),
            limit=android_page_size,
            offset=(effective_android_page - 1) * android_page_size,
        )
        current_releases = _select_release_rows(
            db,
            "source = 'current' AND UPPER(COALESCE(kind, '')) != 'APK'",
            (),
            limit=100,
        )
        current_android_releases = _select_release_rows(
            db,
            "source = 'current' AND UPPER(COALESCE(kind, '')) = 'APK'",
            (),
            limit=100,
        )

        version = read_published_app_version(db, storage) if storage is not None else None
        return {
            "app_info": {
                "latest_version": version or "",
                "latest_release": _published_desktop_release(
                    db, version, dict(current_releases[0]) if current_releases else _latest_release(db, android=False),
                ),
                "latest_android_release": (
                    dict(current_android_releases[0])
                    if current_android_releases else _latest_release(db, android=True)
                ),
                "current_releases": current_releases,
                "current_android_releases": current_android_releases,
                "archived_android_releases": archived_android_releases,
                **counts,
            },
            "archive_visible_groups": visible_groups,
            "archive_visible_group_count": visible_group_count,
            "archive_visible_item_count": visible_item_count,
            "archive_page": effective_page,
            "archive_page_size": page_size,
            "archive_total_pages": total_pages,
            "archive_has_previous": effective_page > 1,
            "archive_has_next": effective_page < total_pages,
            "archive_page_item_count": len(page_items),
            "archive_page_group_count": len(visible_groups),
            "android_page": effective_android_page,
            "android_page_size": android_page_size,
            "android_total_pages": android_total_pages,
            "android_has_previous": effective_android_page > 1,
            "android_has_next": effective_android_page < android_total_pages,
            "android_page_item_count": len(archived_android_releases),
            "android_total_item_count": android_total_item_count,
            "download_assistant": get_indexed_download_assistant(db, storage) if storage is not None else None,
            "release_filters": {
                "major_minor": major_minor,
                "branch": branch,
                "kind": kind,
                "era": era,
                "has_filters": has_filters,
                "reset_href": "/releases",
            },
            **_release_filter_options_from_index(
                db,
                major_minor=major_minor,
                branch=branch,
                kind=kind,
                era=era,
            ),
        }
    except Exception as exc:
        print(f"[release_index] compact releases read failed: {exc}")
        return None
    finally:
        if db is not None:
            db.close()


# ---------------------------------------------------------------------------
# Update index
# ---------------------------------------------------------------------------

def _scan_update_packages(storage: Path) -> tuple[list[dict[str, Any]], list[dict[str, Any]]]:
    from services.update_catalog import scan_update_catalog

    return scan_update_catalog(storage)


def _update_signature(storage: Path) -> str:
    update_dir = storage / "Update"
    entries: list[tuple[str, int, int]] = []
    if update_dir.is_dir():
        for entry in update_dir.iterdir():
            if entry.is_file():
                try:
                    st = entry.stat()
                    entries.append((entry.name, st.st_size, st.st_mtime_ns))
                except OSError:
                    pass
    return _dir_signature_hash(entries)


def refresh_update_index(cache: CacheManager, storage: Path, *, wait_for_running: bool = False) -> dict[str, Any]:
    """Refresh the update index once per process without blocking duplicates."""
    lock = _REFRESH_LOCKS["updates"]
    acquired = lock.acquire(timeout=5) if wait_for_running else lock.acquire(blocking=False)
    if not acquired:
        return {
            "indexed_count": 0,
            "duration_ms": 0,
            "errors": [],
            "skipped": True,
            "skip_reason": "refresh already running",
        }
    try:
        return _refresh_update_index_unlocked(cache, storage)
    finally:
        lock.release()


def _refresh_update_index_unlocked(cache: CacheManager, storage: Path) -> dict[str, Any]:
    """Import canonical and other Update files as one catalog snapshot."""
    from services.update_catalog import CATALOG_SIGNATURE_PREFIX, replace_update_catalog
    from update_retention import repair_update_storage_layout

    started = time.monotonic()
    now = _now_iso()
    cache.index_states.update("updates", status="refreshing", started_at=now)

    errors: list[str] = []
    try:
        if not storage.is_dir():
            raise OSError(f"Storage root unavailable: {storage}")
        repair_update_storage_layout(storage)
        sig = _update_signature(storage)
        packages, other = _scan_update_packages(storage)
        replace_update_catalog(cache, storage, packages, other, now)
    except Exception as exc:
        errors.append(str(exc))
        return _refresh_failure_result(
            cache, scope="updates", table="update_index", started=started, errors=errors,
        )

    elapsed_ms = int((time.monotonic() - started) * 1000)
    finished_at = _now_iso()

    cache.index_states.update(
        "updates",
        status="ready",
        signature=CATALOG_SIGNATURE_PREFIX + sig,
        finished_at=finished_at,
        item_count=len(packages),
        duration_ms=elapsed_ms,
        error="; ".join(errors[-3:]) if errors else "",
    )

    post_scan_signature = _update_signature(storage)
    return {
        "indexed_count": len(packages),
        "duration_ms": elapsed_ms,
        "errors": errors,
        "changed_during_refresh": post_scan_signature != sig,
    }


def get_updates_from_index(cache: CacheManager) -> list[dict[str, Any]] | None:
    """Read updates from update_index. Returns None if empty."""
    db = cache.get_db()
    try:
        rows = db.execute(
            "SELECT * FROM update_index WHERE is_deleted = 0"
        ).fetchall()
        if not rows:
            return None
        items = [dict(r) for r in rows]
        items.sort(key=_update_sort_key, reverse=True)
        return items
    except Exception:
        return None
    finally:
        db.close()


# ---------------------------------------------------------------------------
# Tool index
# ---------------------------------------------------------------------------

_TOOL_PRESENT_SIGNATURE_PREFIX = "tools-v2:present:"
_TOOL_MISSING_SIGNATURE = "tools-v2:missing"


def _tool_directory(storage: Path) -> Path | None:
    if not stat.S_ISDIR(storage.stat().st_mode):
        raise NotADirectoryError(storage)
    tool_dir = storage / "Tool"
    try:
        metadata = tool_dir.lstat()
    except FileNotFoundError:
        # An unreachable storage root must not replace a committed snapshot.
        if not stat.S_ISDIR(storage.stat().st_mode):
            raise NotADirectoryError(storage)
        return None
    if stat.S_ISLNK(metadata.st_mode):
        metadata = tool_dir.stat()
    if not stat.S_ISDIR(metadata.st_mode):
        raise NotADirectoryError(tool_dir)
    return tool_dir


_ToolInventory = list[tuple[str, os.stat_result]] | None


def _read_tool_inventory(storage: Path) -> _ToolInventory:
    tool_dir = _tool_directory(storage)
    if tool_dir is None:
        return None
    with os.scandir(tool_dir) as entries:
        # Windows directory enumeration can return a stale child directory mtime.
        return [(entry.name, Path(entry.path).stat()) for entry in entries if not entry.name.startswith(".")]


def _scan_tool_entries(
    storage: Path, inventory: _ToolInventory, cvws_catalog: CVWSCatalog | None = None,
) -> tuple[list[dict[str, Any]], bool]:
    if inventory is None:
        return [], False

    items: list[dict[str, Any]] = []
    for name, metadata in inventory:
        is_dir = stat.S_ISDIR(metadata.st_mode)
        modified = datetime.fromtimestamp(metadata.st_mtime, tz=timezone.utc)
        file_count = 0
        if is_dir and cvws_catalog is not None and os.path.normcase(name) == os.path.normcase("CVWindowsService"):
            file_count = cvws_catalog.direct_file_count
        elif is_dir:
            with os.scandir(storage / "Tool" / name) as children:
                file_count = sum(1 for child in children if stat.S_ISREG(Path(child.path).stat().st_mode))
        items.append({
            "name": name,
            "relative_path": f"Tool/{name}",
            "filename": name,
            "modified": modified.isoformat(),
            "modified_display": modified.strftime("%Y-%m-%d %H:%M"),
            "is_dir": is_dir,
            "size": 0 if is_dir else metadata.st_size,
            "file_count": file_count,
        })

    return items, True


def _tool_inventory_signature(inventory: _ToolInventory) -> str:
    if inventory is None:
        return _TOOL_MISSING_SIGNATURE
    entries = [
        (name, metadata.st_size if stat.S_ISREG(metadata.st_mode) else 0, metadata.st_mtime_ns)
        for name, metadata in inventory
    ]
    return _TOOL_PRESENT_SIGNATURE_PREFIX + _dir_signature_hash(entries)


def _tool_signature(storage: Path) -> str:
    return _tool_inventory_signature(_read_tool_inventory(storage))


def refresh_tool_index(
    cache: CacheManager,
    storage: Path,
    *,
    wait_for_running: bool = False,
    only_if_changed: bool = False,
) -> dict[str, Any]:
    """Refresh the tool index once per process, optionally skipping an unchanged snapshot."""
    lock = _REFRESH_LOCKS["tools"]
    acquired = lock.acquire(timeout=5) if wait_for_running else lock.acquire(blocking=False)
    if not acquired:
        return {
            "indexed_count": 0,
            "duration_ms": 0,
            "errors": [],
            "skipped": True,
            "skip_reason": "refresh already running",
        }
    try:
        return _refresh_tool_index_unlocked(cache, storage, only_if_changed=only_if_changed, verify_cvws=True)
    finally:
        lock.release()


class ToolCatalogUnavailable(OSError):
    pass


def require_tool_catalog_refresh(
    cache: CacheManager, storage: Path, publication: ContextManager[Any] | None = None,
    *, register_cvws: bool = False,
) -> tuple[Any, CVWSCatalog | None]:
    """Commit a tool index refresh, optionally holding its lock across a file publication."""
    lock = _REFRESH_LOCKS["tools"]
    if not lock.acquire(timeout=5):
        raise ToolCatalogUnavailable("Tool catalog refresh already running")
    try:
        with publication if publication is not None else nullcontext() as published:
            try:
                catalog = scan_cvws_catalog(storage) if register_cvws else None
                result = _refresh_tool_index_unlocked(cache, storage, only_if_changed=False, cvws_catalog=catalog)
            except (OSError, ValueError, sqlite3.Error) as exc:
                raise ToolCatalogUnavailable("Unable to refresh the tool catalog") from exc
            if result["errors"]:
                raise ToolCatalogUnavailable("; ".join(result["errors"]))
            return published, catalog
    finally:
        lock.release()


def _refresh_tool_index_unlocked(
    cache: CacheManager, storage: Path, *, only_if_changed: bool,
    verify_cvws: bool = False, cvws_catalog: CVWSCatalog | None = None,
) -> dict[str, Any]:
    """Refresh tool_index using the same observations for its rows and fingerprint."""
    started = time.monotonic()
    now = _now_iso()

    errors: list[str] = []
    try:
        inventory = _read_tool_inventory(storage)
        sig = _tool_inventory_signature(inventory)
        if verify_cvws:
            cvws_catalog = scan_cvws_catalog(storage)
        if only_if_changed:
            state = get_index_state(cache, "tools")
            if (
                state and state["status"] == "ready" and state["signature"] == sig
                and has_tool_index_snapshot(cache, storage)
            ):
                if cvws_catalog is not None:
                    with closing(cache.get_db()) as db, db:
                        store_cvws_catalog(db, storage, cvws_catalog)
                return {
                    "indexed_count": state["item_count"],
                    "duration_ms": int((time.monotonic() - started) * 1000),
                    "errors": [],
                    "unchanged": True,
                }
        cache.index_states.update("tools", status="refreshing", started_at=now)
        items, directory_exists = _scan_tool_entries(storage, inventory, cvws_catalog)
    except Exception as exc:
        errors.append(str(exc))
        return _refresh_failure_result(
            cache, scope="tools", table="tool_index", started=started, errors=errors,
        )

    db = cache.get_db()
    try:
        db.execute("UPDATE tool_index SET is_deleted = 1, indexed_at = ?", (now,))

        for item in items:
            db.execute(
                """INSERT INTO tool_index
                   (relative_path, name, filename, size, modified, modified_display,
                    is_dir, file_count, file_signature, indexed_at, is_deleted)
                   VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, 0)
                   ON CONFLICT(relative_path) DO UPDATE SET
                       name = excluded.name,
                       filename = excluded.filename,
                       size = excluded.size,
                       modified = excluded.modified,
                       modified_display = excluded.modified_display,
                       is_dir = excluded.is_dir,
                       file_count = excluded.file_count,
                       file_signature = excluded.file_signature,
                       indexed_at = excluded.indexed_at,
                       is_deleted = 0
                """,
                (
                    item["relative_path"],
                    item["name"],
                    item["filename"],
                    item["size"],
                    item["modified"],
                    item["modified_display"],
                    1 if item["is_dir"] else 0,
                    item["file_count"],
                    sig,
                    now,
                ),
            )

        db.execute("DELETE FROM tool_index WHERE is_deleted = 1")
        db.execute(
            """INSERT INTO tool_catalog_state (id, storage_key, directory_exists)
               VALUES (1, ?, ?) ON CONFLICT(id) DO UPDATE SET
                   storage_key = excluded.storage_key, directory_exists = excluded.directory_exists""",
            (_tool_storage_key(storage), directory_exists),
        )
        if cvws_catalog is not None:
            store_cvws_catalog(db, storage, cvws_catalog)
        db.commit()
    except Exception as exc:
        db.rollback()
        errors.append(str(exc))
    finally:
        db.close()

    if errors:
        return _refresh_failure_result(
            cache, scope="tools", table="tool_index", started=started, errors=errors,
        )

    elapsed_ms = int((time.monotonic() - started) * 1000)
    finished_at = _now_iso()

    try:
        cache.index_states.update(
            "tools",
            status="ready",
            signature=sig,
            finished_at=finished_at,
            item_count=len(items),
            duration_ms=elapsed_ms,
        )
    except (OSError, sqlite3.Error) as exc:
        # Rows and the snapshot marker are already committed.
        print(f"[tool_index] Unable to record refresh status: {exc}")

    cache.invalidate_cache_prefix("home_tool_preview:")

    try:
        changed_during_refresh = _tool_signature(storage) != sig
    except OSError:
        changed_during_refresh = True
    return {
        "indexed_count": len(items),
        "duration_ms": elapsed_ms,
        "errors": errors,
        "changed_during_refresh": changed_during_refresh,
    }


def _tool_storage_key(storage: Path) -> str:
    return os.path.normcase(os.path.abspath(storage))


def _read_tool_snapshot_state(db: sqlite3.Connection) -> sqlite3.Row | None:
    return db.execute("SELECT storage_key, directory_exists FROM tool_catalog_state WHERE id = 1").fetchone()


def _has_legacy_tool_snapshot(cache: CacheManager) -> bool:
    state = cache.index_states.get("tools")
    signature = str(state.get("signature") or "") if state else ""
    return bool(signature and signature != _TOOL_MISSING_SIGNATURE and not signature.startswith(_TOOL_PRESENT_SIGNATURE_PREFIX))


def has_tool_index_snapshot(cache: CacheManager, storage: Path) -> bool:
    try:
        with closing(cache.get_read_db()) as db:
            state = _read_tool_snapshot_state(db)
        return state["storage_key"] == _tool_storage_key(storage) if state is not None else _has_legacy_tool_snapshot(cache)
    except sqlite3.Error:
        return False


def _select_tool_rows(db: sqlite3.Connection, limit: int = -1) -> list[dict[str, Any]]:
    rows = db.execute("SELECT * FROM tool_index WHERE is_deleted = 0 ORDER BY is_dir DESC, name LIMIT ?", (limit,))
    return [{**dict(row), "is_dir": bool(row["is_dir"])} for row in rows]


def get_tool_index_snapshot(
    cache: CacheManager, storage: Path, *, limit: int = -1,
) -> tuple[list[dict[str, Any]], bool] | None:
    """Return committed Tool rows and directory presence, even while refreshing."""
    try:
        with closing(cache.get_read_db()) as db:
            db.execute("BEGIN")
            state = _read_tool_snapshot_state(db)
            if state is not None:
                if state["storage_key"] != _tool_storage_key(storage):
                    return None
                return _select_tool_rows(db, limit), bool(state["directory_exists"])
            if not _has_legacy_tool_snapshot(cache):
                return None
            items = _select_tool_rows(db, limit)
            # Former fingerprints did not distinguish empty and missing directories.
            return items, bool(items)
    except sqlite3.Error:
        return None


def get_tools_from_index(cache: CacheManager) -> list[dict[str, Any]] | None:
    """Read tools for legacy consumers that treat an empty result as absent."""
    try:
        with closing(cache.get_read_db()) as db:
            return _select_tool_rows(db) or None
    except sqlite3.Error:
        return None


# ---------------------------------------------------------------------------
# Combined refresh and status
# ---------------------------------------------------------------------------

def refresh_all_indexes(cache: CacheManager, storage: Path) -> dict[str, Any]:
    """Refresh all artifact indexes (releases, updates, tools)."""
    results = {}
    results["releases"] = refresh_release_index(cache, storage)
    results["updates"] = refresh_update_index(cache, storage)
    results["tools"] = refresh_tool_index(cache, storage)

    total_ms = sum(r["duration_ms"] for r in results.values())
    total_errors = sum(len(r["errors"]) for r in results.values())

    return {
        "results": results,
        "total_duration_ms": total_ms,
        "total_errors": total_errors,
    }


def get_all_index_states_summary(cache: CacheManager) -> dict[str, Any]:
    """Get a summary of all index states for dashboard display."""
    from services.docs_site import DOCS_INDEX_CACHE_KEY

    db = cache.get_db()
    try:
        states = cache.index_states.get_many(
            ("plugins", "releases", "updates", "tools", "docs")
        )
        public_states = {
            scope: {
                "scope": state.get("scope", scope),
                "status": state.get("status", "not_initialized"),
                "last_started_at": state.get("last_started_at"),
                "last_finished_at": state.get("last_finished_at"),
                "last_error": state.get("last_error", ""),
                "item_count": int(state.get("item_count") or 0),
                "duration_ms": int(state.get("duration_ms") or 0),
            }
            for scope, state in states.items()
        }

        # Item counts from actual tables
        counts = {}
        counts["plugins"] = db.execute("SELECT COUNT(*) AS cnt FROM plugin_index WHERE is_deleted = 0").fetchone()["cnt"]
        counts["packages"] = db.execute("SELECT COUNT(*) AS cnt FROM package_index WHERE is_deleted = 0").fetchone()["cnt"]
        counts["releases"] = db.execute("SELECT COUNT(*) AS cnt FROM release_index WHERE is_deleted = 0").fetchone()["cnt"]
        counts["updates"] = db.execute("SELECT COUNT(*) AS cnt FROM update_index WHERE is_deleted = 0").fetchone()["cnt"]
        counts["tools"] = db.execute("SELECT COUNT(*) AS cnt FROM tool_index WHERE is_deleted = 0").fetchone()["cnt"]
        docs_index = cache.get_cache_entry(DOCS_INDEX_CACHE_KEY)
        counts["docs"] = int(((docs_index or {}).get("value") or {}).get("summary", {}).get("total") or 0)

        return {"states": public_states, "counts": counts}
    except Exception as exc:
        return {"states": {}, "counts": {}, "error": str(exc)}
    finally:
        db.close()


# ---------------------------------------------------------------------------
# Index state helpers (shared with plugin_index)
# ---------------------------------------------------------------------------

def get_index_state(cache: CacheManager, scope: str) -> dict[str, Any] | None:
    """Get the index_state for a given scope."""
    return cache.index_states.get(scope)


# ---------------------------------------------------------------------------
# Startup check
# ---------------------------------------------------------------------------

def startup_check_all_indexes(cache: CacheManager, storage: Path) -> str:
    """Build only artifact indexes without a successful committed snapshot."""
    from services.update_catalog import has_update_catalog
    from services.release_catalog import has_release_catalog, recover_recorded_release_archives

    results = []
    for scope, refresh_fn in [
        ("releases", refresh_release_index),
        ("updates", refresh_update_index),
        ("tools", refresh_tool_index),
    ]:
        state = cache.index_states.get(scope)
        initialized = state and state["signature"]
        if scope == "releases":
            initialized = initialized and has_release_catalog(cache, storage)
            if initialized:
                recover_recorded_release_archives(cache, storage)
        elif scope == "updates":
            initialized = initialized and has_update_catalog(cache, storage)
        elif scope == "tools":
            initialized = has_tool_index_snapshot(cache, storage) and has_cvws_catalog(cache, storage)
        if not initialized:
            result = refresh_fn(cache, storage)
            results.append(f"{scope}: {result['indexed_count']} indexed")

    if not results:
        return "All artifact indexes already populated"
    return "; ".join(results)
