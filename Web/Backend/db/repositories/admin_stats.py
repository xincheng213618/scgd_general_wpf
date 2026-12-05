"""SQLite counts for the admin dashboard overview."""

from __future__ import annotations

import sqlite3
from datetime import datetime


def get_stats_overview_counts(
    db: sqlite3.Connection,
    *,
    day_start_utc: datetime,
    day_end_utc: datetime,
) -> dict[str, int]:
    total_downloads = db.execute("SELECT COUNT(*) FROM download_log").fetchone()[0]
    downloads_today = db.execute(
        """
        SELECT COUNT(*) FROM download_log
        WHERE downloaded_at >= ? AND downloaded_at < ?
        """,
        (
            day_start_utc.strftime("%Y-%m-%d %H:%M:%S"),
            day_end_utc.strftime("%Y-%m-%d %H:%M:%S"),
        ),
    ).fetchone()[0]
    plugin_count = db.execute("SELECT COUNT(*) FROM plugin_index WHERE is_deleted = 0").fetchone()[0]
    package_count = db.execute("SELECT COUNT(*) FROM package_index WHERE is_deleted = 0").fetchone()[0]
    return {
        "totalDownloads": total_downloads,
        "downloadsToday": downloads_today,
        "pluginCount": plugin_count,
        "packageCount": package_count,
    }
