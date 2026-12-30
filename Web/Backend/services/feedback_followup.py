"""Release follow-up. Observations and human retests are independent facts."""

from __future__ import annotations

import re
from collections import Counter
from datetime import datetime, timedelta
from typing import Any

from db.repositories.feedback_followup import AppEvidence, read_followup_evidence
from services.access_analytics import analytics_calendar_day, analytics_calendar_day_utc_bounds, reporting_utc_offset_minutes
from services.operational_settings import get_operational_retention_settings
from services.update_history import is_update_device_id, normalize_update_timestamp


# Keep the free-form handling text intact. Never extract a partial match from
# a plugin name, range, URL or a note about multiple releases.
_VERSION = re.compile(r"(?:0|[1-9][0-9]{0,9})(?:\.(?:0|[1-9][0-9]{0,9})){3}")
RETEST_LIMIT = 20
RETEST_RESULTS = ("passed", "failed", "inconclusive")
FOLLOWUP_GROUPS = ("all", "ready", "attention", "waiting", "passed")
RELEASE_STATES = (
    "downloaded", "installed", "running", "older_again", "higher", "advanced", "other_version", "changed",
    "other_install", "no_device", "unknown_time", "uncertain", "unknown",
)


def version_parts(version: str) -> tuple[int, ...]:
    return tuple(int(part) for part in version.split("."))


def fixed_target(value: Any) -> str | None:
    if not isinstance(value, str):
        return None
    candidate = value.strip()
    if _VERSION.fullmatch(candidate) and max(version_parts(candidate)) <= 2_147_483_647:
        return candidate
    return None


def require_target(value: Any) -> str:
    target = fixed_target(value)
    if not target:
        raise ValueError("请指定完整的四段主程序版本，例如 1.4.18.204")
    return target


def _valid_result(entry: dict) -> bool:
    return (
        isinstance(entry.get("target"), str) and fixed_target(entry["target"]) == entry["target"]
        and entry.get("result") in RETEST_RESULTS
        and (entry.get("device_id") is None or is_update_device_id(entry["device_id"]))
        and isinstance(entry.get("note"), str) and len(entry["note"]) <= 500
        and not re.search(r"[\ud800-\udfff]", entry["note"])
        and isinstance(entry.get("tested_version"), str)
        and (entry["tested_version"] == "" and entry["result"] == "inconclusive"
             or fixed_target(entry["tested_version"]) == entry["tested_version"])
    )


def validate_retest(payload: Any) -> dict:
    fields = {"revision", "handling_revision", "target", "device_id", "result", "tested_version", "note"}
    if not isinstance(payload, dict) or set(payload) != fields or not _valid_result(payload):
        raise ValueError("请核对目标版本、复测版本、复测结果和说明（最多 500 字）")
    if any(type(payload[k]) is not int or payload[k] < 0 for k in ("revision", "handling_revision")):
        raise ValueError("无法确认记录修订号")
    return {**payload, "note": payload["note"].strip()}


def retest_history(state: dict) -> list[dict]:
    history = state.get("retests", [])
    fields = {"revision", "recorded_at", "actor_id", "actor_type", "target", "device_id", "result", "tested_version", "note"}
    if not isinstance(history, list) or len(history) > RETEST_LIMIT:
        raise OSError("Invalid retest history")
    for i, entry in enumerate(history):
        if (not isinstance(entry, dict) or set(entry) != fields or not _valid_result(entry)
                or type(entry["revision"]) is not int or entry["revision"] < 1
                or entry["revision"] != history[0]["revision"] - i
                or not all(isinstance(entry[k], str) for k in ("actor_id", "actor_type", "recorded_at"))):
            raise OSError("Invalid retest record")
    return history


def retest_for_target(history: list[dict], target: str | None, device_id: str | None) -> str:
    for row in history:
        if row["target"] == target and row["device_id"] == device_id:
            if row["result"] != "inconclusive" and row["tested_version"] != target:
                return row["result"] + "_other"
            return row["result"]
    return "none"


def _time(value: str) -> str:
    return normalize_update_timestamp(value, field="timestamp")


def _window(now: datetime, config: dict) -> dict:
    offset = reporting_utc_offset_minutes(config)
    retention = get_operational_retention_settings(config)["access_analytics_retention_days"]
    first_day = analytics_calendar_day(now, utc_offset_minutes=offset) - timedelta(days=retention - 1)
    cutoff, _ = analytics_calendar_day_utc_bounds(first_day, utc_offset_minutes=offset)
    return {
        "as_of": _time(now.isoformat()), "checks_retained_from": _time(cutoff.isoformat()),
        "checks_enabled": bool(config.get("access_analytics_enabled", True)),
    }


def _observation(row: dict, target: str | None, evidence: AppEvidence | None, window: dict) -> dict:
    start = _time(row["created_at"]) if row["created_at"] else None
    if not target:
        return {"state": "no_target"}
    if not row["device_id"]:
        return {"state": "no_device"}
    if not start or start > window["as_of"]:
        return {"state": "unknown_time"}

    result = {"partial_window": start < window["checks_retained_from"]}
    if not evidence:
        return {**result, "state": "unknown"}

    latest = None
    ran = evidence.target_checked_at and evidence.target_checked_at >= start
    if evidence.checked_at and evidence.checked_at >= start:
        latest = evidence.version
        result.update(last_version=latest, checked_at=evidence.checked_at)
    if ran:
        result["target_checked_at"] = evidence.target_checked_at
    if evidence.downloaded_at and evidence.downloaded_at >= start:
        result["downloaded_at"] = evidence.downloaded_at
    if evidence.target_install and evidence.target_install["completed_at"] >= start:
        result["install"] = evidence.target_install
    if (evidence.last_received_target and evidence.last_received_target["completed_at"] < start
            and evidence.last_received_target["received_at"] >= start):
        result["delayed_install"] = evidence.last_received_target
    if evidence.skewed_install and evidence.skewed_install["completed_at"] >= start:
        result["skewed_install"] = evidence.skewed_install
    if evidence.clock_skew or "skewed_install" in result:
        result["clock_skew"] = True

    # A later arrival alone is not a newer installation. A conflicting receipt
    # needs both clocks checked; it is never evidence of a successful app run.
    other = evidence.last_install
    if (other and other["version"] != target and other["completed_at"] >= start
            and (not latest or (other["completed_at"] > evidence.checked_at
                                and (not other["received_at"] or other["received_at"] > evidence.checked_at)))):
        result["other_install"] = other

    latest_parts = version_parts(latest) if fixed_target(latest) else None
    target_parts = version_parts(target)
    if ran and latest_parts and latest_parts < target_parts:
        state = "older_again"
    elif "other_install" in result:
        state = "other_install"
    elif latest == target:
        state = "running"
    elif latest_parts and latest_parts > target_parts:
        state = "advanced" if ran else "higher"
    elif ran:
        state = "changed"
    elif "install" in result:
        received = result["install"]["received_at"]
        if latest and received and evidence.checked_at > received:
            state = "changed"
        elif latest and evidence.checked_at > result["install"]["completed_at"]:
            # Desktop may flush the receipt just after a successful check.
            # Only the client's completion clock puts this check after the install.
            state = "uncertain"
        else:
            state = "installed"
    elif "downloaded_at" in result:
        state = "downloaded"
    elif "delayed_install" in result or "clock_skew" in result:
        state = "uncertain"
    elif latest:
        state = "other_version"
    else:
        state = "unknown"
    return {**result, "state": state}


def followup_detail(row: dict, target: str | None, *, get_db, now: datetime, config: dict) -> dict:
    target = target or fixed_target(row["fixed_version"])
    device_id = row["device_id"]
    window = _window(now, config)
    evidence = read_followup_evidence(get_db, {device_id}, target, now).get(device_id) if target and device_id else None
    return {
        **row, **window, "target": target,
        "observation": _observation(row, target, evidence, window),
        "retest": retest_for_target(row["history"], target, device_id),
    }


def _group(state: str, retest: str) -> str:
    if retest in {"failed", "failed_other", "passed_other", "invalid"} or state in {"older_again", "changed", "other_install"}:
        return "attention"
    if retest == "passed":
        return "passed"
    if state == "running":
        return "ready"
    if state in {"no_device", "unknown_time", "higher", "advanced", "uncertain"}:
        return "attention"
    return "waiting"


def followup_list(rows: list[dict], target: str | None, *, group: str, state: str | None, limit: int, offset: int,
                  get_db, now: datetime, config: dict, summary: bool) -> dict:
    """Group before paging. Count feedback records and device IDs separately."""
    versions = Counter(row["target"] for row in rows if row["target"])
    target = target or max(versions, key=version_parts, default=None)
    rows = [row for row in rows if target and row["target"] == target]
    devices = {row["device_id"] for row in rows if row["device_id"]}
    window = _window(now, config)
    evidence = read_followup_evidence(get_db, devices, target, now) if target else {}
    grouped = {key: [] for key in FOLLOWUP_GROUPS if key != "all"}
    state_counts = Counter()
    counts = dict.fromkeys(FOLLOWUP_GROUPS, 0)
    for row in rows:
        observation = _observation(row, target, evidence.get(row["device_id"]), window)
        state_counts[observation["state"]] += 1
        if state and state != observation["state"]:
            continue
        bucket = _group(observation["state"], row["retest"])
        counts[bucket] += 1
        counts["all"] += 1
        if not summary:
            grouped[bucket].append({**row, "observation": observation})
    if summary:
        return {"target": target, "ready": counts["ready"], "older_again": state_counts["older_again"]}
    ordered = sorted(versions, key=version_parts, reverse=True)
    filtered = [r for bucket in grouped.values() for r in bucket] if group == "all" else grouped[group]
    return {
        **window, "target": target, "versions": [{"target": v, "count": versions[v]} for v in ordered[:100]],
        "version_count": len(ordered), "group": group, "state": state, "feedback_count": len(rows),
        "state_counts": {key: state_counts[key] for key in RELEASE_STATES if state_counts[key] or key == state},
        "counts": counts,
        "device_count": len(devices), "unidentified_count": sum(not row["device_id"] for row in rows),
        "limit": limit, "offset": offset, "total": len(filtered), "items": filtered[offset:offset + limit],
    }
