"""Workstation profiles are explicit operator assertions, not inferred ownership."""

from __future__ import annotations

import re
from datetime import date, datetime, timezone
from typing import Any

from plugin_marketplace import is_safe_plugin_id
from services.update_history import is_update_device_id, normalize_update_timestamp


def _utc(value: str) -> str:
    # Use the history writer's fixed-width UTC format, including the seventh .NET digit.
    return normalize_update_timestamp(value, field="observation")


def observation_period(at: str | None, bound_at: str | None, baseline_at: str | None,
                       *, received_at: str | None = None) -> str | None:
    """Keep older device events, but do not use them to signal a current station discrepancy."""
    if not at:
        return None
    if not bound_at:
        return "uncertain"
    try:
        timestamp = _utc(at)
        if timestamp > _utc(datetime.now(timezone.utc).isoformat()) or (received_at and timestamp > _utc(received_at)):
            return "uncertain"
        if timestamp < _utc(bound_at):
            return "before_binding"
        if baseline_at and timestamp < _utc(baseline_at):
            return "before_baseline"
        return "after"
    except (TypeError, ValueError, OverflowError):
        return "uncertain"


def field_text(value: Any, label: str, limit: int, *, optional=False, multiline=False) -> str:
    if not isinstance(value, str):
        raise ValueError(f"{label}必须是文本")
    value = value.strip()
    if not optional and not value:
        raise ValueError(f"请填写{label}")
    check = value.replace("\r", "").replace("\n", "") if multiline else value
    if len(value) > limit or not check.isprintable():
        raise ValueError(f"{label}不得超过 {limit} 字或含有控制字符")
    return value


def validate_revision(payload: dict) -> int:
    revision = payload.get("revision")
    if type(revision) is not int or not 1 <= revision < (1 << 53):
        raise ValueError("档案修订号无效，请刷新")
    return revision


def validate_profile(payload: dict, *, creating: bool) -> dict:
    allowed = {"customer", "project", "name", "deviceId", "notes"}
    if not creating:
        allowed.update({"archived", "revision"})
    if set(payload) != allowed:
        raise ValueError("请提交完整工位档案，不能包含额外字段")
    device = payload["deviceId"]
    if device is not None and not is_update_device_id(device):
        raise ValueError("请使用完整的更新设备号，未绑定时请留空")
    archived = payload.get("archived", False)
    if not isinstance(archived, bool):
        raise ValueError("归档状态无效")
    return {
        "customer": field_text(payload["customer"], "客户名称", 100),
        "project": field_text(payload["project"], "项目名称", 100),
        "name": field_text(payload["name"], "工位名称", 100),
        "deviceId": device,
        "notes": field_text(payload["notes"], "工位备注", 1000, optional=True, multiline=True),
        "archived": archived,
    }


def version_parts(value: str | None) -> tuple[int, ...] | None:
    """Use the desktop host's two to four numeric System.Version components."""
    if not value or not re.fullmatch(r"[0-9]{1,10}(?:\.[0-9]{1,10}){1,3}", value.strip()):
        return None
    parts = tuple(map(int, value.strip().split(".")))
    return parts if max(parts) <= 2147483647 else None


def validate_version(value: Any, label: str) -> str:
    version = field_text(value, label, 43)
    if not version_parts(version):
        raise ValueError(f"{label}应为 2 至 4 段数字版本号")
    return version


def validate_plugin_id(value: Any) -> str:
    plugin_id = field_text(value, "组件 ID", 128)
    if not is_safe_plugin_id(plugin_id):
        raise ValueError("请填写包清单中的组件 ID，仅允许英文、数字、下划线和连字符")
    return plugin_id


def validate_baseline(payload: dict) -> dict:
    if set(payload) != {"revision", "appVersion", "components", "templates", "acceptedOn", "notes"}:
        raise ValueError("请提交完整验收清单，不能包含额外字段")
    accepted_on = field_text(payload["acceptedOn"], "验收日期", 10)
    try:
        if date.fromisoformat(accepted_on).isoformat() != accepted_on:
            raise ValueError()
    except ValueError:
        raise ValueError("验收日期格式应为 YYYY-MM-DD") from None
    components = payload["components"]
    if not isinstance(components, list) or len(components) > 64:
        raise ValueError("每次最多登记 64 个组件")
    validated = []
    seen = set()
    for component in components:
        if (not isinstance(component, dict) or set(component) != {"kind", "id", "version"}
                or component["kind"] not in ("project", "plugin")):
            raise ValueError("每个组件须包含类型、组件 ID 和版本")
        plugin_id = validate_plugin_id(component["id"])
        if plugin_id.casefold() in seen:
            raise ValueError("组件 ID 重复")
        seen.add(plugin_id.casefold())
        validated.append({
            "kind": component["kind"], "id": plugin_id,
            "version": validate_version(component["version"], "组件版本"),
        })
    templates = payload["templates"]
    if not isinstance(templates, list) or len(templates) > 64:
        raise ValueError("每次最多登记 64 个模板标识")
    return {
        "appVersion": validate_version(payload["appVersion"], "主程序版本"),
        "components": validated,
        "templates": list(dict.fromkeys(field_text(item, "模板标识", 120) for item in templates)),
        "acceptedOn": accepted_on,
        "notes": field_text(payload["notes"], "验收备注", 1000, optional=True, multiline=True),
    }
