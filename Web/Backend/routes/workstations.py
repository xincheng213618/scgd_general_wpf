"""Private, permission-scoped workstation records and read-only release previews."""

from __future__ import annotations

import json
import re
import sqlite3
from functools import wraps

from flask import Blueprint, jsonify, request

from db.repositories.workstation_catalog import preview_catalog, preview_inputs
from db.repositories.workstations import (
    WorkstationConflict, WorkstationNotFound, accept_baseline, list_stations, needs_device_confirmation,
    save_profile, station_detail,
)
from routes.request_context import current_request_context
from services.update_history import is_update_device_id
from services.workstation_impact import ReleasePreview, evaluate_release
from services.workstations import field_text, validate_baseline, validate_plugin_id, validate_profile, validate_revision


_LIST_ARGS = {"query", "customer", "project", "page", "pageSize"}
_MAX_PAYLOAD = 128 * 1024


def _validate_id(station_id: str) -> str:
    if not re.fullmatch("[0-9a-f]{32}", station_id):
        raise ValueError("工位编号无效")
    return station_id


def _filters() -> dict:
    q = request.args
    if q.get("archived", "false") not in ("true", "false"):
        raise ValueError("归档筛选无效")
    device_id = q.get("deviceId")
    if device_id is not None and not is_update_device_id(device_id):
        raise ValueError("设备号无效")
    return {
        "customer": field_text(q.get("customer", ""), "客户名称", 100, optional=True),
        "project": field_text(q.get("project", ""), "项目名称", 100, optional=True),
        "query": field_text(q.get("query", ""), "搜索词", 120, optional=True).casefold(),
        "deviceId": device_id,
        "archived": q.get("archived") == "true",
        "id": _validate_id(q["id"]) if "id" in q else None,
    }


def _pagination(default: int, maximum: int) -> dict:
    try:
        page = int(request.args.get("page", 1))
        page_size = int(request.args.get("pageSize", default))
        if not (1 <= page <= 1_000_000 and 1 <= page_size <= maximum):
            raise ValueError()
    except ValueError:
        raise ValueError(f"页码或每页数量无效，每页最多 {maximum} 条") from None
    return {"page": page, "page_size": page_size}


def _payload() -> dict:
    if not request.is_json:
        raise ValueError("请使用 JSON 提交工位资料")
    raw = request.stream.read(_MAX_PAYLOAD + 1)
    if len(raw) > _MAX_PAYLOAD:
        raise ValueError("工位资料超过大小限制")
    try:
        payload = json.loads(raw.decode("utf-8"))
    except (ValueError, RecursionError):
        raise ValueError("工位资料不是有效 JSON") from None
    if not isinstance(payload, dict):
        raise ValueError("请提交工位资料对象")
    return payload


def _endpoint(*, allowed=(), status=200):
    def decorate(function):
        @wraps(function)
        def handle(**kwargs):
            try:
                if any(key not in allowed or len(request.args.getlist(key)) != 1 for key in request.args):
                    raise ValueError("查询参数未知或重复")
                result = function(**kwargs)
            except (WorkstationNotFound, WorkstationConflict, ValueError) as exc:
                code = 404 if isinstance(exc, WorkstationNotFound) else 409 if isinstance(exc, WorkstationConflict) else 400
                return jsonify({"error": str(exc)}), code, {"Cache-Control": "no-store"}
            except (OSError, sqlite3.Error):
                return jsonify({"error": "暂时无法访问工位或关联数据，请稍后重试"}), 503, {"Cache-Control": "no-store"}
            return jsonify(result), status, {"Cache-Control": "no-store"}
        return handle
    return decorate


def _audit(ctx, result: dict) -> dict:
    if result["action"] != "unchanged":
        auth = current_request_context()
        ctx.cache.write_audit(
            actor_type=auth.actor.actor_type, actor_id=auth.actor.actor_id,
            action="workstation_" + result["action"], target_type="workstation", target_id=result["id"],
            detail=f"revision={result['revision']}", ip=auth.remote_addr or "", user_agent=auth.user_agent[:200],
        )
    return result


def register_workstation_routes(blueprint: Blueprint, get_ctx):
    @blueprint.get("/workstations")
    @_endpoint(allowed=_LIST_ARGS | {"archived", "deviceId"})
    def workstations():
        return list_stations(get_ctx().cache, _filters(), **_pagination(20, 50))

    @blueprint.get("/workstations/<station_id>")
    @_endpoint(allowed={"page", "pageSize"})
    def workstation_detail(station_id: str):
        return station_detail(get_ctx().cache, _validate_id(station_id), **_pagination(5, 10))

    def save(station_id=None):
        ctx = get_ctx()
        payload = _payload()
        profile = validate_profile(payload, creating=station_id is None)
        revision = validate_revision(payload) if station_id else 0
        device = profile["deviceId"]
        if device and not profile["archived"] and needs_device_confirmation(ctx.cache, station_id, device):
            inventory = ctx.feedback_inventory.snapshot(ctx.storage_getter(), require_available=True)
            if device not in inventory.devices:
                raise ValueError("设备号尚无更新或反馈记录，请核对设备，或先不绑定")
        return _audit(ctx, save_profile(ctx.cache, current_request_context().actor, profile,
                                        station_id=station_id, revision=revision))

    @blueprint.post("/workstations")
    @_endpoint(status=201)
    def create_workstation():
        return save()

    @blueprint.put("/workstations/<station_id>")
    @_endpoint()
    def edit_workstation(station_id: str):
        return save(_validate_id(station_id))

    @blueprint.post("/workstations/<station_id>/baselines")
    @_endpoint(status=201)
    def accept_workstation(station_id: str):
        ctx = get_ctx()
        payload = _payload()
        return _audit(ctx, accept_baseline(ctx.cache, current_request_context().actor, _validate_id(station_id),
                                           validate_revision(payload), validate_baseline(payload)))

    @blueprint.get("/workstations/catalog")
    @_endpoint(allowed={"componentId", "query"})
    def workstation_catalog():
        ctx = get_ctx()
        component = validate_plugin_id(request.args["componentId"]) if "componentId" in request.args else ""
        query = field_text(request.args.get("query", ""), "组件搜索词", 128, optional=True)
        return preview_catalog(ctx.cache, ctx.storage_getter(), component, query)

    @blueprint.get("/workstations/impact")
    @_endpoint(allowed=_LIST_ARGS | {"id", "componentId", "hostVersion", "currentVersion", "targetVersion",
                                     "planned", "minimumHost"})
    def workstation_impact():
        ctx = get_ctx()
        plan = ReleasePreview.parse(request.args)
        scope, catalog = preview_inputs(ctx.cache, ctx.storage_getter(), _filters(), plan.component, **_pagination(5, 10))
        return evaluate_release(scope, catalog, plan)
