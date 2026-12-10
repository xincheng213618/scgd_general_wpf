"""
Site data and download routes for the Web frontend.

The React application owns all user-facing HTML routes. This module exposes the
JSON payloads and file-serving endpoints that those pages need.
"""

from __future__ import annotations

import hashlib
import sqlite3
from contextlib import closing
from typing import Any
from urllib.parse import quote, urlencode

from flask import Blueprint, abort, current_app, g, jsonify, redirect, request
from werkzeug.exceptions import Forbidden
from routes.artifact_delivery import deliver_artifact
from routes.browser_auth import apply_basic_auth_challenge, is_browser_navigation
from routes.request_context import current_request_context, set_authenticated_request_context
from services.artifact_delivery import ArtifactDownloadEvent

pages = Blueprint("pages", __name__)

_ctx = None


def register_pages(app, ctx):
    global _ctx
    _ctx = ctx
    app.register_blueprint(pages)


def _storage():
    return _ctx.storage


def _cache():
    return _ctx.cache


def _services():
    return _ctx.services


def _is_transfer_storage_path(relative_path: str) -> bool:
    try:
        from transfer_files import is_transfer_storage_path
        target = _ctx.storage_target(relative_path)
        return is_transfer_storage_path(_storage(), _ctx.active_config, target)
    except Exception:
        return False


def _has_transfer_auth() -> bool:
    from transfer_files import TRANSFER_FILE_SCOPE

    request_context = current_request_context()
    decision = _ctx.auth_policy.authorize(
        request_context,
        [TRANSFER_FILE_SCOPE],
        allow_user_session=True,
    )
    if decision.allowed:
        set_authenticated_request_context(request_context.with_actor(decision.principal))
    return decision.allowed


def _has_admin_storage_auth() -> bool:
    request_context = current_request_context()
    decision = _ctx.auth_policy.authorize(
        request_context,
        ["files:manage"],
        allow_user_session=True,
    )
    if decision.allowed:
        set_authenticated_request_context(request_context.with_actor(decision.principal))
    return decision.allowed


def _transfer_auth_challenge():
    if is_browser_navigation():
        next_path = request.full_path.rstrip("?")
        return redirect(f"/login?{urlencode({'next': next_path})}")
    response = current_app.response_class("Authentication required", status=401)
    return apply_basic_auth_challenge(response, "ColorVision Transfer")


def _require_transfer_auth_for_storage_path(relative_path: str):
    if not _is_transfer_storage_path(relative_path):
        return None
    if _has_transfer_auth():
        return None
    return _transfer_auth_challenge()


def _parse_int(name: str, *, default: int, minimum: int, maximum: int):
    raw = request.args.get(name)
    if raw is None or str(raw).strip() == "":
        return default
    try:
        value = int(str(raw).strip())
    except (TypeError, ValueError):
        abort(400, description=f"Invalid integer parameter: {name}")
    return max(minimum, min(maximum, value))


def _home_download_artifact(release: dict[str, Any] | None) -> dict[str, Any] | None:
    from services.public_storage import is_public_storage_path
    from storage_paths import normalize_relative_path

    if not release:
        return None
    try:
        relative_path = normalize_relative_path(release.get("relative_path", ""))
    except Forbidden:
        return None
    if not relative_path or not is_public_storage_path(relative_path):
        return None
    return {
        "relative_path": relative_path,
        "version": release.get("version", ""),
        "size": release.get("size", 0),
        "modified": release.get("modified", ""),
    }


@pages.route("/api/site/home/downloads")
def api_site_home_downloads():
    from services.artifact_index import get_home_downloads_from_index

    cache = _cache()
    downloads = get_home_downloads_from_index(cache, _storage()) if cache is not None else None
    if downloads is None:
        return {"error": "Download information is temporarily unavailable"}, 503, {
            "Cache-Control": "no-store",
            "Retry-After": "5",
        }
    return jsonify({
        "latest_release": _home_download_artifact(downloads["latest_release"]),
        "latest_android_release": _home_download_artifact(downloads["latest_android_release"]),
        "download_assistant": downloads["download_assistant"],
    })


@pages.route("/api/site/home")
def api_site_home():
    from page_contexts import build_compact_index_page_context, build_index_page_context
    from services.home_overview import read_home_overview
    from services.setup_download import get_indexed_download_assistant

    cache, storage = _cache(), _storage()
    request_context = current_request_context()
    compact = request.args.get("view", "").strip().lower() == "compact"
    read_app_info = _services().get_request_compact_home_app_info if compact else _services().get_request_home_app_info
    app_info = read_app_info(request_context) if cache is not None else None
    if app_info is not None:
        try:
            overview, overview_meta = read_home_overview(cache, storage)
            with closing(cache.get_read_db()) as db:
                assistant = get_indexed_download_assistant(db, storage)
            payload = build_index_page_context(
                storage, app_info=app_info, overview=overview, overview_meta=overview_meta,
                tools_context=_services().get_request_home_tool_preview(request_context), cache_manager=cache,
            )
        except (sqlite3.Error, ValueError):
            current_app.logger.warning("Unable to read the legacy Home catalog", exc_info=True)
        else:
            if compact:
                payload = build_compact_index_page_context(payload)
            return jsonify({**payload, "download_assistant": assistant})
    return {"error": "Home catalog is temporarily unavailable"}, 503, {
        "Cache-Control": "no-store", "Retry-After": "5",
    }


@pages.route("/api/site/releases")
def api_site_releases():
    from page_contexts import build_releases_page_context
    from services.artifact_index import get_full_releases_from_index

    kwargs = {
        "major_minor": request.args.get("major_minor", ""),
        "branch": request.args.get("branch", ""),
        "kind": request.args.get("kind", ""),
        "era": request.args.get("era", ""),
    }
    if request.args.get("view", "").strip().lower() == "compact":
        compact_kwargs = {
            **kwargs,
            "page": _parse_int("page", default=1, minimum=1, maximum=100000),
            "page_size": _parse_int("page_size", default=100, minimum=20, maximum=200),
            "android_page": _parse_int("android_page", default=1, minimum=1, maximum=100000),
            "android_page_size": _parse_int("android_page_size", default=100, minimum=20, maximum=200),
        }
        payload = _services().get_request_compact_release_page(**compact_kwargs)
        if payload is not None:
            return jsonify(payload)
    else:
        cache = _cache()
        full = get_full_releases_from_index(cache, _storage()) if cache is not None else None
        if full is not None:
            app_info, assistant = full
            return jsonify({**build_releases_page_context(app_info, **kwargs), "download_assistant": assistant})
    return {"error": "Release catalog is temporarily unavailable"}, 503, {
        "Cache-Control": "no-store",
        "Retry-After": "5",
    }


def _android_update_unavailable():
    return {"error": "Android update is temporarily unavailable"}, 503, {
        "Cache-Control": "no-store",
        "Retry-After": "5",
    }


@pages.route("/api/android/update")
def api_android_update():
    from services.android_update import AndroidUpdateUnavailable, build_indexed_android_update_manifest

    try:
        payload = build_indexed_android_update_manifest(_cache(), _storage())
    except AndroidUpdateUnavailable:
        return _android_update_unavailable()
    response = jsonify(payload)
    response.headers["Cache-Control"] = "public, max-age=60"
    return response


@pages.route("/api/android/update/<version>/download")
def api_android_update_download(version):
    from services.android_update import AndroidUpdateUnavailable, read_android_release, resolve_android_release_file

    if not _ctx.is_safe_version(version):
        return jsonify({"error": "Invalid version format"}), 400
    storage = _storage()
    try:
        release = read_android_release(_cache(), storage, version=version)
        if release is None:
            return jsonify({"error": f"Android release {version} not found"}), 404
        target = resolve_android_release_file(storage, release)
        return deliver_artifact(
            _ctx.artifact_delivery,
            target,
            request_method=request.method,
            event=ArtifactDownloadEvent(
                artifact_type="android_application",
                artifact_id="ColorVision-Android",
                version=version,
                relative_path=release["relative_path"],
            ),
            download_name=target.name,
            mimetype="application/vnd.android.package-archive",
            max_age=300,
        )
    except FileNotFoundError:
        return jsonify({"error": f"Android release {version} not found"}), 404
    except (AndroidUpdateUnavailable, OSError):
        return _android_update_unavailable()


def _changelog_catalog_unavailable():
    return {"error": "Changelog catalog is temporarily unavailable"}, 503, {
        "Cache-Control": "no-store",
        "Retry-After": "5",
    }


@pages.route("/api/site/changelog")
def api_site_changelog():
    from services.changelog_catalog import ChangelogCatalogUnavailable

    request_context = current_request_context()
    try:
        if request.args.get("view", "").strip().lower() == "compact":
            if "page" in request.args or "page_size" in request.args:
                return jsonify(_services().get_request_paged_changelog_context(
                    page=_parse_int("page", default=1, minimum=1, maximum=100000),
                    page_size=_parse_int("page_size", default=20, minimum=5, maximum=50),
                ))
            app_info = _services().get_request_compact_changelog_app_info(request_context)
        else:
            app_info = _services().get_request_changelog_app_info(request_context)
        return jsonify({"app_info": app_info})
    except ChangelogCatalogUnavailable:
        return _changelog_catalog_unavailable()


@pages.route("/api/site/updates")
def api_site_updates():
    from page_contexts import build_updates_page_context
    from services.update_catalog import read_update_catalog

    cache = _cache()
    catalog = read_update_catalog(cache, _storage()) if cache is not None else None
    if catalog is None:
        return {"error": "Update catalog is temporarily unavailable"}, 503, {
            "Cache-Control": "no-store",
            "Retry-After": "5",
        }
    return jsonify(build_updates_page_context(*catalog))


@pages.route("/api/site/tools")
def api_site_tools():
    from page_contexts import build_tools_page_context
    from services.artifact_index import get_tool_index_snapshot
    from services.spectrum_release import get_indexed_spectrum_tool_card

    cache = _cache()
    storage = _storage()
    snapshot = get_tool_index_snapshot(cache, storage) if cache is not None else None
    if snapshot is None:
        return {"error": "Tool catalog is temporarily unavailable"}, 503, {
            "Cache-Control": "no-store",
            "Retry-After": "5",
        }
    items, exists = snapshot
    spectrum = get_indexed_spectrum_tool_card(cache, storage)
    return jsonify(build_tools_page_context(items, spectrum, exists=exists))


@pages.route("/api/site/browse")
@pages.route("/api/site/browse/<path:subpath>")
def api_site_browse(subpath: str = ""):
    from page_contexts import build_browse_page_context
    from services.public_storage import is_public_storage_directory, is_public_storage_path

    normalized = _ctx.normalize_relative_path(subpath)
    auth_result = _require_transfer_auth_for_storage_path(normalized)
    if auth_result is not None:
        return auth_result

    is_transfer_path = _is_transfer_storage_path(normalized)
    has_admin_access = _has_admin_storage_auth()
    if normalized and not is_transfer_path and not has_admin_access and not is_public_storage_path(normalized):
        abort(404)

    storage = _storage()
    target = _ctx.storage_target(normalized)
    if not target.exists():
        abort(404)
    try:
        target.resolve().relative_to(storage.resolve())
    except ValueError:
        abort(403)
    if target.is_file():
        return jsonify({
            "is_file": True,
            "name": target.name,
            "subpath": normalized,
            "download_url": f"/download/{quote(normalized, safe='/')}",
        })

    limit = _parse_int("limit", default=200, minimum=1, maximum=1000)
    offset = _parse_int("offset", default=0, minimum=0, maximum=100000)
    query = request.args.get("q", "").strip()
    if len(query) > 100:
        abort(400, description="Browse query must be at most 100 characters")
    item_type = request.args.get("type", "all").strip().lower() or "all"
    if item_type not in {"all", "directory", "file"}:
        abort(400, description="Invalid browse item type")
    all_children_visible = has_admin_access or is_transfer_path or is_public_storage_directory(normalized)
    payload = build_browse_page_context(
        storage,
        normalized,
        limit=limit,
        offset=offset,
        include_entry=None if all_children_visible else is_public_storage_path,
        query=query,
        item_type=item_type,
    )
    payload["is_file"] = False
    return jsonify(payload)


@pages.route("/api/site/upload/context")
def api_site_upload_context():
    from page_contexts import build_upload_page_context

    keep = int(_ctx.active_config.get("plugin_package_keep_count", 3) or 3)
    return jsonify(build_upload_page_context(
        message=None,
        error=None,
        max_upload_size_bytes=current_app.config["MAX_CONTENT_LENGTH"],
        plugin_package_keep_count=keep,
    ))


@pages.route("/download/<path:relative_path>")
def download_storage_file(relative_path):
    from services.plugin_publication_recovery import require_plugin_publication_clear
    from services.public_storage import is_public_storage_path

    normalized = _ctx.normalize_relative_path(relative_path)
    auth_result = _require_transfer_auth_for_storage_path(normalized)
    if auth_result is not None:
        return auth_result
    is_transfer_path = _is_transfer_storage_path(normalized)
    if not is_transfer_path and not is_public_storage_path(normalized) and not _has_admin_storage_auth():
        abort(404)
    parts = normalized.split("/")
    if _cache() is not None and len(parts) > 2 and parts[0].casefold() == "plugins":
        require_plugin_publication_clear(_cache(), _storage(), parts[1])
    elif _cache() is not None and len(parts) > 3 and [part.casefold() for part in parts[:2]] == ["history", "plugins"]:
        require_plugin_publication_clear(_cache(), _storage(), parts[2])
    target = _services().resolve_storage_file(normalized)
    artifact_type = normalized.partition("/")[0].lower() or "storage"
    return deliver_artifact(
        _ctx.artifact_delivery,
        target,
        request_method=request.method,
        event=ArtifactDownloadEvent(
            artifact_type=artifact_type,
            artifact_id=normalized,
            relative_path=normalized,
        ),
    )


@pages.route("/plugins/<plugin_id>/icon")
def plugin_icon(plugin_id):
    from plugin_marketplace import load_plugin_icon_payload
    from services.plugin_icon_snapshot import read_plugin_icon_snapshot
    from services.plugin_publication_recovery import require_plugin_publication_clear

    if not _ctx.is_safe_id(plugin_id):
        abort(404)
    storage = _storage()
    cache = _cache()
    snapshot = read_plugin_icon_snapshot(cache, storage, plugin_id) if cache is not None else None
    indexed_only = request.args.get("indexed") == "1"
    if snapshot is not None and not snapshot.oversized:
        payload_bytes, etag, last_ts = snapshot.payload, snapshot.etag, snapshot.last_modified
    elif not indexed_only:
        if cache is not None:
            require_plugin_publication_clear(cache, storage, plugin_id)
        icon_path = storage / "Plugins" / plugin_id / "PackageIcon.png"
        try:
            last_ts = int(icon_path.stat().st_mtime) if icon_path.is_file() else 0
        except OSError:
            last_ts = 0
        payload_bytes, _ = load_plugin_icon_payload(storage, plugin_id)
        etag = hashlib.md5(payload_bytes).hexdigest() if payload_bytes is not None else ""
    else:
        payload_bytes = None
    if payload_bytes is None:
        if indexed_only:
            return {"error": "Plugin icon unavailable"}, 404, {"Cache-Control": "no-store"}
        abort(404)
    resp = current_app.response_class(payload_bytes, mimetype="image/png")
    resp.set_etag(etag)
    if last_ts:
        resp.last_modified = last_ts
    resp.headers["Cache-Control"] = "public, max-age=3600"
    return resp.make_conditional(request)


@pages.route("/api/app/latest-version")
def api_app_latest_version():
    from sqlite3 import Error as DatabaseError
    from services.app_latest_version_cache import latest_version_etag
    from services.app_publication import get_published_app_version

    cache = _cache()
    storage = _storage()
    try:
        version = get_published_app_version(cache, storage) if cache is not None else None
    except DatabaseError:
        current_app.logger.exception("Published application version query failed")
        version = None
    if version is None:
        return {"error": "Application publication data is temporarily unavailable"}, 503, {
            "Cache-Control": "no-store",
            "Retry-After": "5",
        }

    g.update_target_version = version
    etag = latest_version_etag(storage, version)
    response = (current_app.response_class(status=304) if request.if_none_match.contains_weak(etag)
                else jsonify({"version": version}))
    response.set_etag(etag)
    response.headers["Cache-Control"] = "public, max-age=30"
    return response


@pages.route("/api/app/changelog")
def api_app_changelog():
    from services.changelog_catalog import ChangelogCatalogUnavailable, read_changelog_text

    try:
        changelog = read_changelog_text(_cache(), _storage())
    except ChangelogCatalogUnavailable:
        return _changelog_catalog_unavailable()
    if not changelog:
        return jsonify({"error": "CHANGELOG.md not found"}), 404
    return current_app.response_class(changelog, content_type="text/plain; charset=utf-8")


def _deliver_indexed_app_artifact(event: ArtifactDownloadEvent):
    from services.app_download_replicas import find_app_download_replica
    from storage_paths import resolve_storage_file

    storage = _storage()
    replica = find_app_download_replica(_cache(), storage, _ctx.active_config, event.relative_path)
    if replica is not None:
        try:
            return deliver_artifact(
                _ctx.artifact_delivery,
                replica.path,
                request_method=request.method,
                event=event,
                download_name=event.relative_path.rsplit("/", 1)[-1],
                etag=replica.etag,
            )
        except OSError:
            current_app.logger.warning("Application download replica became unavailable: %s", event.relative_path)

    return deliver_artifact(
        _ctx.artifact_delivery,
        resolve_storage_file(storage, event.relative_path),
        request_method=request.method,
        event=event,
    )


@pages.route("/api/app/releases/<version>/download")
def api_app_release_download(version):
    from services.app_package_lookup import AppPackageIndexUnavailable, find_app_installer_path

    if not _ctx.is_safe_version(version):
        return jsonify({"error": "Invalid version format"}), 400
    try:
        relative_path = find_app_installer_path(_cache(), version)
    except AppPackageIndexUnavailable:
        return jsonify({"error": "Installer index is temporarily unavailable"}), 503
    if not relative_path:
        return jsonify({"error": f"Installer for version {version} not found"}), 404
    return _deliver_indexed_app_artifact(ArtifactDownloadEvent(
        artifact_type="application",
        artifact_id="ColorVision",
        version=version,
        relative_path=relative_path,
    ))


@pages.route("/api/app/updates/<version>/download")
def api_app_incremental_download(version):
    from werkzeug.exceptions import NotFound
    from services.app_package_lookup import AppPackageIndexUnavailable, find_app_update_path

    if not _ctx.is_safe_version(version):
        return jsonify({"error": "Invalid version format"}), 400
    try:
        relative_path = find_app_update_path(_cache(), version)
    except AppPackageIndexUnavailable:
        return jsonify({"error": "Incremental package index is temporarily unavailable"}), 503
    if not relative_path:
        return jsonify({"error": f"Incremental package for version {version} not found"}), 404
    try:
        return _deliver_indexed_app_artifact(ArtifactDownloadEvent(
            artifact_type="update",
            artifact_id="ColorVision",
            version=version,
            relative_path=relative_path,
        ))
    except NotFound:
        return jsonify({"error": f"Incremental package for version {version} not found"}), 404
