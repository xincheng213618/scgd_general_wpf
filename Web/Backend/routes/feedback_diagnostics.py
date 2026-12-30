"""Privileged on-demand analysis of a single feedback ZIP or a same-device pair."""
from __future__ import annotations

import re
from datetime import datetime

from flask import Blueprint, jsonify, request

from routes.request_context import current_request_context
from services.feedback_diagnostics import AnalysisBusy, analyze_feedback
from services.feedback_preview import PreviewError

_TIMES = ("before_start", "before_end", "after_start", "after_end")
_ARGS = {"filename", "baseline_id", "baseline_filename", "condition", "page", *_TIMES}


def _options() -> dict:
    args = request.args
    if (not args.get("filename") or set(args) - _ARGS
            or any(not value or len(args.getlist(key)) != 1 for key, value in args.items())
            or ("baseline_id" in args) != ("baseline_filename" in args)):
        raise ValueError("请指定一个诊断包，选择对照包时需同时提供反馈编号及文件名")
    for key in ("filename", "baseline_filename"):
        if key in args and (len(args[key]) > 512 or not args[key].casefold().endswith(".zip")):
            raise ValueError("仅支持 ZIP 诊断包")
    page = args.get("page", "1")
    condition = args.get("condition")
    if not re.fullmatch(r"[1-9][0-9]{0,4}", page) or (condition and not re.fullmatch(r"[0-9a-f]{24}", condition)):
        raise ValueError("拍摄条件或页码无效")
    windows = None
    if any(k in args for k in _TIMES):
        windows = tuple(args.get(k, "") for k in _TIMES)
        try:
            for value in windows:
                if datetime.fromisoformat(value).replace(tzinfo=None).isoformat(timespec="seconds") != value:
                    raise ValueError
        except ValueError:
            raise ValueError("请使用工位本地时间，精确到秒，填写两个完整时段") from None
        if not condition or not windows[0] <= windows[1] < windows[2] <= windows[3]:
            raise ValueError("请选择拍摄条件，两个时段须按先后排列且不能重叠")
    return {
        "filename": args["filename"], "baseline_id": args.get("baseline_id"),
        "baseline_filename": args.get("baseline_filename"), "page": int(page),
        "condition": condition, "windows": windows,
    }


def register_feedback_diagnostics_routes(blueprint: Blueprint, get_context):
    @blueprint.get("/feedback/<feedback_id>/diagnostics")
    def feedback_diagnostics(feedback_id: str):
        headers = {"Cache-Control": "no-store", "X-Content-Type-Options": "nosniff"}
        ctx = get_context()
        identity = current_request_context()
        actor = identity.actor
        if "baseline_id" in request.args and not actor.is_admin and "updates:history:read" not in actor.scopes:
            return jsonify({"error": "跨反馈对比需要设备更新记录读取权限", "code": "insufficient_scope"}), 403, headers
        try:
            options = _options()
            result = analyze_feedback(ctx.storage_getter(), feedback_id, **options)
        except FileNotFoundError:
            return jsonify({"error": "找不到指定的反馈或诊断包"}), 404, headers
        except PreviewError as exc:
            return jsonify({"error": str(exc), "code": exc.code}), exc.status, headers
        except ValueError as exc:
            return jsonify({"error": str(exc)}), 400, headers
        except AnalysisBusy:
            return jsonify({"error": "诊断分析繁忙，请稍后重试"}), 429, {**headers, "Retry-After": "2"}
        except TimeoutError:
            return jsonify({"error": "诊断分析超时，请下载原附件离线核对"}), 503, headers
        except OSError:
            return jsonify({"error": "暂时无法读取诊断资料，请稍后重试"}), 503, headers

        # Only record the authorized source records, not internal filenames, conditions or log contents.
        ctx.cache.write_audit(
            actor_type=actor.actor_type, actor_id=actor.actor_id, action="feedback_diagnostics",
            target_type="feedback", target_id=feedback_id,
            detail=f"baseline={options['baseline_id']}" if options["baseline_id"] else "mode=single",
            ip=identity.remote_addr or "", user_agent=identity.user_agent[:200],
        )
        return jsonify(result), 200, headers
