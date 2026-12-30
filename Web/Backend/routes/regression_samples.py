"""Internal regression register. Feedback ownership alone never grants sample access."""
from __future__ import annotations

import json
import re
import sqlite3
from functools import wraps

from flask import jsonify, request
from werkzeug.exceptions import RequestEntityTooLarge

from db.repositories.regression_samples import SampleConflict, sample_history, save_sample, search_samples
from routes.request_context import current_request_context
from services.feedback_admin import can_manage_feedback, get_feedback_detail
from services.regression_samples import parse_change, parse_page, parse_query


def _params() -> dict[str, str]:
    if any(len(values) != 1 for _, values in request.args.lists()):
        raise ValueError("请勿重复指定筛选条件。")
    return request.args.to_dict()


def _respond(handler):
    @wraps(handler)
    def wrapped(**params):
        headers = {"Cache-Control": "no-store"}
        try:
            if "sample_id" in params and not re.fullmatch("[0-9a-f]{32}", params["sample_id"]):
                raise LookupError("未找到样本。")
            if request.method in {"POST", "PUT"}:
                if request.args:
                    raise ValueError("保存操作不接受查询参数。")
                if not request.is_json:
                    raise ValueError("请提交 JSON 对象。")
                body = request.stream.read(65537)
                if len(body) > 65536:
                    raise RequestEntityTooLarge()
                try:
                    params["body"] = json.loads(body)
                except (UnicodeError, ValueError, RecursionError):
                    raise ValueError("样本内容无效。") from None
            payload = handler(**params)
            return jsonify(payload), 200, headers
        except RequestEntityTooLarge:
            return jsonify(error="样本记录超过 64 KiB。"), 413, headers
        except SampleConflict as exc:
            return jsonify(error=str(exc), code="sample_conflict"), 409, headers
        except FileNotFoundError:
            return jsonify(error="未找到唯一的原始反馈。"), 404, headers
        except LookupError:
            return jsonify(error="未找到样本。"), 404, headers
        except ValueError as exc:
            return jsonify(error=str(exc)), 400, headers
        except (sqlite3.Error, OSError):
            return jsonify(error="暂时无法读取或保存样本，请刷新后重试。"), 503, headers
    return wrapped


def register_regression_routes(blueprint, get_ctx):
    @blueprint.get("/regression-samples")
    @_respond
    def regression_samples():
        context = current_request_context()
        data = search_samples(get_ctx().cache, parse_query(_params()))
        return {**data, "canManage": can_manage_feedback(context.actor)}

    @blueprint.get("/regression-samples/<sample_id>/history")
    @_respond
    def regression_history(sample_id: str):
        params = _params()
        if params.keys() - {"limit", "offset"}:
            raise ValueError("未知的分页参数。")
        return sample_history(get_ctx().cache, sample_id, *parse_page(params))

    @blueprint.post("/regression-samples")
    @_respond
    def create_regression_sample(body):
        change = parse_change(body, create=True)
        ctx = get_ctx()
        get_feedback_detail(ctx.storage_getter(), change["feedbackId"], include_hashes=False)
        return save_sample(ctx.cache, current_request_context(), change)

    @blueprint.put("/regression-samples/<sample_id>")
    @_respond
    def edit_regression_sample(sample_id: str, body):
        change = parse_change(body)
        return save_sample(get_ctx().cache, current_request_context(), change, sample_id=sample_id)

    @blueprint.post("/regression-samples/<sample_id>/results")
    @_respond
    def record_regression_result(sample_id: str, body):
        change = parse_change(body, result=True)
        return save_sample(get_ctx().cache, current_request_context(), change, sample_id=sample_id)
