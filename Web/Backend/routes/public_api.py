"""
Public REST API routes — supplementary endpoints.

Routes in marketplace_api_routes.py handle /api/plugins/* and /api/packages/*.
This module handles /api/stats, /api/feedback, and analytics.
"""

from __future__ import annotations

from flask import Blueprint, jsonify, request, session

from context import MarketplaceContext
from routes.artifact_delivery import deliver_artifact
from services.artifact_delivery import ArtifactDownloadEvent


public_api = Blueprint("public_api", __name__)

_ctx: MarketplaceContext | None = None


def _get_ctx() -> MarketplaceContext:
    if _ctx is None:
        raise RuntimeError("Public API not initialized")
    return _ctx


def register_public_api(app, ctx: MarketplaceContext):
    global _ctx
    _ctx = ctx
    app.register_blueprint(public_api)


def _feedback_session_user_id() -> int | None:
    # The session hook checks the database account and login session on every API request.
    user_id = session.get("user_id")
    return user_id if session.get("user_authenticated") and type(user_id) is int and user_id > 0 else None


def _verified_feedback_owner() -> tuple[int | None, str]:
    """Return only a database-backed account identity verified for this request."""
    ctx = _get_ctx()
    request_context = ctx.request_context_factory()
    decision = ctx.auth_policy.authorize(
        request_context,
        [],
        allow_user_session=True,
        allow_basic=False,
        allow_bearer=False,
    )
    if not decision.allowed or decision.principal.auth_method != "session":
        return None, ""
    user_id = _feedback_session_user_id()
    return user_id, decision.principal.actor_id if user_id is not None else ""


def _feedback_reader_access(*, own_only: bool = False):
    """Authenticate a feedback reader and calculate its filesystem view."""
    from services.feedback_admin import can_manage_feedback, has_full_feedback_access

    ctx = _get_ctx()
    request_context = ctx.request_context_factory()
    own_only = own_only or "own" in request.args.getlist("scope")
    decision = ctx.auth_policy.authorize(
        request_context,
        [],
        allow_user_session=True,
        allow_basic=not own_only,
        allow_bearer=not own_only,
    )
    if not decision.allowed:
        if decision.reason == "password_change_required":
            return None, jsonify({
                "error": "Password change required",
                "code": "password_change_required",
                "next": "/account?password_change=required",
                "status": 403,
            }), 403
        return None, jsonify({"error": "Authentication required", "status": 401}), 401

    principal = decision.principal
    from routes.request_context import set_authenticated_request_context
    set_authenticated_request_context(request_context.with_actor(principal))
    if not own_only and has_full_feedback_access(principal, session.get("user_id")):
        return {"owner_user_id": None, "scope": "all", "can_manage": can_manage_feedback(principal)}, None, None
    if principal.auth_method == "session":
        user_id = _feedback_session_user_id()
        if user_id is None:
            return None, jsonify({"error": "Database account required", "status": 403}), 403
        return {"owner_user_id": user_id, "scope": "own", "can_manage": False}, None, None

    return None, jsonify({
        "error": "Insufficient scope",
        "code": "insufficient_scope",
        "required": ["feedback:read"],
        "status": 403,
    }), 403


@public_api.route("/api/stats", methods=["GET"])
def api_stats():
    ctx = _get_ctx()
    from download_stats import build_stats_payload
    return jsonify(build_stats_payload(ctx.get_db))


@public_api.route("/api/feedback", methods=["POST"])
def api_feedback():
    ctx = _get_ctx()
    from feedback_service import FeedbackValidationError, save_feedback
    from config_loader import MAX_FEEDBACK_FIELD_LENGTH, MAX_FEEDBACK_FILES
    from download_stats import hash_ip
    if ctx.request_context_factory().session_must_change_password:
        return jsonify({
            "error": "Password change required",
            "code": "password_change_required",
            "next": "/account?password_change=required",
            "status": 403,
        }), 403
    try:
        owner_user_id, owner_username = _verified_feedback_owner()
        result = save_feedback(
            ctx.storage, form=request.form, files=request.files,
            remote_addr=request.remote_addr,
            max_feedback_files=MAX_FEEDBACK_FILES,
            max_feedback_field_length=MAX_FEEDBACK_FIELD_LENGTH,
            sanitize_filename=ctx.sanitize_filename,
            hash_ip=hash_ip,
            owner_user_id=owner_user_id,
            owner_username=owner_username,
            header_update_device_id=request.headers.get("X-Update-Device-Id"),
        )
    except FeedbackValidationError as exc:
        return jsonify({"error": exc.message}), 400
    except OSError:
        return jsonify({"error": "Feedback storage unavailable"}), 503
    finally:
        ctx.feedback_inventory.invalidate()
    return jsonify({"feedbackId": result.feedback_id, "message": "Feedback received"}), 201


@public_api.route("/api/account/feedback/uploads", methods=["POST", "PUT"])
@public_api.post("/api/account/feedback/uploads/complete")
@public_api.route("/api/feedback/uploads", methods=["POST", "PUT"])
@public_api.route("/api/feedback/uploads/complete", methods=["POST"])
def api_feedback_upload():
    from config_loader import MAX_FEEDBACK_FIELD_LENGTH
    from download_stats import hash_ip
    from feedback_service import FeedbackValidationError, prepare_feedback_metadata
    from services.feedback_uploads import MAX_CHUNK, MAX_MANIFEST, UploadError, handle_upload

    ctx = _get_ctx()
    if ctx.request_context_factory().session_must_change_password:
        return jsonify({"error": "Password change required", "code": "password_change_required"}), 403
    owner_id, username = _verified_feedback_owner()
    account_only = request.path.startswith("/api/account/")
    if account_only and owner_id is None:
        return jsonify({"error": "请登录个人账号后再提交反馈"}), 401
    token = request.headers.get("X-Feedback-Upload", "")
    try:
        if request.method == "PUT":
            if not request.content_length or request.content_length > MAX_CHUNK:
                return jsonify({"error": "Invalid chunk size"}), 413
            raw_offset = request.headers.get("Upload-Offset", "")
            if not raw_offset.isascii() or not raw_offset.isdecimal() or len(raw_offset) > 20:
                raise FeedbackValidationError("Invalid upload offset")
            data = request.get_data(cache=False)
            if len(data) != request.content_length:
                raise FeedbackValidationError("Incomplete chunk")
            result = handle_upload(ctx.storage, token, owner_id, offset=int(raw_offset), data=data)
        elif request.path.endswith("/complete"):
            result = handle_upload(ctx.storage, token, owner_id)
        else:
            if not request.content_length or request.content_length > MAX_MANIFEST:
                return jsonify({"error": "Invalid manifest size"}), 413
            manifest = request.get_json(silent=True)
            if not isinstance(manifest, dict) or any(
                not isinstance(value, str) for key, value in manifest.items() if key != "files"
            ):
                raise FeedbackValidationError("Invalid feedback manifest")
            metadata = prepare_feedback_metadata(
                form=manifest, remote_addr=request.remote_addr, max_feedback_field_length=MAX_FEEDBACK_FIELD_LENGTH,
                hash_ip=hash_ip, owner_user_id=owner_id, owner_username=username,
                header_update_device_id=request.headers.get("X-Update-Device-Id"),
            )
            result = handle_upload(ctx.storage, token, owner_id, manifest=manifest, metadata=metadata,
                                   require_existing=request.headers.get("X-Feedback-Require-Existing") == "1",
                                   allow_text_only=account_only,
                                   sanitize_filename=ctx.sanitize_filename)
    except FeedbackValidationError as exc:
        return jsonify({"error": exc.message}), 400
    except UploadError as exc:
        return jsonify({"error": str(exc)}), exc.status
    except OSError:
        return jsonify({"error": "Feedback storage unavailable"}), 503
    if result["complete"]:
        ctx.feedback_inventory.invalidate()
    return jsonify(result), 201 if result["complete"] else 200, {"Cache-Control": "no-store"}


@public_api.route("/api/account/feedback-devices", methods=["GET"])
def api_account_feedback_devices():
    from services.feedback_admin import query_account_feedback_devices

    access, error_response, status_code = _feedback_reader_access(own_only=True)
    if error_response is not None:
        return error_response, status_code
    ctx = _get_ctx()
    try:
        result = query_account_feedback_devices(
            ctx.storage,
            inventory_index=ctx.feedback_inventory,
            owner_user_id=access["owner_user_id"],
            limit=int(request.args.get("limit", 20)),
            offset=int(request.args.get("offset", 0)),
        )
    except ValueError as exc:
        return jsonify({"error": str(exc)}), 400
    except OSError:
        return jsonify({"error": "Feedback storage unavailable"}), 503
    return jsonify(result), 200, {"Cache-Control": "no-store"}


@public_api.route("/api/feedback", methods=["GET"])
def api_feedback_inbox():
    from services.feedback_admin import FeedbackDeviceFilterForbidden, query_feedback

    access, error_response, status_code = _feedback_reader_access()
    if error_response is not None:
        return error_response, status_code
    view = request.args.get("view")
    if view == "selection" and not access["can_manage"]:
        return jsonify({"error": "Feedback management required", "code": "insufficient_scope",
                        "required": ["feedback:manage"], "status": 403}), 403
    try:
        limit = int(request.args.get("limit", 20))
        offset = int(request.args.get("offset", 0))
        result = query_feedback(
            _get_ctx().storage,
            inventory_index=_get_ctx().feedback_inventory,
            status=request.args.get("status", "").strip() or None,
            query=request.args.get("query", "").strip() or None,
            limit=limit,
            offset=offset,
            owner_user_id=access["owner_user_id"],
            machine=request.args.get("machine", "").strip() or None,
            device_id=request.args.get("device_id"),
            legacy_machine=request.args.get("legacy_machine"),
            app_version=request.args.get("app_version", "").strip() or None,
            created_from=request.args.get("created_from", "").strip() or None,
            created_to=request.args.get("created_to", "").strip() or None,
            view=view if view in ("summary", "selection") else "page",
            full_text=request.args.get("search") == "full",
        )
    except FeedbackDeviceFilterForbidden as exc:
        return jsonify({"error": str(exc), "code": "insufficient_scope", "required": ["feedback:read"], "status": 403}), 403
    except OSError:
        return jsonify({"error": "暂时无法读取反馈目录，请稍后重试"}), 503
    except ValueError as exc:
        return jsonify({"error": str(exc)}), 400
    if view != "selection":
        result["access"] = {"scope": access["scope"], "can_manage": access["can_manage"]}
    return jsonify(result), 200, {"Cache-Control": "no-store"}


@public_api.route("/api/feedback/<feedback_id>", methods=["GET"])
def api_feedback_detail(feedback_id: str):
    from services.feedback_admin import get_feedback_detail

    access, error_response, status_code = _feedback_reader_access()
    if error_response is not None:
        return error_response, status_code
    try:
        result = get_feedback_detail(
            _get_ctx().storage,
            feedback_id,
            owner_user_id=access["owner_user_id"],
            include_hashes=request.args.get("include_hashes") != "false",
        )
    except FileNotFoundError:
        return jsonify({"error": "Feedback not found"}), 404
    result["access"] = {"scope": access["scope"], "can_manage": access["can_manage"]}
    return jsonify(result), 200, {"Cache-Control": "no-store"}


@public_api.route("/api/feedback/<feedback_id>/attachments/<path:filename>", methods=["GET"])
def api_feedback_attachment(feedback_id: str, filename: str):
    from services.feedback_admin import resolve_feedback_attachment

    access, error_response, status_code = _feedback_reader_access()
    if error_response is not None:
        return error_response, status_code
    ctx = _get_ctx()
    try:
        target = resolve_feedback_attachment(
            ctx.storage,
            feedback_id,
            filename,
            owner_user_id=access["owner_user_id"],
        )
    except FileNotFoundError:
        return jsonify({"error": "Attachment not found"}), 404
    principal = ctx.request_context_factory().actor
    ctx.cache.write_audit(
        actor_type=principal.actor_type,
        actor_id=principal.actor_id,
        action="feedback_attachment_download",
        target_type="feedback",
        target_id=feedback_id,
        detail=f"attachment={target.name}",
        ip=request.remote_addr or "",
        user_agent=request.headers.get("User-Agent", "")[:200],
    )
    response = deliver_artifact(
        ctx.artifact_delivery,
        target,
        request_method=request.method,
        event=ArtifactDownloadEvent(
            artifact_type="feedback",
            artifact_id=feedback_id,
            relative_path=target.relative_to(ctx.storage).as_posix(),
        ),
        as_attachment=True,
        download_name=f"{feedback_id}__{target.name}",
    )
    if access["scope"] == "own":
        response.headers["Cache-Control"] = "no-store"
    return response


@public_api.route("/api/v1/analytics/events", methods=["POST"])
def api_web_experience_event():
    """Queue one aggregate-only SPA page-view or Web Vital event."""
    ctx = _get_ctx()
    if request.content_length is not None and request.content_length > 4096:
        return jsonify({"error": "Analytics payload too large"}), 413

    from services.access_analytics import (
        build_web_experience_event,
        reporting_utc_offset_minutes,
    )

    try:
        config = ctx.active_config
        event = build_web_experience_event(
            request.get_json(silent=True),
            secret_key=str(config.get("secret_key", "")),
            remote_addr=request.remote_addr,
            user_agent=request.headers.get("User-Agent", ""),
            utc_offset_minutes=reporting_utc_offset_minutes(config),
        )
    except ValueError as exc:
        return jsonify({"error": str(exc)}), 400

    if event is None:
        return jsonify({"accepted": True, "recorded": False}), 202
    accepted = ctx.access_recorder.submit(event, db_path=ctx.active_db_path)
    if not accepted:
        return jsonify({"error": "Analytics recorder is busy"}), 503
    return jsonify({"accepted": True, "recorded": True}), 202
