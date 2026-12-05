"""Look up application download paths in the committed artifact indexes."""

import os
import sqlite3
from contextlib import closing

from db_cache import CacheManager


class AppPackageIndexUnavailable(Exception):
    pass


def _find_package_path(
    cache: CacheManager, scope: str, query: str, parameters: tuple[str, ...]
) -> str | None:
    try:
        state = cache.index_states.get(scope)
        # A completed refresh records a signature even for empty storage.
        # Refresh attempts leave that signature and the committed rows intact.
        if not state or not state["signature"]:
            raise AppPackageIndexUnavailable(scope)
        with closing(cache.get_read_db()) as db:
            row = db.execute(query, parameters).fetchone()
    except sqlite3.Error as exc:
        raise AppPackageIndexUnavailable(scope) from exc
    return row["relative_path"] if row else None


def find_app_installer_path(cache: CacheManager, version: str) -> str | None:
    return _find_package_path(
        cache,
        "releases",
        """SELECT relative_path FROM release_index
           WHERE version = ? AND UPPER(kind) = 'EXE' AND NOT is_deleted
           ORDER BY (source = 'current') DESC, modified DESC, relative_path DESC
           LIMIT 1""",
        (version,),
    )


def find_app_update_path(cache: CacheManager, version: str) -> str | None:
    path = f"Update/ColorVision-Update-[{version}].cvx"
    path_collation = "NOCASE" if os.name == "nt" else "BINARY"
    return _find_package_path(
        cache,
        "updates",
        f"""SELECT relative_path FROM update_index
            WHERE version = ? AND relative_path = ? COLLATE {path_collation} AND is_deleted = 0
            ORDER BY (relative_path = ?) DESC, modified DESC, relative_path DESC
            LIMIT 1""",
        (version, path, path),
    )
