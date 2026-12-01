"""
CVWindowsService routes for ColorVision Marketplace.

Handles /api/tool/cvwindowsservice/* for the React Web frontend.
"""

from __future__ import annotations

from flask import Blueprint, current_app, jsonify, request
from routes.artifact_delivery import deliver_artifact
from routes.browser_auth import apply_basic_auth_challenge
from routes.request_context import current_request_context, set_authenticated_request_context
from services.artifact_delivery import ArtifactDownloadEvent
from services.cvws_catalog import (
    CVWSCatalog, CVWSCatalogUnavailable, read_cvws_catalog, read_cvws_download_filename, read_cvws_latest_version,
)
from storage_paths import resolve_storage_file

cvws_api = Blueprint("cvws_api", __name__)

_ctx = None


def register_cvws_api(app, ctx):
    global _ctx
    _ctx = ctx
    app.register_blueprint(cvws_api)


def _get_storage():
    return _ctx.storage


def _get_cvws_catalog() -> CVWSCatalog:
    catalog = read_cvws_catalog(_ctx.cache, _get_storage())
    if catalog is None:
        raise CVWSCatalogUnavailable("CVWindowsService catalog has not been initialized")
    return catalog


def _releases_payload(catalog: CVWSCatalog):
    packages = [
        {
            "fileName": package.file_name,
            "version": package.version,
            "suffix": package.suffix,
            "size": package.size,
            "sizeText": _ctx.human_size(package.size),
            "modified": package.modified,
            "modifiedDisplay": package.modified_display,
            "downloadUrl": f"/download/Tool/CVWindowsService/{package.file_name}",
        }
        for package in catalog.packages
    ]
    return {"latestVersion": catalog.latest_version, "packages": packages, "count": len(packages)}


@cvws_api.errorhandler(CVWSCatalogUnavailable)
def _cvws_catalog_unavailable(_error):
    return jsonify({"error": "CVWindowsService catalog is temporarily unavailable"}), 503, {
        "Cache-Control": "no-store", "Retry-After": "5",
    }


def _json_auth_error():
    response = jsonify({"error": "Authentication required", "status": 401})
    response.status_code = 401
    return apply_basic_auth_challenge(response, "ColorVision Marketplace")


def _cvws_publish_auth_error():
    request_context = current_request_context()
    required_scopes = ["release:publish"]
    decision = _ctx.auth_policy.authorize(
        request_context,
        required_scopes,
        allow_user_session=True,
    )
    if decision.allowed:
        set_authenticated_request_context(request_context.with_actor(decision.principal))
        return None
    if decision.reason == "password_change_required":
        return jsonify({
            "error": "Password change required",
            "code": "password_change_required",
            "next": "/account?password_change=required",
            "status": 403,
        }), 403
    if decision.forbidden:
        return jsonify({
            "error": "Insufficient scope",
            "code": "insufficient_scope",
            "required": required_scopes,
            "status": 403,
        }), 403
    return _json_auth_error()


@cvws_api.route("/api/tool/cvwindowsservice/latest-version")
def api_cvwindowsservice_latest_version():
    version = read_cvws_latest_version(_ctx.cache, _get_storage())
    if not version:
        return jsonify({"error": "LATEST_RELEASE not found"}), 404
    return jsonify({"version": version})


@cvws_api.route("/api/tool/cvwindowsservice/releases")
def api_cvwindowsservice_releases():
    return jsonify(_releases_payload(_get_cvws_catalog()))


@cvws_api.route("/api/tool/cvwindowsservice/context")
def api_cvwindowsservice_context():
    payload = _releases_payload(_get_cvws_catalog())
    return jsonify({
        "latest_version": payload["latestVersion"], "packages": payload["packages"], "package_count": payload["count"],
        "tool_dir_display": "Tool/CVWindowsService", "message": None, "error": None, "result": None,
    })


@cvws_api.route("/api/tool/cvwindowsservice/download/<version>")
def api_cvwindowsservice_download(version):
    if not _ctx.is_safe_version(version):
        return jsonify({"error": "Invalid version format"}), 400
    storage = _get_storage()
    filename = read_cvws_download_filename(_ctx.cache, storage, version)
    if filename is None:
        return jsonify({"error": f"Package for version {version} not found"}), 404
    relative_path = f"Tool/CVWindowsService/{filename}"
    target = resolve_storage_file(storage, relative_path)
    return deliver_artifact(
        _ctx.artifact_delivery,
        target,
        request_method=request.method,
        event=ArtifactDownloadEvent(
            artifact_type="tool",
            artifact_id="CVWindowsService",
            version=version,
            relative_path=relative_path,
        ),
    )


@cvws_api.route("/api/tool/cvwindowsservice/publish", methods=["POST"])
def api_cvwindowsservice_publish():
    auth_error = _cvws_publish_auth_error()
    if auth_error is not None:
        return auth_error

    from cvwindowsservice_publish import (
        CVWSRollbackError, infer_version_from_filename, is_official_filename, publish_cvws_package,
        validate_version as validate_cvws_version,
    )
    from services.artifact_index import ToolCatalogUnavailable, require_tool_catalog_refresh
    from storage_uploads import UploadWorkflowError
    storage = _get_storage()

    file = request.files.get("package")
    version = request.form.get("version", "").strip()
    set_latest = request.form.get("set_latest", "true").lower() in ("1", "true", "yes", "on")

    if not file or not getattr(file, "filename", ""):
        return jsonify({"error": "请选择要上传的文件"}), 400
    if not file.filename.lower().endswith(".zip"):
        return jsonify({"error": "只允许上传 .zip 文件"}), 400
    filename_version = infer_version_from_filename(file.filename)
    if not version:
        version = filename_version or ""
    if not version:
        err = "无法从文件名解析版本号" if is_official_filename(file.filename) else "文件名不符合规则"
        return jsonify({"error": err}), 400
    if not validate_cvws_version(version):
        return jsonify({"error": f"版本号格式不正确: {version}"}), 400
    if filename_version is not None and filename_version != version:
        return jsonify({"error": "上传文件名中的版本与填写的版本不一致。"}), 400

    try:
        result, catalog = require_tool_catalog_refresh(
            _ctx.cache, storage,
            publish_cvws_package(
                file, storage, version, set_latest=set_latest,
                original_filename=file.filename if is_official_filename(file.filename) else None,
            ),
            register_cvws=True,
        )
    except ToolCatalogUnavailable:
        current_app.logger.warning("Unable to register the published CVWindowsService package", exc_info=True)
        return jsonify({"error": "工具目录暂时不可用，请稍后重试。", "retryable": True}), 503, {
            "Cache-Control": "no-store", "Retry-After": "5",
        }
    except CVWSRollbackError:
        current_app.logger.error("Unable to roll back CVWindowsService publication", exc_info=True)
        return jsonify({"error": "发布失败，无法恢复先前文件。", "retryable": False}), 500
    except UploadWorkflowError as exc:
        return jsonify({"error": exc.message}), exc.status_code
    except OSError as exc:
        return jsonify({"error": f"保存文件失败: {exc}"}), 500

    _ctx.cache.invalidate_cache_prefix("cvws_releases:")
    _ctx.cache.invalidate_cache_prefix("home_tool_preview:")
    _ctx.cache.invalidate_cache_prefix("storage_overview:")

    latest_now = result.latest_version
    msg = f"上传成功: {result.saved_filename} (版本 {result.version})"
    if set_latest:
        msg += f"，已更新 LATEST_RELEASE → {latest_now}"

    return jsonify({
        "message": msg,
        "latestVersion": latest_now,
        "result": {
            "savedFilename": result.saved_filename,
            "version": result.version,
            "isLatest": set_latest,
        },
        "releases": _releases_payload(catalog),
    }), 201
