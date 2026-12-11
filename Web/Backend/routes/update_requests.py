"""Record requests that reached an update endpoint without inspecting package bodies."""

import re
from datetime import datetime, timezone
from urllib.parse import unquote

from flask import g, request

from db.repositories.update_requests import UpdateRequestEvent
from services.access_analytics import analytics_calendar_day, daily_visitor_key, reporting_utc_offset_minutes
from services.update_history import MAX_MACHINE_LENGTH, is_update_device_id, normalize_update_ip

_VERSION = r"[0-9]+(?:\.[0-9]+)*"
_ID = re.compile(r"[A-Za-z0-9._-]{1,128}")
_APP_PACKAGE = re.compile(rf"(?:History/)?ColorVision-({_VERSION})\.(?:exe|zip|rar)", re.I)
_INCREMENT = re.compile(rf"(?:History/)?Update/ColorVision-Update-\[({_VERSION})\]\.cvx", re.I)
_PLUGIN_FILE = re.compile(r"(?:History/)?Plugins/([A-Za-z0-9._-]{1,128})/([^/]+)", re.I)
_ROUTES = {
    "pages.api_app_latest_version": ("app", "check"),
    "pages.api_app_release_download": ("app", "full"),
    "pages.api_app_incremental_download": ("app", "incremental"),
    "api_latest_version": ("plugin", "check"),
    "api_batch_version_check": ("plugin", "check"),
    "api_plugin_detail": ("plugin", "check"),
    "api_download_package": ("plugin", "package"),
}
_LEGACY_ROUTES = {"legacy_plugin_files", "legacy_files", "pages.download_storage_file"}
# A UTF-8 code point may occupy four bytes, each escaped as %XX in the header.
_MAX_ENCODED_MACHINE_LENGTH = MAX_MACHINE_LENGTH * 12


def _version(value):
    return value if isinstance(value, str) and len(value) <= 128 and re.fullmatch(_VERSION, value) else None


def _update_target():
    endpoint = request.endpoint
    args = request.view_args or {}
    if endpoint in _ROUTES:
        component, kind = _ROUTES[endpoint]
        if endpoint == "api_plugin_detail" and request.args.get("view", "").strip().lower() != "update":
            return None
        plugin_id = args.get("plugin_id", "")
        component_id = "ColorVision" if component == "app" else (plugin_id if _ID.fullmatch(plugin_id) else None)
        return component, kind, component_id, _version(args.get("version") or g.get("update_target_version"))

    if endpoint in _LEGACY_ROUTES:
        path = args.get("relative_path") or args.get("filepath") or ""
        if len(path) > 512:
            return None
        path = path.replace("\\", "/")
        if endpoint == "legacy_plugin_files":
            path = "Plugins/" + path
        if path.casefold() == "latest_release":
            return "app", "check", "ColorVision", None
        if match := _INCREMENT.fullmatch(path):
            return "app", "incremental", "ColorVision", _version(match[1])
        if match := _APP_PACKAGE.fullmatch(path):
            return "app", "full", "ColorVision", _version(match[1])
        if match := _PLUGIN_FILE.fullmatch(path):
            plugin, filename = match.groups()
            if filename.casefold() == "latest_release":
                return "plugin", "check", plugin, None
            package = re.fullmatch(rf"{re.escape(plugin)}-({_VERSION})\.cvxp", filename, re.I)
            if package:
                return "plugin", "package", plugin, _version(package[1])
    return None


def _device_fields():
    device = request.headers.get("X-Update-Device-Id", "")
    if not is_update_device_id(device):
        return None, None
    encoded = request.headers.get("X-Update-Machine", "")
    if len(encoded) > _MAX_ENCODED_MACHINE_LENGTH:
        return device, None
    try:
        name = unquote(encoded, errors="strict")
    except UnicodeError:
        return device, None
    if not name or len(name) > MAX_MACHINE_LENGTH or not name.isprintable():
        return device, None
    return device, name.strip() or None


def register_update_request_tracking(app, ctx):
    @app.after_request
    def record_version_request(response):
        # Keep normal marketplace traffic and file downloads independent of statistics availability.
        if request.method not in {"GET", "HEAD", "POST"}:
            return response
        if request.endpoint not in _ROUTES and request.endpoint not in _LEGACY_ROUTES:
            return response
        try:
            target = _update_target()
            config = ctx.active_config
            if target is None or not config.get("access_analytics_enabled", True):
                return response
            component, kind, component_id, target_version = target
            now = datetime.now(timezone.utc)
            day = analytics_calendar_day(now, utc_offset_minutes=reporting_utc_offset_minutes(config)).isoformat()
            secret = config.get("secret_key")
            source = None
            if secret and request.remote_addr:
                source = daily_visitor_key(secret_key=secret, day=day, remote_addr="update:" + request.remote_addr)
            device, name = _device_fields()
            client_version = _version(request.headers.get("X-Client-Version"))
            status = response.status_code
            report_ip = None
            if device and client_version and component == "app" and kind == "check" and (200 <= status < 300 or status == 304):
                report_ip = normalize_update_ip(request.remote_addr)
            event = UpdateRequestEvent(
                now.isoformat(), day, source, device, name, component, component_id, kind,
                client_version, target_version, status, report_ip,
            )
            ctx.access_recorder.submit(event, db_path=ctx.active_db_path, synchronous=bool(app.testing))
        except Exception:
            app.logger.warning("Could not record an update request", exc_info=True)
        return response
