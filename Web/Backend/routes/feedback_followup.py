"""Internal cross-link between a feedback report and its original update identity."""

from __future__ import annotations

import json
import sqlite3
from datetime import datetime, timezone
from functools import wraps

from flask import jsonify, request
from werkzeug.exceptions import RequestEntityTooLarge

from routes.request_context import current_request_context
from services.access_analytics import parse_bounded_int
from services.feedback_admin import (
    FeedbackHandlingConflict, feedback_followup_record, feedback_followup_rows, record_feedback_retest,
)
from services.feedback_followup import FOLLOWUP_GROUPS, RELEASE_STATES, followup_detail, followup_list, require_target


def _respond(handler):
    @wraps(handler)
    def wrapped(**params):
        headers = {"Cache-Control": "no-store"}
        try:
            return jsonify(handler(**params)), 200, headers
        except FeedbackHandlingConflict:
            return jsonify(error="处理记录、复测记录或设备信息已变化，请核对最新内容后再提交。"), 409, headers
        except FileNotFoundError:
            return jsonify(error="找不到唯一的反馈记录。"), 404, headers
        except RequestEntityTooLarge:
            return jsonify(error="复测记录过大。"), 413, headers
        except ValueError as exc:
            return jsonify(error=str(exc)), 400, headers
        except (OSError, sqlite3.Error):
            return jsonify(error="无法读取或保存回访信息，请核对反馈目录、管理记录和更新历史后重试。"), 503, headers
    return wrapped


def _target(*extra: str) -> str | None:
    if any(key not in ("target", *extra) or len(values) != 1 for key, values in request.args.lists()):
        raise ValueError("请勿使用未知或重复的筛选条件。")
    return require_target(request.args["target"]) if "target" in request.args else None


def register_feedback_followup_routes(admin_api, get_ctx):
    @admin_api.get("/feedback/<feedback_id>/followup")
    @_respond
    def feedback_followup(feedback_id):
        ctx = get_ctx()
        target = _target()
        record = feedback_followup_record(ctx.storage_getter(), feedback_id)
        return followup_detail(record, target, get_db=ctx.cache.get_read_db,
                               now=datetime.now(timezone.utc), config=ctx.config_getter())

    @admin_api.get("/feedback-followups")
    @_respond
    def feedback_followup_list():
        ctx = get_ctx()
        summary = "summary" in request.args
        if summary and request.args["summary"] != "1":
            raise ValueError("摘要仅支持 summary=1。")
        target = _target("summary") if summary else _target("group", "state", "limit", "offset")
        group = request.args.get("group", "all")
        state = request.args.get("state")
        if group not in FOLLOWUP_GROUPS or (state is not None and state not in RELEASE_STATES):
            raise ValueError("不支持的回访筛选条件。")
        limit = parse_bounded_int(request.args.get("limit"), name="limit", default=20, minimum=1, maximum=100)
        offset = parse_bounded_int(request.args.get("offset"), name="offset", default=0, minimum=0, maximum=2_147_483_647)
        rows = feedback_followup_rows(ctx.storage_getter(), ctx.feedback_inventory, summary=summary)
        return followup_list(rows, target, group=group, state=state, limit=limit, offset=offset, get_db=ctx.cache.get_read_db,
                             now=datetime.now(timezone.utc), config=ctx.config_getter(), summary=summary)

    @admin_api.put("/feedback/<feedback_id>/followup")
    @_respond
    def save_feedback_followup(feedback_id):
        if request.args or not request.is_json:
            raise ValueError("请通过 JSON 提交复测记录，不接受查询参数。")
        body = request.stream.read(16_385)
        if len(body) > 16_384:
            raise RequestEntityTooLarge()
        try:
            payload = json.loads(body)
        except (ValueError, RecursionError):
            raise ValueError("复测记录格式无效。") from None

        ctx = get_ctx()
        actor = current_request_context().actor
        try:
            result = record_feedback_retest(ctx.storage_getter(), feedback_id, payload, actor=actor)
        finally:
            if ctx.feedback_inventory is not None:
                ctx.feedback_inventory.invalidate()
        ctx.cache.write_audit(actor_type=actor.actor_type, actor_id=actor.actor_id,
                              action="feedback_retest", target_type="feedback", target_id=feedback_id,
                              detail=f"retest revision: {result['entry']['revision']}",
                              ip=request.remote_addr or "", user_agent=request.headers.get("User-Agent", "")[:200])
        return result
