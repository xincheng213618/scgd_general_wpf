"""Build the fixed-source Android application update contract."""

from __future__ import annotations

import os
import re
import sqlite3
import stat
from contextlib import closing
from pathlib import Path
from typing import Any, Iterable

from app_releases import version_tuple
from db_cache import CacheManager


_ANDROID_VERSION = re.compile(r"[0-9]+(?:\.[0-9]+)+")
_SHA256 = re.compile(r"[0-9a-fA-F]{64}")


class AndroidUpdateUnavailable(RuntimeError):
    """The committed Android update or the indexed package generation is unavailable."""


def is_canonical_android_apk(relative_path: str, version: str) -> bool:
    return (isinstance(version, str) and _ANDROID_VERSION.fullmatch(version) is not None
            and relative_path == f"ColorVision-Android-{version}.apk")


def select_latest_android_release(releases: Iterable[dict[str, Any]]) -> dict[str, Any] | None:
    candidates = [
        release
        for release in releases
        if str(release.get("kind", "")).upper() == "APK"
        and str(release.get("source", "")).lower() == "current"
    ]
    if not candidates:
        return None
    return max(
        candidates,
        key=lambda release: (
            version_tuple(str(release.get("version", ""))),
            str(release.get("modified", "")),
            str(release.get("version", "")),
            str(release.get("relative_path", "")),
        ),
    )


def read_android_release(
    cache: CacheManager | None, storage: Path, *, version: str | None = None,
) -> dict[str, Any] | None:
    """Read the selected current APK and its generation-bound digest in one SQLite snapshot."""
    from services.release_catalog import CATALOG_SIGNATURE_PREFIX, release_catalog_state

    if cache is None:
        raise AndroidUpdateUnavailable("Android release catalog is unavailable")
    storage_key = os.path.normcase(os.path.abspath(storage))
    try:
        with closing(cache.get_read_db()) as db:
            db.execute("BEGIN")
            state = db.execute("SELECT signature FROM index_state WHERE scope = 'releases'").fetchone()
            signature = str(state["signature"] or "") if state is not None else ""
            if not signature.startswith(CATALOG_SIGNATURE_PREFIX) or release_catalog_state(db, storage) is None:
                raise AndroidUpdateUnavailable("Android release catalog is being initialized")

            query = """SELECT r.version, r.filename, r.relative_path, r.size, r.kind, r.source,
                              r.modified, r.file_signature, i.sha256
                       FROM release_index AS r
                       LEFT JOIN android_release_integrity AS i ON i.storage_key = ?
                            AND i.relative_path = r.relative_path AND i.file_signature = r.file_signature
                       WHERE r.is_deleted = 0 AND UPPER(r.kind) = 'APK' AND LOWER(r.source) = 'current'"""
            params = (storage_key,)
            if version is not None:
                query += " AND r.version = ?"
                params += (version,)
            rows = db.execute(f"{query} ORDER BY r.version DESC, r.modified DESC, r.relative_path DESC", params)
            release = select_latest_android_release(dict(row) for row in rows)
    except (OSError, sqlite3.Error) as exc:
        raise AndroidUpdateUnavailable("Android release catalog is unavailable") from exc

    if release is None:
        return None
    if release["filename"] != release["relative_path"] or not is_canonical_android_apk(release["relative_path"], release["version"]):
        return None
    return release


def resolve_android_release_file(storage: Path, release: dict[str, Any]) -> Path:
    relative_path = release["relative_path"]
    if not is_canonical_android_apk(relative_path, release["version"]):
        raise FileNotFoundError("Android release APK not found")
    try:
        root = storage.resolve(strict=True)
    except (OSError, RuntimeError) as exc:
        raise AndroidUpdateUnavailable("Android release storage is unavailable") from exc
    target = root / relative_path
    metadata = target.lstat()
    if not stat.S_ISREG(metadata.st_mode) or getattr(metadata, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
        raise FileNotFoundError("Android release APK not found")
    if release["size"] != metadata.st_size or release["file_signature"] != f"{metadata.st_size}:{metadata.st_mtime_ns}":
        raise AndroidUpdateUnavailable("Android release package has changed since publication")
    return target


def build_indexed_android_update_manifest(cache: CacheManager | None, storage: Path) -> dict[str, Any]:
    release = read_android_release(cache, storage)
    if release is None:
        return {"schemaVersion": 1, "available": False, "release": None}

    sha256 = release["sha256"]
    if not isinstance(sha256, str) or _SHA256.fullmatch(sha256) is None:
        raise AndroidUpdateUnavailable("Android release integrity is being prepared")
    version = release["version"]
    return {
        "schemaVersion": 1,
        "available": True,
        "release": {
            "version": version,
            "filename": release["filename"],
            "size": release["size"],
            "sha256": sha256.lower(),
            "downloadUrl": f"/api/android/update/{version}/download",
        },
    }
