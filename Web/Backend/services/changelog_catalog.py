"""Read committed application changelog projections from SQLite."""

from __future__ import annotations

import json
import sqlite3
from contextlib import closing, contextmanager
from pathlib import Path
from typing import Any

from app_changelog import build_changelog_lookup
from app_releases import build_release_timeline
from db_cache import CacheManager
from services.app_publication import read_published_app_version
from services.changelog_publication import changelog_storage_key
from services.markdown_rendering import render_markdown


class ChangelogCatalogUnavailable(RuntimeError):
    """The application changelog snapshot is not available for this storage."""


def has_changelog_catalog(cache: CacheManager, storage: Path) -> bool:
    """Recognize both a committed changelog and a verified empty source."""
    with closing(cache.get_read_db()) as db:
        try:
            return db.execute(
                """SELECT 1 FROM app_changelog_snapshot WHERE id = 1 AND storage_key = ?
                   AND total_entries = COALESCE((SELECT MAX(ordinal) FROM app_changelog_section), 0)""",
                (changelog_storage_key(storage),),
            ).fetchone() is not None
        except sqlite3.OperationalError as exc:
            if str(exc) in {"no such table: app_changelog_snapshot", "no such table: app_changelog_section"}:
                return False
            raise


@contextmanager
def _read_snapshot(cache: CacheManager | None):
    if cache is None:
        raise ChangelogCatalogUnavailable("Changelog database is unavailable")
    try:
        with closing(cache.get_read_db()) as db:
            db.execute("BEGIN")
            yield db
    except (OSError, sqlite3.Error) as exc:
        raise ChangelogCatalogUnavailable("Changelog catalog is unavailable") from exc


def _select_snapshot(db: sqlite3.Connection, storage: Path, columns: str) -> sqlite3.Row:
    row = db.execute(
        f"SELECT {columns} FROM app_changelog_snapshot WHERE id = 1 AND storage_key = ?",
        (changelog_storage_key(storage),),
    ).fetchone()
    if row is None:
        raise ChangelogCatalogUnavailable("Changelog catalog is being initialized")
    return row


def _decode_analysis(snapshot: sqlite3.Row) -> dict[str, Any]:
    try:
        analysis = json.loads(snapshot["analysis_json"])
    except (ValueError, TypeError) as exc:
        raise ChangelogCatalogUnavailable("Changelog analysis is unavailable") from exc
    if not isinstance(analysis, dict):
        raise ChangelogCatalogUnavailable("Changelog analysis is unavailable")
    return analysis


def read_changelog_text(cache: CacheManager | None, storage: Path) -> str:
    with _read_snapshot(cache) as db:
        snapshot = _select_snapshot(db, storage, "has_text, markdown")
    return snapshot["markdown"] if snapshot["has_text"] else ""


def read_changelog_preview(cache: CacheManager | None, storage: Path) -> tuple[bool, str]:
    with _read_snapshot(cache) as db:
        snapshot = _select_snapshot(db, storage, "has_text, preview_html")
    return bool(snapshot["has_text"]), snapshot["preview_html"]


def read_changelog_content(cache: CacheManager | None, storage: Path) -> dict[str, Any]:
    with _read_snapshot(cache) as db:
        snapshot = _select_snapshot(db, storage, "markdown, full_html, preview_html, analysis_json")
    return {
        "changelog": snapshot["markdown"],
        "changelog_html": snapshot["full_html"],
        "changelog_preview_html": snapshot["preview_html"],
        "changelog_analysis": _decode_analysis(snapshot),
    }


def _read_committed_releases(db: sqlite3.Connection, storage: Path) -> list[dict[str, Any]]:
    from services.release_catalog import CATALOG_SIGNATURE_PREFIX, release_catalog_state

    state = db.execute("SELECT signature FROM index_state WHERE scope = 'releases'").fetchone()
    if (state is None or not str(state["signature"] or "").startswith(CATALOG_SIGNATURE_PREFIX)
            or release_catalog_state(db, storage) is None):
        return []
    return [dict(row) for row in db.execute(
        """SELECT version, source, branch, major_minor, modified, modified_display, relative_path, kind_label, kind
           FROM release_index WHERE is_deleted = 0 ORDER BY version DESC, modified DESC"""
    )]


def build_changelog_app_info(
    cache: CacheManager | None, storage: Path, *, compact: bool,
) -> dict[str, Any]:
    with _read_snapshot(cache) as db:
        columns = "full_html" if compact else "markdown, full_html, analysis_json"
        snapshot = _select_snapshot(db, storage, columns)
        latest_version = read_published_app_version(db, storage) or ""
        releases = [] if compact else _read_committed_releases(db, storage)
    app_info = {"latest_version": latest_version, "changelog_html": snapshot["full_html"]}
    if compact:
        return app_info

    analysis = _decode_analysis(snapshot)
    return {
        **app_info,
        "changelog": snapshot["markdown"],
        "changelog_analysis": analysis,
        "release_timeline": build_release_timeline(
            releases, changelog_lookup=build_changelog_lookup(analysis.get("entries", [])),
        ),
    }


def build_changelog_page(
    cache: CacheManager | None, storage: Path, *, page: int, page_size: int,
) -> dict[str, Any]:
    with _read_snapshot(cache) as db:
        snapshot = _select_snapshot(db, storage, "total_entries")
        latest_version = read_published_app_version(db, storage) or ""
        total_entries = snapshot["total_entries"]
        total_pages = (total_entries + page_size - 1) // page_size
        effective_page = min(max(page, 1), max(total_pages, 1))
        start = (effective_page - 1) * page_size
        end = min(start + page_size, total_entries)
        sections = [row[0] for row in db.execute(
            "SELECT markdown FROM app_changelog_section WHERE ordinal BETWEEN ? AND ? ORDER BY ordinal",
            (start + 1, end),
        )]
        if len(sections) != end - start:
            raise ChangelogCatalogUnavailable("Changelog sections are unavailable")
        if effective_page == 1:
            sections.insert(0, _select_snapshot(db, storage, "preamble")["preamble"])

    markdown = "\n".join(sections).strip()
    if markdown:
        markdown += "\n"
    return {
        "app_info": {"latest_version": latest_version, "changelog_html": str(render_markdown(markdown))},
        "changelog_page": effective_page,
        "changelog_page_size": page_size,
        "changelog_total_entries": total_entries,
        "changelog_total_pages": total_pages,
        "changelog_page_entry_count": end - start,
        "changelog_has_previous": effective_page > 1,
        "changelog_has_next": effective_page < total_pages,
    }
