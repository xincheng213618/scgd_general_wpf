"""Publish a complete SQLite projection of the application changelog."""

from __future__ import annotations

import hashlib
import json
import os
import sqlite3
import stat
import threading
from contextlib import closing
from dataclasses import dataclass
from pathlib import Path

from app_changelog import analyze_changelog_text, split_changelog_sections
from db_cache import CacheManager, now_ts
from services.markdown_rendering import render_markdown


APP_CHANGELOG_PATH = "CHANGELOG.md"
changelog_publication_lock = threading.RLock()


class ChangelogInvalid(ValueError):
    """The uploaded contents are not a UTF-8 changelog."""


@dataclass(frozen=True)
class ChangelogSource:
    markdown: str
    signature: str
    metadata: os.stat_result | None


def changelog_storage_key(storage: Path) -> str:
    return os.path.normcase(os.path.abspath(storage))


def _validate_source(metadata: os.stat_result) -> None:
    if (
        not stat.S_ISREG(metadata.st_mode)
        or metadata.st_nlink != 1
        or getattr(metadata, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT
    ):
        raise OSError("The changelog source is not a regular file")


def _same_file(before: os.stat_result, after: os.stat_result) -> bool:
    return (before.st_dev, before.st_ino, before.st_size, before.st_mtime_ns) == (
        after.st_dev, after.st_ino, after.st_size, after.st_mtime_ns,
    )


def _same_read(before: os.stat_result, after: os.stat_result) -> bool:
    return _same_file(before, after) and before.st_ctime_ns == after.st_ctime_ns


def _read_stable_source(path: Path, before: os.stat_result) -> ChangelogSource:
    _validate_source(before)
    with path.open("rb") as stream:
        opened = os.fstat(stream.fileno())
        # Windows can report creation time for lstat and change time for fstat.
        if not _same_file(before, opened):
            raise OSError("The changelog changed before it could be read")
        payload = stream.read()
        after = os.fstat(stream.fileno())
    named = path.lstat()
    _validate_source(named)
    if len(payload) != before.st_size or not _same_read(opened, after) or not _same_read(before, named):
        raise OSError("The changelog changed while it was being read")

    try:
        markdown = payload.decode("utf-8").replace("\r\n", "\n").replace("\r", "\n").strip()
    except UnicodeDecodeError as exc:
        raise ChangelogInvalid("The changelog must be valid UTF-8") from exc
    return ChangelogSource(markdown, f"sha256:{hashlib.sha256(payload).hexdigest()}", named)


def prepare_changelog_publication(path: Path) -> ChangelogSource:
    """Verify staged bytes without changing the public source or index."""
    return _read_stable_source(path, path.lstat())


def _verify_named_source(path: Path, source: ChangelogSource, *, replaced: bool = False) -> None:
    try:
        metadata = path.lstat()
    except FileNotFoundError:
        if source.metadata is None:
            return
        raise
    _validate_source(metadata)
    matches = _same_file if replaced else _same_read
    if source.metadata is None or not matches(source.metadata, metadata):
        raise OSError("The named changelog source changed before publication")


def _projection(source: ChangelogSource) -> tuple[str, list[str], str, str, str]:
    markdown = source.markdown
    preamble, sections = split_changelog_sections(markdown)
    preview = "\n".join(markdown.splitlines()[:24])
    return (
        preamble,
        sections,
        str(render_markdown(markdown)),
        str(render_markdown(preview)),
        json.dumps(analyze_changelog_text(markdown), ensure_ascii=False),
    )


def _write_snapshot(
    db: sqlite3.Connection,
    storage_key: str,
    checked_at: int,
    source: ChangelogSource,
    projection: tuple[str, list[str], str, str, str],
) -> None:
    preamble, sections, full_html, preview_html, analysis_json = projection
    db.execute(
        """INSERT INTO app_changelog_snapshot (
               id, storage_key, source_signature, checked_at, has_text, markdown, preamble,
               total_entries, full_html, preview_html, analysis_json
           ) VALUES (1, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
           ON CONFLICT(id) DO UPDATE SET
               storage_key = excluded.storage_key, source_signature = excluded.source_signature,
               checked_at = excluded.checked_at, has_text = excluded.has_text, markdown = excluded.markdown,
               preamble = excluded.preamble, total_entries = excluded.total_entries, full_html = excluded.full_html,
               preview_html = excluded.preview_html, analysis_json = excluded.analysis_json""",
        (
            storage_key, source.signature, checked_at, int(bool(source.markdown)), source.markdown,
            preamble, len(sections), full_html, preview_html, analysis_json,
        ),
    )
    db.execute("DELETE FROM app_changelog_section")
    db.executemany("INSERT INTO app_changelog_section (ordinal, markdown) VALUES (?, ?)", enumerate(sections, start=1))


def record_changelog_publication(cache: CacheManager, storage: Path, source: ChangelogSource) -> None:
    """Commit the exact uploaded changelog, retaining old data if SQLite fails."""
    with changelog_publication_lock:
        projection = _projection(source)
        _verify_named_source(storage / APP_CHANGELOG_PATH, source, replaced=True)
        with closing(cache.get_db()) as db, db:
            _write_snapshot(db, changelog_storage_key(storage), now_ts(), source, projection)


def _snapshot_identity(db: sqlite3.Connection) -> tuple[str, str, int, bool] | None:
    row = db.execute(
        """SELECT storage_key, source_signature, checked_at,
                  total_entries = COALESCE((SELECT MAX(ordinal) FROM app_changelog_section), 0) AS complete
           FROM app_changelog_snapshot WHERE id = 1"""
    ).fetchone()
    return (row["storage_key"], row["source_signature"], row["checked_at"], bool(row["complete"])) if row else None


def refresh_changelog_catalog(cache: CacheManager, storage: Path, *, minimum_interval: int = 0) -> bool:
    """Import or verify the exact source and leave the committed projection on any failure."""
    key = changelog_storage_key(storage)
    with changelog_publication_lock:
        with closing(cache.get_read_db()) as db:
            previous = _snapshot_identity(db)
        if previous is not None and previous[0] == key and previous[3] and now_ts() - previous[2] < minimum_interval:
            return False

        root = storage.resolve(strict=True)
        root_before = root.stat()
        if not stat.S_ISDIR(root_before.st_mode):
            raise NotADirectoryError(root)
        path = root / APP_CHANGELOG_PATH
        try:
            before = path.lstat()
        except FileNotFoundError:
            source = ChangelogSource("", "missing", None)
        else:
            source = _read_stable_source(path, before)

        changed = previous is None or previous[:2] != (key, source.signature) or not previous[3]
        projection = _projection(source) if changed else None
        _verify_named_source(path, source)
        root_after = root.stat()
        if not stat.S_ISDIR(root_after.st_mode) or not os.path.samestat(root_before, root_after):
            raise OSError("The changelog storage root changed during verification")

        with closing(cache.get_db()) as db, db:
            db.execute("BEGIN IMMEDIATE")
            if _snapshot_identity(db) != previous:
                return False
            if projection is None:
                db.execute("UPDATE app_changelog_snapshot SET checked_at = ? WHERE id = 1", (now_ts(),))
            else:
                _write_snapshot(db, key, now_ts(), source, projection)
        return changed
