"""Bounded, on-demand summaries of known desktop exports. No archive extraction or database opening."""
from __future__ import annotations

import json
import re
import time
import zipfile
from collections import Counter
from pathlib import Path
from threading import BoundedSemaphore

from services.feedback_admin import diagnostic_attachment_source
from services.feedback_preview import PreviewError, log_sample, member_restriction, open_feedback_archive
from services.feedback_timing import MAX_ROWS, CameraExport, camera_comparison, read_camera

_TIMING_BYTES = 12 * 1024 * 1024
_REPORT_BYTES = 64 * 1024
_MAX_LOGS = 16
_SLOTS = BoundedSemaphore(2)
_DATABASES = {
    "FlowNodeRecords.db": ("FlowRunRecord", "FlowNodeRecord", "FlowNodeMessage", "FlowExecutionEvent",
                           "FlowNodeAttempt", "FlowIncident", "FlowTemplateSnapshot"),
    "MsgRecords.db": ("MsgRecord",),
    "SocketMessages.db": ("SocketMessage",),
    "ProjectARVRPro.db": ("ObjectiveTestResultRecord", "ARVRReuslt", "ObjectiveResultFlowBoundary"),
}
_LOG_SOURCES = ("AppLogs", "ServiceLogs", "WindowsEvents", "MvsLogs", "UpdateLogs")
_LOG_LEVEL = re.compile(r"\b(?:trace|debug|info|warning|warn|error|fatal|critical|\w{0,96}exception)\b|错误|异常|警告|告警", re.I)
_LOG_NAME = re.compile(r"\.(?:txt|log(?:\.[0-9]+)?)\Z", re.I)


class AnalysisBusy(Exception):
    pass


def _unique_fields(pairs):
    result = dict(pairs)
    if len(result) != len(pairs):
        raise ValueError("Ambiguous diagnostic export")
    return result


def _check_deadline(deadline: float):
    if time.monotonic() > deadline:
        raise TimeoutError


class _Exports:
    def __init__(self, archive: zipfile.ZipFile, deadline: float):
        self.archive = archive
        self.members = {entry.filename.casefold(): entry for entry in archive.infolist()}
        self.counts = Counter(entry.filename.casefold() for entry in archive.infolist())
        self.deadline = deadline

    def _member(self, name: str):
        key = ("Database/" + name).casefold()
        item = self.members.get(key)
        if not item:
            return None, "missing"
        if member_restriction(item, self.counts[key] != 1):
            return None, "blocked"
        return item, None

    def _read_json(self, name: str, limit: int) -> tuple[dict | None, str | None]:
        _check_deadline(self.deadline)
        item, status = self._member(name)
        if item is None:
            return None, status
        if item.file_size > limit:
            return None, "too_large"
        # Read in chunks so a stored or lightly compressed export fits the shared
        # ZIP reader's per-read directory guard without raising that guard.
        data = bytearray()
        with self.archive.open(item) as source:
            while len(data) < item.file_size:
                _check_deadline(self.deadline)
                block = source.read(min(128 * 1024, item.file_size - len(data)))
                if not block:
                    return None, "invalid"
                data.extend(block)
        if len(data) != item.file_size:
            return None, "invalid"
        # Cap container and scalar expansion before parsing untrusted JSON, including ignored fields.
        if data.count(b"{") + data.count(b"[") > MAX_ROWS * 4 + 16 or data.count(b",") > MAX_ROWS * 32:
            return None, "too_large"
        try:
            payload = json.loads(data.decode("utf-8-sig"), object_pairs_hook=_unique_fields)
        except (ValueError, RecursionError):
            return None, "invalid"
        return (payload, None) if isinstance(payload, dict) else (None, "invalid")

    def camera(self) -> CameraExport:
        body, status = self._read_json("CameraCaptureTiming.json", _TIMING_BYTES)
        return CameraExport({"status": status}) if body is None else read_camera(body, self.deadline)

    def database(self, name: str, known_tables: tuple[str, ...]) -> dict:
        # A .db file is never read. Presence only qualifies what the collector declared.
        member, _ = self._member(name)
        info = {"name": name, "attached": member is not None and member.file_size > 0, "tables": {}}
        body, status = self._read_json(name + ".export.json", _REPORT_BYTES)
        if body is None:
            return {**info, "status": status}
        status = body.get("Status")
        if body.get("Database") != name or status not in ("ok", "partial", "error"):
            return {**info, "status": "invalid"}
        if status == "error":
            return {**info, "status": "error"}
        tables, missing = body.get("Tables"), body.get("MissingTables", [])
        if not isinstance(tables, dict) or not isinstance(missing, list):
            return {**info, "status": "invalid"}
        counts = {}
        for table in known_tables:
            if table in tables:
                value = tables[table]
                if table in missing or type(value) is not int or not 0 <= value < 2**53:
                    return {**info, "status": "invalid"}
                counts[table] = value
            elif table in missing:
                counts[table] = None
        if not counts or (missing and status == "ok"):
            return {**info, "status": "invalid"}
        return {**info, "status": status, "tables": counts}

    def logs(self) -> list[dict]:
        # Round-robin the supported sources. Keep counts only, never paths, exception names or lines.
        sources = {name: [] for name in _LOG_SOURCES}
        for item in self.archive.infolist():
            root = item.filename.partition("/")[0]
            if root in sources and _LOG_NAME.search(item.filename):
                sources[root].append(item)
        results = []
        for name, files in sources.items():
            if not files:
                continue
            results.append({"source": name, "files": len(files), "sampled": 0, "partial": 0, "errors": 0, "warnings": 0})
        remaining = _MAX_LOGS
        for index in range(_MAX_LOGS):
            for result in results:
                files = sources[result["source"]]
                if index >= len(files) or not remaining:
                    continue
                _check_deadline(self.deadline)
                remaining -= 1
                item = files[index]
                try:
                    sample = log_sample(self.archive, item, self.counts[item.filename.casefold()] != 1)
                except PreviewError as exc:
                    if exc.status != 415:
                        raise
                    continue  # Unsupported encoding.
                if sample is None:
                    continue
                text, partial = sample
                result["sampled"] += 1
                result["partial"] += int(partial)
                for line in text.splitlines():
                    if match := _LOG_LEVEL.search(line):
                        level = match[0].casefold()
                        if level in ("warn", "warning", "警告", "告警"):
                            result["warnings"] += 1
                        elif level not in ("trace", "debug", "info"):
                            result["errors"] += 1
        return results


def analyze_feedback(
    storage: Path, feedback_id: str, filename: str, *,
    baseline_id: str | None, baseline_filename: str | None, condition: str | None, page: int,
    windows: tuple[str, ...] | None,
) -> dict:
    if not _SLOTS.acquire(blocking=False):
        raise AnalysisBusy
    try:
        deadline = time.monotonic() + 8
        target, device = diagnostic_attachment_source(storage, feedback_id, filename)
        reference = baseline = None
        if baseline_id:
            other, previous_device = diagnostic_attachment_source(storage, baseline_id, baseline_filename)
            if not device or previous_device != device or baseline_id == feedback_id:
                raise ValueError("请选择同一更新设备号下的另一条反馈")
            with open_feedback_archive(other) as archive:
                baseline = _Exports(archive, deadline).camera()
            reference = {"feedback_id": baseline_id, "filename": baseline_filename, "camera": baseline.summary}

        with open_feedback_archive(target) as archive:
            exports = _Exports(archive, deadline)
            camera = exports.camera()
            databases = [exports.database(name, tables) for name, tables in _DATABASES.items()]
            logs = exports.logs()

        _check_deadline(deadline)
        timing = camera_comparison(camera, baseline, condition=condition, page=page, windows=windows)
        _check_deadline(deadline)
        return {
            "feedback_id": feedback_id, "filename": filename, "baseline": reference, "camera": camera.summary,
            "timing": timing, "databases": databases, "logs": logs,
        }
    finally:
        _SLOTS.release()
