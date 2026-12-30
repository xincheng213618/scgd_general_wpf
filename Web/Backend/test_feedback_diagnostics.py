from __future__ import annotations

import json
import stat
import tempfile
import unittest
import zipfile
from contextlib import ExitStack, closing
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

from flask import Flask

from db_cache import CacheManager
from routes import admin_api
from routes.request_context import current_request_context
from services.api_key_service import create_api_key
from services.auth_policy import AuthPolicy
from services.permission_service import replace_role_permissions


CAMERA = "Database/CameraCaptureTiming.json"
SOURCE = "ColorVision_Diagnostics.zip"
FLOW = "Database/FlowNodeRecords.db"
ID = "a" * 64


def shot(second, save, **overrides):
    return {
        "DeviceCode": "C01", "CalibrationTemplate": "White-01", "ExposureMs": [100],
        "CreatedAt": f"2026-12-01T11:23:{second:02}.0193123",
        "RawFile": "do-not-display.cvraw", "TotalTimeMs": 9900,
        "Timing": {"Capture": 100, "Calibration": 20, "Save": save, "Total": 125 + save},
        **overrides,
    }


def camera(*rows, **fields):
    return json.dumps({
        "Status": "ok", "Rows": rows, "Count": len(rows),
        "From": "2026-12-01T00:00:00+08:00", "To": "2026-12-02T00:00:00+08:00", **fields,
    }).encode("utf-8-sig")


class FeedbackDiagnosticTests(unittest.TestCase):
    url = "/api/admin/feedback/current/diagnostics"

    def setUp(self):
        stack = ExitStack()
        self.addCleanup(stack.close)
        self.root = Path(stack.enter_context(tempfile.TemporaryDirectory()))
        self.cache = CacheManager(self.root / "test.db")
        self.cache.init_db()
        app = Flask(__name__)
        app.config.update(TESTING=True, SECRET_KEY="diagnostics-test-only")
        context = SimpleNamespace(
            cache=self.cache, auth_policy=AuthPolicy(self.cache, lambda: ("test-admin", "test-only")),
            request_context_factory=current_request_context, storage_getter=lambda: self.root,
        )
        stack.enter_context(patch.object(admin_api, "_ctx", admin_api._ctx))
        admin_api.register_admin_api_routes(app, context)
        self.client = app.test_client()
        self.reader = app.test_client()
        with self.reader.session_transaction() as session:
            session.update(username="reader", user_id=7, role="developer", user_authenticated=True)

    def archive(self, payload=None, *, entries=None, feedback="current", device=ID):
        directory = self.root / "Feedback" / "STATION" / feedback
        directory.mkdir(parents=True, exist_ok=True)
        (directory / "feedback.json").write_text(json.dumps({
            "feedbackId": feedback, "machineName": "SHARED", "updateDeviceId": device, "ownerUserId": 42,
        }), encoding="utf-8")
        path = directory / SOURCE
        with zipfile.ZipFile(path, "w", compression=zipfile.ZIP_DEFLATED) as archive:
            if payload is not None:
                archive.writestr(CAMERA, payload)
            for name, content in (entries or {}).items():
                archive.writestr(name, content)
        return path

    def auth(self, scopes):
        key = create_api_key(self.cache, name="isolated", scopes=scopes, created_by="test")
        return {"Authorization": "Bearer " + key["key"]}

    def inspect(self, filename=SOURCE, **params):
        return self.reader.get(self.url, query_string={"filename": filename, **params})

    def result(self, **params):
        response = self.inspect(**params)
        self.assertEqual(response.status_code, 200, response.get_data(as_text=True))
        return response.json

    def test_admin_permissions_session_owner_and_audit_minimization(self):
        self.archive(camera(shot(1, 1), shot(2, 100)))
        params = {"filename": SOURCE}
        self.assertEqual(401, self.client.get(self.url, query_string=params).status_code)
        with self.client.session_transaction() as session:
            session.update(username="owner", user_id=42, role="user", user_authenticated=True)
        _, error = replace_role_permissions(self.cache, "user", ["feedback:read"])
        self.assertIsNone(error)
        self.assertEqual(403, self.client.get(self.url, query_string=params).status_code)
        with self.client.session_transaction() as session:
            session.clear()
        response = self.inspect()
        self.assertEqual(200, response.status_code)
        self.assertEqual("no-store", response.headers["Cache-Control"])
        self.assertEqual("nosniff", response.headers["X-Content-Type-Options"])
        with closing(self.cache.get_db()) as db:
            [audit] = db.execute("SELECT actor_id,target_id,detail FROM audit_log WHERE action='feedback_diagnostics'")
            self.assertEqual(("reader", "current", "mode=single"), tuple(audit))
        for scope, expected in (("feedback:read", 200), ("feedback:manage", 200), ("stats:read", 403), ("admin:*", 200)):
            self.assertEqual(expected, self.client.get(self.url, query_string=params, headers=self.auth(scope)).status_code)

    def test_single_export_same_condition_medians_preserve_zeros_nulls_and_exported_total(self):
        self.archive(camera(
            shot(4, 710), shot(1, 0, ExposureMs=100.0), shot(2, 20), shot(3, 0, Timing=None, TotalTimeMs=399),
            shot(2, 77, ExposureMs=[10, 30]), shot(2, 888, ExposureMs=[30, 10]),
            shot(3, 1, DeviceCode="other"), shot(4, 66, CalibrationTemplate="white-01"),
            shot(3, 7, CalibrationTemplate=None), shot(2, 8, ExposureMs=False), shot(3, 91, CreatedAt="bogus"),
            shot(4, 33, CalibrationTemplate="password=must-not-return"),
        ))
        result = self.result()
        self.assertNotIn("do-not-display", str(result))
        self.assertNotIn("must-not-return", str(result))
        meta, data = result["camera"], result["timing"]
        self.assertEqual((12, 3, 1, 1), (meta["count"], meta["invalid_condition"], meta["invalid_time"], meta["total_only"]))
        self.assertEqual(5, data["condition_count"])
        self.assertEqual([100], data["conditions"][0]["exposure_ms"])
        self.assertEqual(4, data["conditions"][0]["count"])
        before, after = data["before"], data["after"]
        self.assertLess(before["end"], after["start"])
        self.assertEqual((2, 2), (before["count"], after["count"]))
        self.assertEqual({"count": 2, "median_ms": 10, "p95_ms": None}, before["metrics"]["save"])
        self.assertEqual({"count": 1, "median_ms": 710, "p95_ms": None}, after["metrics"]["save"])
        self.assertEqual(135, before["metrics"]["total"]["median_ms"])
        self.assertEqual(617, after["metrics"]["total"]["median_ms"])
        selected = self.result(condition=data["conditions"][1]["key"])["timing"]
        self.assertEqual("no_separate_windows", selected["reason"])
        self.assertIsNone(selected["before"])
        self.assertEqual(1, selected["after"]["count"])

    def test_desktop_fractional_seconds_and_utc_rows_use_the_export_timezone(self):
        self.archive(camera(
            shot(1, 90, CreatedAt="2026-12-01T03:23:01.1Z"),
            shot(2, 91, CreatedAt="2026-12-01T11:23:02.1234567"),
            shot(3, 92, CreatedAt="2026-12-01T11:23:03.563+08:65"),
            From="2026-12-01T00:00:00.1234567+08:00", To="2026-12-02T00:00:00.22+08:00",
        ))
        data = self.result()
        self.assertEqual(1, data["camera"]["invalid_time"])
        self.assertEqual("2026-12-01T11:23:01", data["timing"]["before"]["start"])
        self.assertEqual("2026-12-01T11:23:02", data["timing"]["after"]["end"])

    def test_manual_windows_use_station_time_are_disjoint_and_do_not_fill_empty_samples(self):
        self.archive(camera(
            shot(1, 100, CreatedAt="2026-12-01T03:23:01Z"), shot(2, 33), shot(3, 300),
            shot(4, 0, Timing={"Capture": -1, "Save": False}, TotalTimeMs=0),
        ))
        token = self.result()["timing"]["selected_key"]
        stamp = "2026-12-01T11:23:"
        options = dict(condition=token, before_start=stamp+"01", before_end=stamp+"01",
                       after_start=stamp+"03", after_end=stamp+"04")
        result = self.result(**options)["timing"]
        self.assertTrue(result["manual"])
        self.assertEqual(100, result["before"]["metrics"]["save"]["median_ms"])
        self.assertEqual(300, result["after"]["metrics"]["save"]["median_ms"])
        self.assertEqual(212.5, result["after"]["metrics"]["total"]["median_ms"])
        options["after_start"] = options["after_end"] = stamp+"05"
        result = self.result(**options)["timing"]
        self.assertEqual(0, result["after"]["count"])
        self.assertIsNone(result["after"]["metrics"]["total"]["median_ms"])
        for change in ({"before_start": "invalid"}, {"after_start": stamp+"01"}, {"condition": "f"*24},
                       {"after_end": stamp+"05+08:00"}, {"filename": "file.log"}):
            self.assertEqual(400, self.inspect(**{**options, **change}).status_code, change)
        self.assertEqual(400, self.inspect(before_end=stamp+"00").status_code)
        self.assertEqual(400, self.inspect(entry=CAMERA).status_code)
        self.assertEqual(400, self.reader.get(self.url + "?filename=x.zip&filename=y.zip").status_code)

    def test_automatic_pair_maximizes_balance_without_splitting_ties_and_p95_uses_valid_rows(self):
        self.archive(camera(*(shot(n // 4, n) for n in range(40))))
        data = self.result()["timing"]
        self.assertLess(data["before"]["end"], data["after"]["start"])
        self.assertEqual(18, data["before"]["metrics"]["save"]["p95_ms"])
        self.assertEqual(38, data["after"]["metrics"]["save"]["p95_ms"])
        self.archive(camera(shot(1, 10), shot(1, 80), shot(1, 100)))
        self.assertIsNone(self.result()["timing"]["before"])
        self.archive(camera(*(shot(1, 10, DeviceCode=f"CAM{idx}") for idx in range(53))))
        data = self.result(page=2)["timing"]
        self.assertEqual((53, 3), (data["condition_count"], len(data["conditions"])))
        self.assertEqual(400, self.inspect(page=3).status_code)

    def test_cross_package_uses_full_device_id_and_distinct_periods(self):
        self.archive(camera(shot(3, 90), shot(4, 200), shot(5, 400)))
        reference = camera(shot(1, 10), shot(2, 15), shot(3, 90))
        self.archive(reference, feedback="previous")
        params = {"filename": SOURCE, "baseline_id": "previous", "baseline_filename": SOURCE}
        self.assertEqual(403, self.inspect(**params).status_code)
        auth = self.auth("feedback:read,updates:history:read")

        def compare():
            return self.client.get(self.url, query_string=params, headers=auth)

        response = compare()
        self.assertEqual(200, response.status_code, response.get_data(as_text=True))
        timing = response.json["timing"]
        self.assertLess(timing["before"]["end"], timing["after"]["start"])
        self.assertEqual(5, timing["before"]["count"] + timing["after"]["count"])
        self.assertEqual("previous", response.json["baseline"]["feedback_id"])
        self.archive(camera(shot(1, 12), To="2026-12-02T00:00:00Z"), feedback="previous")
        self.assertEqual("different_zones", compare().json["timing"]["reason"])
        self.archive(camera(shot(1, 12, ExposureMs=90)), feedback="previous")
        self.assertEqual("condition_mismatch", compare().json["timing"]["reason"])
        for identity in ("b"*64, None, "broken"):
            self.archive(reference, feedback="previous", device=identity)
            self.assertEqual(400, compare().status_code, identity)
        params["baseline_id"] = "missing"
        self.assertEqual(404, compare().status_code)
        self.assertEqual(400, self.inspect(baseline_filename=SOURCE).status_code)

    def test_only_declared_whitelisted_reports_and_log_counts_leave_the_server(self):
        path = self.archive(entries={
            FLOW: b"not a database: sensitive",
            FLOW+".export.json": json.dumps({
                "Database": "FlowNodeRecords.db", "Status": "partial", "Error": "sensitive",
                "Tables": {"FlowNodeRecord": 7, "sensitive": 77}, "MissingTables": ["FlowIncident"],
            }),
            "Database/MsgRecords.db.export.json": json.dumps({"Database": "MsgRecords.db", "Status": "error", "Error": "sensitive"}),
            "Database/SocketMessages.db.export.json": json.dumps({
                "Database": "SocketMessages.db", "Status": "ok", "Tables": {"SocketMessage": 0},
            }),
            "AppLogs/current.log": "INFO mentions ERROR\nWARN hello\nERROR sensitive\npassword: sensitive ERROR",
            "AppLogs/config.log": "ERROR sensitive",
            "ServiceLogs/temp.txt": b"\x00\x00",
            "WindowsEvents/Application.txt": "错误 sensitive\n警告".encode("utf-16"),
            "Unrelated/file.log": "FATAL",
        })
        result = self.result()
        self.assertEqual("missing", result["camera"]["status"])
        self.assertEqual(["partial", "error", "ok", "missing"], [x["status"] for x in result["databases"]])
        self.assertEqual({"FlowNodeRecord": 7, "FlowIncident": None}, result["databases"][0]["tables"])
        self.assertTrue(result["databases"][0]["attached"])
        self.assertFalse(result["databases"][2]["attached"])
        self.assertNotIn("sensitive", str(result))
        self.assertNotIn("current.log", str(result))
        logs = {item["source"]: item for item in result["logs"]}
        self.assertEqual(1, logs["AppLogs"]["errors"])
        self.assertEqual(1, logs["AppLogs"]["warnings"])
        self.assertEqual(1, logs["AppLogs"]["sampled"])
        self.assertEqual(0, logs["ServiceLogs"]["sampled"])
        self.assertEqual(1, logs["WindowsEvents"]["warnings"])
        self.assertEqual([path.name, "feedback.json"], sorted(p.name for p in path.parent.iterdir()))

    def test_log_samples_skip_incomplete_trailing_lines_and_share_budget_across_sources(self):
        files = {f"AppLogs/{i}.log": "WARN" for i in range(18)}
        files["AppLogs/0.log"] = "WARN start\nERROR " + "x" * (128 * 1024) + "\nFATAL"
        files["MvsLogs/current.log"] = "ERROR"
        self.archive(entries=files)
        logs = {log["source"]: log for log in self.result()["logs"]}
        self.assertEqual((15, 1, 15, 0), tuple(logs["AppLogs"][name] for name in ("sampled", "partial", "warnings", "errors")))
        self.assertEqual(1, logs["MvsLogs"]["errors"])

    def test_counts_quality_across_legacy_rows_and_prioritizes_comparable_timings(self):
        self.archive(camera(
            shot(0, 1, ExposureMs=None, CalibrationTemplate=None, Timing=None),
            *(shot(n, 1, Timing=None, TotalTimeMs=None) for n in range(1, 6)),
            shot(6, 5, DeviceCode="C02"), shot(7, 9, DeviceCode="C02"),
        ))
        report = self.result()
        self.assertEqual((1, 1, 5), tuple(report["camera"][key] for key in ("invalid_condition", "total_only", "no_timing")))
        self.assertEqual("C02", report["timing"]["conditions"][0]["device"])
        self.assertEqual(9, report["timing"]["after"]["metrics"]["save"]["median_ms"])

    def test_report_empty_error_invalid_and_legacy_are_distinct(self):
        for raw, status in (
            (camera(), "empty"), (camera(Status="error", Error="sensitive"), "error"),
            (camera(Count=9), "invalid"), (b'{"Status":"ok","Status":"error"}', "invalid"),
            (b"\x00", "invalid"), (b"["*2000, "invalid"),
            (b'{"Status":"ok","Rows":[' + b"{}, " * 50000 + b"{}]}", "too_large"),
        ):
            self.archive(raw)
            result = self.result()
            self.assertEqual(status, result["camera"]["status"])
            self.assertIsNone(result["timing"]["before"])
            self.assertNotIn("sensitive", str(result))
        self.archive(camera(shot(1, 2, Timing=None, TotalTimeMs=107), shot(5, 9, Timing=None, TotalTimeMs=390)))
        result = self.result()["timing"]
        self.assertEqual(390, result["after"]["metrics"]["total"]["median_ms"])
        self.assertIsNone(result["after"]["metrics"]["capture"]["median_ms"])

    def test_camera_larger_than_zip_directory_limit_still_fits_the_camera_budget(self):
        path = self.archive()
        with zipfile.ZipFile(path, "w", compression=zipfile.ZIP_STORED) as archive:
            archive.writestr(CAMERA, camera(*(shot(n % 60, 27) for n in range(5000))))
        self.assertGreater(path.stat().st_size, 1024 * 1024)
        report = self.result()
        self.assertEqual(5000, report["camera"]["count"])
        self.assertEqual(27, report["timing"]["before"]["metrics"]["save"]["median_ms"])

    def test_rejects_duplicate_unsafe_oversized_and_corrupt_members_and_keeps_text_preview_closed(self):
        self.archive(camera(), entries={CAMERA.upper(): camera()})
        self.assertEqual("blocked", self.result()["camera"]["status"])
        link = zipfile.ZipInfo(CAMERA)
        link.create_system = 3
        link.external_attr = (stat.S_IFLNK | 0o777) << 16
        self.archive(entries={link: b"../outside.json"})
        self.assertEqual("blocked", self.result()["camera"]["status"])
        self.archive(b" " * (12 * 1024 * 1024 + 1))
        self.assertEqual("too_large", self.result()["camera"]["status"])
        path = self.archive(entries={"../"+CAMERA: camera(), "secret.json": b"private"})
        self.assertEqual("missing", self.result()["camera"]["status"])
        for name in ("../file.zip", "other.zip", ".admin.zip"):
            self.assertEqual(404, self.inspect(filename=name).status_code)
        with zipfile.ZipFile(path, "w") as z:
            z.writestr(CAMERA, camera(shot(1, 501)))
        preview = self.reader.get("/api/admin/feedback/current/preview", query_string={"filename": SOURCE, "entry": CAMERA})
        self.assertEqual(415, preview.status_code)
        path.write_bytes(path.read_bytes().replace(b"501", b"502"))
        self.assertEqual(422, self.inspect().status_code)
        path.write_bytes(b"broken.zip")
        self.assertEqual(422, self.inspect().status_code)
