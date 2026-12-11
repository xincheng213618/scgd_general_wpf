"""Desktop update download and installation reports."""

from __future__ import annotations

from flask import Blueprint, jsonify, request
from werkzeug.exceptions import RequestEntityTooLarge

from db.repositories.update_history import SqliteUpdateHistoryRepository, UpdateHistoryConflict
from services.update_history import (
    InstalledUpdateSubmission, normalize_update_ip, parse_installed_update_submission, parse_update_submission,
    submission_source_id, update_device_id,
)


UPDATE_HISTORY_PATH = "/api/app/update-history"
MAX_UPDATE_HISTORY_BYTES = 100 * 1024


def register_update_history_routes(app, ctx):
    blueprint = Blueprint("update_history", __name__)
    history = SqliteUpdateHistoryRepository(ctx.get_db)

    @blueprint.post(UPDATE_HISTORY_PATH)
    def submit_update_history():
        device_key = request.headers.get("X-Update-Device-Key", "")
        device_id = update_device_id(device_key)
        if device_id is None:
            return jsonify({"error": "Device key required", "code": "device_key_required"}), 401

        retry = history.charge_submission(device_id, submission_source_id(request.remote_addr, app.secret_key))
        if retry:
            return jsonify({"error": "Too many update reports", "code": "rate_limited"}), 429, {
                "Retry-After": str(retry),
            }

        try:
            if request.content_length is not None and request.content_length > MAX_UPDATE_HISTORY_BYTES:
                raise RequestEntityTooLarge()
            if len(request.get_data(cache=True)) > MAX_UPDATE_HISTORY_BYTES:
                raise RequestEntityTooLarge()
            try:
                payload = request.get_json(silent=True)
            except RecursionError:
                payload = None
            if isinstance(payload, dict) and payload.get("kind") == "installed":
                submission = parse_installed_update_submission(payload)
                parts = submission.components
            else:
                submission = parse_update_submission(payload)
                parts = submission.events
            if device_key in submission.machine_name.lower() or any(
                device_key in field.lower() for event in parts for field in event if field is not None
            ):
                raise ValueError("Device key is only allowed in its request header")
        except RequestEntityTooLarge:
            return jsonify({"error": "Update report payload is too large", "code": "request_too_large"}), 413
        except ValueError as exc:
            return jsonify({"error": str(exc), "code": "invalid_update_history"}), 400
        try:
            if isinstance(submission, InstalledUpdateSubmission):
                history.submit_install(device_id, submission, report_ip=normalize_update_ip(request.remote_addr))
            else:
                history.submit(device_id, submission)
        except UpdateHistoryConflict:
            return jsonify({"error": "Report conflicts with prior update history", "code": "event_conflict"}), 409
        return jsonify({"accepted": len(parts)}), 200

    app.register_blueprint(blueprint)
