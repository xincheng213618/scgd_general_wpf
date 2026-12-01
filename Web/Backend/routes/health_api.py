"""
Health and readiness API routes for ColorVision Marketplace.
"""

from __future__ import annotations

from flask import Blueprint, jsonify, request

health_api = Blueprint("health_api", __name__)

_ctx = None


def register_health_api(app, ctx):
    global _ctx
    _ctx = ctx
    app.register_blueprint(health_api)


@health_api.route("/api/health", methods=["GET"])
def api_health():
    from runtime_health import build_health_payload
    return jsonify(build_health_payload(
        storage=_ctx.storage, db_path=_ctx.active_db_path, config=_ctx.active_config,
    ))


@health_api.route("/api/ready", methods=["GET"])
def api_ready():
    from runtime_health import build_public_ready_payload, build_ready_payload

    scope = request.args.get("scope")
    if scope == "public":
        payload = build_public_ready_payload(_ctx.cache, _ctx.storage)
        headers = {"Cache-Control": "no-store"}
        if not payload["ready"]:
            headers["Retry-After"] = "5"
        return jsonify(payload), (200 if payload["ready"] else 503), headers
    if scope not in (None, "upload"):
        return jsonify({"error": "Invalid readiness scope"}), 400

    payload = build_ready_payload(
        storage=_ctx.storage, db_path=_ctx.active_db_path, config=_ctx.active_config,
        get_db=_ctx.get_db, get_upload_auth=_ctx.get_upload_auth,
        cache_manager=_ctx.cache,
    )
    if scope == "upload":
        payload["scope"] = "upload"
    return jsonify(payload), (200 if payload["ready"] else 503)
