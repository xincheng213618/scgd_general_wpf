"""Validate operator-supplied references. A reference is never opened as a file or URL."""
from __future__ import annotations

from dataclasses import dataclass
from typing import Any

OUTCOMES = ("pass", "fail", "blocked")


@dataclass(frozen=True)
class SampleQuery:
    feedback_id: str
    algorithm: str
    text: str
    target: str
    outcome: str
    archived: bool
    limit: int
    offset: int


def _text(raw: Any, limit: int, *, optional: bool = False, multiline: bool = False) -> str:
    if not isinstance(raw, str):
        raise ValueError("请填写文本。")
    value = raw.replace("\r\n", "\n").strip()
    if not value and not optional:
        raise ValueError("必填内容不能为空。")
    if len(value) > limit or any(not ch.isprintable() and not (multiline and ch in "\n\t") for ch in value):
        raise ValueError(f"请检查控制字符或长度限制（最多 {limit} 字符）。")
    return value


def parse_page(params: dict[str, str]) -> tuple[int, int]:
    limit = params.get("limit", "10")
    offset = params.get("offset", "0")
    if not (limit.isascii() and limit.isdigit() and len(limit) <= 2 and 1 <= int(limit) <= 25
            and offset.isascii() and offset.isdigit() and len(offset) <= 9):
        raise ValueError("分页参数无效。")
    return int(limit), int(offset)


def parse_query(params: dict[str, str]) -> SampleQuery:
    if params.keys() - {"feedbackId", "algorithm", "query", "target", "outcome", "archived", "limit", "offset"}:
        raise ValueError("未知样本筛选条件。")
    archived, outcome = params.get("archived", "false"), params.get("outcome", "")
    if archived not in ("true", "false") or outcome not in ("", "pending", *OUTCOMES):
        raise ValueError("样本状态无效。")
    return SampleQuery(
        _text(params.get("feedbackId", ""), 255, optional=True),
        _text(params.get("algorithm", ""), 80, optional=True),
        _text(params.get("query", ""), 200, optional=True),
        _text(params.get("target", ""), 100, optional=True),
        outcome, archived == "true", *parse_page(params),
    )


def parse_change(payload: Any, *, create: bool = False, result: bool = False) -> dict[str, Any]:
    if not isinstance(payload, dict):
        raise ValueError("样本内容无效。")
    change = {}
    if create:
        change["feedbackId"] = _text(payload.get("feedbackId"), 255)
    else:
        revision = payload.get("revision")
        if type(revision) is not int or not 1 <= revision < 2**63:
            raise ValueError("请刷新后再提交。")
        change["revision"] = revision

    if result:
        outcome = payload.get("outcome")
        if outcome not in OUTCOMES:
            raise ValueError("请选择回归结果。")
        change.update(testedVersion=_text(payload.get("testedVersion"), 100), outcome=outcome,
                      observed=_text(payload.get("observed", ""), 1200, multiline=True, optional=outcome == "pass"))
    elif not create and "archived" in payload:
        if type(payload["archived"]) is not bool:
            raise ValueError("归档状态无效。")
        change["archived"] = payload["archived"]
    else:
        change.update(algorithm=_text(payload.get("algorithm"), 80),
                      sampleRef=_text(payload.get("sampleRef"), 160),
                      expected=_text(payload.get("expected"), 1200, multiline=True),
                      fixedVersion=_text(payload.get("fixedVersion", ""), 100, optional=True))
    if payload.keys() - change.keys():
        raise ValueError("含有未知字段。")
    return change
