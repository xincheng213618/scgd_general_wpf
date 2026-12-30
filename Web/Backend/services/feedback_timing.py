"""Compare exported camera timings without mixing cameras, templates or exposure sequences."""
from __future__ import annotations

import hashlib
import json
import math
import re
import time
from bisect import bisect_left
from collections import defaultdict
from dataclasses import dataclass, field
from datetime import datetime
from statistics import median

MAX_ROWS = 50_000
PAGE_SIZE = 50
_STAGES = ("capture", "calibration", "save", "total")
_ISO = re.compile(
    r"(?P<seconds>\d{4}-\d\d-\d\d[T ]\d\d:\d\d:\d\d)(?:\.(?P<fraction>\d{1,7}))?"
    r"(?P<offset>Z|[+-](?:[01]\d|2[0-3]):[0-5]\d)?", re.ASCII,
)
_PRIVATE = re.compile(r"[/\\:=<>]|(?:password|secret|token|api[-_ ]?key|bearer\s|credential|密码|密钥|令牌)", re.I)


@dataclass(frozen=True, slots=True)
class Condition:
    device: str
    template: str
    exposure: tuple[float, ...]

    def key(self) -> str:
        # Never put user-provided device labels and calibration names in URLs.
        identity = json.dumps([self.device, self.template, self.exposure], ensure_ascii=False)
        return hashlib.sha256(identity.encode("utf-8")).hexdigest()[:24]


@dataclass(slots=True)
class Sample:
    at: str
    values: tuple[float | None, ...]


@dataclass(slots=True)
class CameraExport:
    summary: dict
    groups: dict[Condition, list[Sample]] = field(default_factory=dict)


def _number(value: object) -> float | None:
    # Reject booleans, strings, NaNs, infinities and out-of-range counters. Preserve genuine zeros.
    if type(value) in (int, float) and 0 <= value <= 2**53 - 1:
        return float(value) or 0.0
    return None


def _stamp(value: object) -> datetime | None:
    match = _ISO.fullmatch(value) if isinstance(value, str) else None
    if not match:
        return None
    # Desktop JSON may omit the zone or emit up to seven fractional digits.
    # Normalize for Python 3.10 before projecting into station-local seconds.
    fraction = (match["fraction"] or "")[:6].ljust(6, "0")
    offset = (match["offset"] or "").replace("Z", "+00:00")
    try:
        return datetime.fromisoformat(f"{match['seconds']}.{fraction}{offset}")
    except ValueError:
        return None


def _condition(row: dict) -> Condition | None:
    device, template = row.get("DeviceCode"), row.get("CalibrationTemplate")
    # The desktop writes "" for no selected calibration, and null for an unknown legacy setting.
    if not all(isinstance(s, str) and len(s) <= 100 and s.isprintable() and not _PRIVATE.search(s)
               for s in (device, template)) or not device.strip() or (template and not template.strip()):
        return None
    exposure = row.get("ExposureMs")
    values = exposure if isinstance(exposure, list) else [exposure]
    if not 1 <= len(values) <= 32:
        return None
    sequence = tuple(_number(item) for item in values)
    if None in sequence:
        return None
    return Condition(device, template, sequence)


def read_camera(payload: dict, deadline: float) -> CameraExport:
    if payload.get("SourceTable", "t_scgd_measure_result_img") != "t_scgd_measure_result_img":
        return CameraExport({"status": "invalid"})
    start, end = _stamp(payload.get("From")), _stamp(payload.get("To"))
    zone = (end and end.tzinfo) or (start and start.tzinfo)
    window = {"from": start.isoformat() if start else None, "to": end.isoformat() if end else None}
    if payload.get("Status") == "error":
        return CameraExport({"status": "error", **window})
    rows = payload.get("Rows")
    if (payload.get("Status") != "ok" or not isinstance(rows, list)
            or type(payload.get("Count", 0)) is not int or payload.get("Count", len(rows)) != len(rows)):
        return CameraExport({"status": "invalid"})
    if len(rows) > MAX_ROWS:
        return CameraExport({"status": "too_large"})

    groups = defaultdict(list)
    invalid_time = invalid_conditions = no_timing = total_only = 0
    for i, row in enumerate(rows):
        if i % 512 == 0 and time.monotonic() > deadline:
            raise TimeoutError
        if not isinstance(row, dict):
            invalid_time += 1
            no_timing += 1
            continue
        # Availability is reported over the entire export, even for legacy rows
        # without the capture settings required for a controlled comparison.
        stage = row.get("Timing")
        timing = stage if isinstance(stage, dict) else {}
        values = [_number(timing.get(name)) for name in ("Capture", "Calibration", "Save", "Total")]
        if values[-1] is None:
            values[-1] = _number(row.get("TotalTimeMs"))
        if all(x is None for x in values):
            no_timing += 1
        elif all(x is None for x in values[:3]):
            total_only += 1
        at = _stamp(row.get("CreatedAt"))
        if at is None:
            invalid_time += 1
            continue
        if at.tzinfo is not None:
            zone = zone or at.tzinfo
            try:
                at = at.astimezone(zone)
            except (ValueError, OverflowError):
                invalid_time += 1
                continue
        condition = _condition(row)
        if condition is None:
            invalid_conditions += 1
            continue
        # Use station wall time to the second, never the browser's/server's timezone.
        stamp = at.replace(tzinfo=None).isoformat(timespec="seconds")
        groups[condition].append(Sample(stamp, tuple(values)))

    for samples in groups.values():
        samples.sort(key=lambda item: item.at)
    return CameraExport({
        "status": "ok" if rows else "empty", "count": len(rows), **window,
        "zone": zone.tzname(None) if zone else None,
        "invalid_time": invalid_time, "invalid_condition": invalid_conditions,
        "no_timing": no_timing, "total_only": total_only,
    }, groups)


def _period(samples: list[Sample], start: str, end: str) -> dict:
    selected = [x for x in samples if start <= x.at <= end]
    metrics = {}
    for i, name in enumerate(_STAGES):
        values = sorted(x.values[i] for x in selected if x.values[i] is not None)
        n = len(values)
        metrics[name] = {
            "count": n, "median_ms": median(values) if values else None,
            "p95_ms": values[math.ceil(n * 0.95) - 1] if n >= 20 else None,
        }
    return {"start": start, "end": end, "count": len(selected), "metrics": metrics}


def _auto_windows(before: list[Sample], after: list[Sample]) -> tuple[str, ...] | None:
    """Maximize the smaller sample count, then keep the most rows. Never reuse the same second."""
    times = [row.at for row in before]
    best = None
    for i, row in enumerate(after):
        if i and after[i - 1].at == row.at:
            continue
        left = bisect_left(times, row.at)
        if left:
            right = len(after) - i
            score = (min(left, right), left + right)
            if best is None or score > best[0]:
                best = score, (times[0], times[left - 1], row.at, after[-1].at)
    return best[1] if best else None


def camera_comparison(
    current: CameraExport, baseline: CameraExport | None, *,
    condition: str | None, page: int, windows: tuple[str, ...] | None,
) -> dict:
    previous = baseline or current
    groups = current.groups

    def preference(key):
        earlier = previous.groups.get(key, [])
        later = groups[key]
        comparable = bool(earlier and earlier[0].at < later[-1].at)
        valid_earlier = sum(x.values[-1] is not None for x in earlier)
        valid_later = sum(x.values[-1] is not None for x in later)
        return comparable, min(valid_earlier, valid_later), min(len(earlier), len(later)), len(later)

    keys = sorted(groups, key=preference, reverse=True)
    offset = (page - 1) * PAGE_SIZE
    visible = keys[offset:offset + PAGE_SIZE]
    options = [{
        "key": key.key(), "device": key.device, "template": key.template, "exposure_ms": key.exposure,
        "count": len(groups[key]), "baseline_count": len(previous.groups.get(key, [])) if baseline else None,
    } for key in visible]
    result = {
        "page": page, "page_size": PAGE_SIZE, "condition_count": len(groups), "conditions": options,
        "selected_key": None, "manual": bool(windows), "before": None, "after": None,
        "reason": None,
    }
    selected = next((key for key, option in zip(visible, options) if not condition or option["key"] == condition), None)
    if selected is None:
        if condition or page > 1:
            raise ValueError("所选拍摄条件已变化，请重置后再试")
        return {**result, "reason": "no_conditions"}
    result["selected_key"] = selected.key()
    earlier = previous.groups.get(selected, [])
    later = groups[selected]
    if not earlier:
        reason = "condition_mismatch" if previous.groups else "no_baseline"
    elif (baseline and baseline.summary["zone"] != current.summary["zone"]):
        reason = "different_zones"
    else:
        periods = windows or _auto_windows(earlier, later)
        if periods:
            start1, end1, start2, end2 = periods
            return {**result, "before": _period(earlier, start1, end1), "after": _period(later, start2, end2)}
        reason = "no_separate_windows"
    return {**result, "after": _period(later, later[0].at, later[-1].at), "reason": reason}
