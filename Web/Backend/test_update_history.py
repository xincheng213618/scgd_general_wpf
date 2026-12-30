from __future__ import annotations

import hashlib
import json
import tempfile
import unittest
from contextlib import closing, redirect_stdout
from datetime import datetime, timezone
from importlib import import_module
from io import StringIO
from pathlib import Path
from unittest.mock import patch
from urllib.parse import quote
from uuid import uuid4

from app_setup import (
    RuntimeOverrides, create_app_and_context, register_all_blueprints, register_slow_request_logging,
)
from config_loader import DEFAULT_CONFIG
from db.schema_version import CURRENT_SCHEMA_VERSION, read_schema_version
from db.repositories.update_history import SUBMIT_DEVICE_LIMIT
from db.repositories.update_requests import UpdateRequestEvent, write_update_request
from routes.update_history import MAX_UPDATE_HISTORY_BYTES, UPDATE_HISTORY_PATH
from runtime_health import prepare_public_catalogs
from services.api_key_service import create_api_key
from services.csrf_protection import register_csrf_protection
from services.permission_service import ensure_permission_catalog, get_role_permission_codes, replace_role_permissions


ADMIN_PATH = "/api/admin/stats/update-history"
REQUESTS_PATH = "/api/admin/stats/update-requests"
DEVICES_PATH = "/api/admin/stats/update-devices"
HISTORY_SCOPE = "updates:history:read"
DEVICE_KEY = hashlib.sha256(b"update history unit test fixture").hexdigest()
SECOND_DEVICE_KEY = hashlib.sha256(b"second update history unit test fixture").hexdigest()


class UpdateHistoryTests(unittest.TestCase):
    def setUp(self):
        for name in (
            "admin_api", "cvws_api", "frontend_spa", "health_api", "operations_relay",
            "pages", "public_api", "public_pages", "spectrum_api", "transfer",
        ):
            module = import_module(f"routes.{name}")
            self.enterContext(patch.object(module, "_ctx", module._ctx))
        temporary = self.enterContext(tempfile.TemporaryDirectory())
        self.root = Path(temporary)
        self.storage = self.root / "storage"
        self.storage.mkdir()
        config = dict(
            DEFAULT_CONFIG, storage_path=str(self.storage), secret_key="download-receipt-test-session",
            upload_auth={"username": "config-admin", "password": "fixture-only"}, access_analytics_enabled=False,
        )
        app, self.ctx, services, helpers = create_app_and_context(
            RuntimeOverrides(lambda: config, lambda: self.storage, lambda: self.root / "marketplace.db"),
        )
        self.addCleanup(self.ctx.access_recorder.close)
        app.config["TESTING"] = True
        register_slow_request_logging(app, self.ctx)
        register_csrf_protection(app)
        register_all_blueprints(app, self.ctx, services, helpers)
        self.app = app
        self.client = app.test_client()
        self.history_headers = self.bearer(HISTORY_SCOPE)

    def bearer(self, scope):
        key = create_api_key(self.ctx.cache, name=scope, scopes=scope)
        return {"Authorization": "Bearer " + key["key"]}

    @staticmethod
    def event(**overrides):
        return {
            "eventId": str(uuid4()), "componentType": "app", "componentId": "ColorVision",
            "fromVersion": "1.4.18.79", "toVersion": "1.4.18.80", "updatedAt": "2026-12-10T12:00:01.1234567+08:00",
            **overrides,
        }

    def submit(self, *events, key=DEVICE_KEY, machine="UNIT-PC", headers=None):
        return self.client.post(
            UPDATE_HISTORY_PATH, json={"machineName": machine, "events": list(events)},
            headers={"X-Update-Device-Key": key, **(headers or {})},
        )

    def submit_install(self, operation_id, *components, key=DEVICE_KEY, machine="UNIT-PC", address="127.0.0.1",
                       headers=None, **extra):
        return self.client.post(
            UPDATE_HISTORY_PATH,
            json={"machineName": machine, "kind": "installed", "operationId": operation_id,
                  "components": list(components), **extra},
            headers={"X-Update-Device-Key": key, **(headers or {})}, environ_base={"REMOTE_ADDR": address},
        )

    def query(self, path=ADMIN_PATH, **query_string):
        response = self.client.get(path, headers=self.history_headers, query_string=query_string)
        self.assertEqual(response.status_code, 200, response.get_data(as_text=True))
        self.assertEqual(response.headers["Cache-Control"], "no-store")
        return response.json

    def record_request(
        self, device_id, requested_at, *, machine=None, component="app", client_version=None, source_hint=None,
        kind="check", status=200, report_ip=None,
    ):
        event = UpdateRequestEvent(
            requested_at, requested_at[:10], source_hint, device_id, machine, component,
            "ColorVision" if component == "app" else "Fixture.Plugin", kind, client_version, "9.8.7", status, report_ip,
        )
        with closing(self.ctx.get_db()) as db, db:
            write_update_request(db, event)

    def test_native_reports_and_read_permission_do_not_use_the_same_credential(self):
        event = self.event()
        self.assertEqual(self.submit(event, headers={"Origin": "https://elsewhere.test"}).status_code, 403)
        self.assertEqual(self.submit(event, headers={"Sec-Fetch-Site": "cross-site"}).status_code, 403)
        stats_headers = self.bearer("stats:read")
        self.assertEqual(self.submit(event, key="A" * 64, headers=self.history_headers).status_code, 401)
        for path, handler in (
            (ADMIN_PATH, "stats_update_history"), (REQUESTS_PATH, "stats_update_requests"),
            (DEVICES_PATH, "stats_update_devices"),
        ):
            endpoint, _ = self.app.url_map.bind("localhost").match(path)
            self.assertEqual(endpoint, f"admin_api.{handler}")
        with self.client.session_transaction() as session:
            session.update(username="operator", role="user", user_authenticated=True)
        self.assertEqual(self.submit(event, headers={"Origin": "http://localhost"}).status_code, 403)
        self.assertEqual(self.submit(event).status_code, 200)
        for path in (ADMIN_PATH, REQUESTS_PATH, DEVICES_PATH):
            self.assertEqual(self.client.get(path).status_code, 403)
        with self.client.session_transaction() as session:
            session.clear()
        for path in (ADMIN_PATH, REQUESTS_PATH, DEVICES_PATH):
            self.assertEqual(self.client.get(path, headers={"X-Update-Device-Key": DEVICE_KEY}).status_code, 401)
            self.assertEqual(self.client.get(path, headers=stats_headers).status_code, 403)
            self.assertEqual(self.client.get(path, headers=self.history_headers).status_code, 200)
        self.assertEqual(self.query()["total"], 1)

    def test_existing_permission_catalog_grants_history_only_to_admin_by_default(self):
        cache = self.ctx.cache
        with closing(cache.get_db()) as db, db:
            db.execute("DELETE FROM role_permissions WHERE permission_code = ?", (HISTORY_SCOPE,))
            db.execute("DELETE FROM permissions WHERE code = ?", (HISTORY_SCOPE,))
        ensure_permission_catalog(cache)
        self.assertIn(HISTORY_SCOPE, get_role_permission_codes(cache, "admin"))
        self.assertNotIn(HISTORY_SCOPE, get_role_permission_codes(cache, "developer"))
        self.assertNotIn(HISTORY_SCOPE, get_role_permission_codes(cache, "user"))
        self.assertIn("stats:read", get_role_permission_codes(cache, "user"))

        with self.client.session_transaction() as session:
            session.update(username="operator", role="developer", user_authenticated=True)
        permissions = get_role_permission_codes(cache, "developer") | {HISTORY_SCOPE}
        replace_role_permissions(cache, "developer", permissions)
        ensure_permission_catalog(cache)
        for path in (ADMIN_PATH, REQUESTS_PATH, DEVICES_PATH):
            self.assertEqual(self.client.get(path).status_code, 200)

    def test_idempotent_batch_preserves_receipts_and_rolls_back_a_conflict(self):
        event = self.event()
        self.assertEqual(self.submit(event, machine="OLD-PC").status_code, 200)
        retry = {**event, "eventId": event["eventId"].upper(), "updatedAt": "2026-12-10T04:00:01.1234567Z"}
        self.assertEqual(self.submit(retry, machine="NEW-PC").status_code, 200)

        conflict = {**event, "toVersion": "1.4.18.81"}
        self.assertEqual(self.submit(self.event(), conflict).status_code, 409)
        self.assertEqual(self.submit(conflict, key=SECOND_DEVICE_KEY, machine="OLD-PC").status_code, 200)
        items = self.query(machine="old-pc")["items"]
        self.assertEqual(len(items), 2)
        self.assertEqual({row["toVersion"] for row in items}, {"1.4.18.80", "1.4.18.81"})
        self.assertEqual({row["machineName"] for row in items}, {"OLD-PC"})
        self.assertEqual(len({row["deviceId"] for row in items}), 2)

    def test_installed_operations_are_atomic_retryable_and_independent_of_downloads(self):
        operation = str(uuid4())
        older_operation = str(uuid4())
        app = self.event()
        plugin = self.event(componentType="plugin", componentId="Fixture.Plugin", fromVersion=None, toVersion="3.1")
        old_plugin = self.event(componentType="plugin", componentId="Fixture.Plugin", fromVersion="2.0",
                                toVersion="3.0", updatedAt="2026-12-10T04:00:00Z")
        sent = self.submit_install(operation, app, plugin, machine="INSTALL-PC")
        self.assertEqual(sent.status_code, 200)
        self.assertEqual(sent.json, {"accepted": 2})
        retry = self.submit_install(operation.upper(), plugin, app, machine="RETRY-PC")
        self.assertEqual(retry.status_code, 200)
        self.assertEqual(retry.json, sent.json)
        self.assertEqual(self.submit_install(operation, app).status_code, 409)
        self.assertEqual(self.submit_install(operation, app, {**plugin, "toVersion": "3.2"}).status_code, 409)
        self.assertEqual(self.submit_install(older_operation, old_plugin, machine="INSTALL-PC").status_code, 200)
        self.assertEqual(self.submit_install(operation, app, key=SECOND_DEVICE_KEY, machine="INSTALL-PC").status_code, 200)
        device_id = hashlib.sha256(DEVICE_KEY.encode()).hexdigest()
        page = {"view": "timeline", "machine": device_id.upper(), "pageSize": 1}
        first = self.query(**page, page=1)
        self.assertEqual(first["total"], 2)
        self.assertEqual(first["items"], [{
            "kind": "installed", "operationId": operation, "completedAt": "2026-12-10T04:00:01.1234567Z",
            "reportIp": "127.0.0.1", "reportLocation": None,
            "components": [
                {"componentType": "app", "componentId": "ColorVision", "fromVersion": "1.4.18.79",
                 "toVersion": "1.4.18.80"},
                {"componentType": "plugin", "componentId": "Fixture.Plugin", "fromVersion": None, "toVersion": "3.1"},
            ],
        }])
        self.assertEqual(self.query(**page, page=2)["items"][0]["operationId"], older_operation)
        self.assertEqual(self.query(**page, page=3)["items"], [])
        self.assertEqual(self.query(machine=device_id)["total"], 0)
        summary = self.query(DEVICES_PATH, machine=device_id)["items"][0]
        self.assertEqual(summary["machineName"], "INSTALL-PC")
        self.assertEqual((summary["downloadCount"], summary["requestCount"]), (0, 0))
        self.assertEqual(self.query(DEVICES_PATH, machine="INSTALL-PC", machineMatch="exact")["total"], 2)

    @patch("db.repositories.update_history.lookup_update_ip_location", return_value="中国 · 北京市 · 中国联通")
    def test_install_records_only_first_server_observed_report_source(self, lookup):
        operation = str(uuid4())
        event = self.event()
        first = self.submit_install(
            operation, event, address="::ffff:198.51.100.42", deviceIp="192.0.2.3",
            reportIp="203.0.113.8", reportLocation="伪造地址",
            headers={"X-Forwarded-For": "203.0.113.9", "Forwarded": "for=203.0.113.9"},
        )
        self.assertEqual(first.status_code, 200)
        retry = self.submit_install(operation, event, address="2001:db8::5", deviceIp="192.0.2.4")
        self.assertEqual(retry.status_code, 200)
        device_id = hashlib.sha256(DEVICE_KEY.encode()).hexdigest()
        [row] = self.query(view="timeline", machine=device_id)["items"]
        self.assertEqual(row["reportIp"], "198.51.100.42")
        self.assertEqual(row["reportLocation"], "中国 · 北京市 · 中国联通")
        lookup.assert_called_once_with("198.51.100.42")
        self.assertNotIn("deviceIp", row)
        summary = self.query(DEVICES_PATH, machine=device_id)["items"][0]
        self.assertNotIn("reportIp", summary)
        self.assertNotIn("reportLocation", summary)
        self.assertNotIn("latestUpdateSource", summary)
        self.assertNotIn("fallbackCheckSource", summary)
        self.assertNotIn("installedAppVersionAfterReport", summary)
        [device] = self.query(DEVICES_PATH, includeUpdateSource="true")["items"]
        self.assertEqual(device["installedAppVersionAfterReport"], "1.4.18.80")
        self.assertIsNone(device["fallbackCheckSource"])
        self.assertEqual(device["latestUpdateSource"], {
            "kind": "installed", "updatedAt": row["completedAt"], "reportIp": "198.51.100.42",
            "reportLocation": "中国 · 北京市 · 中国联通",
        })
        lookup.assert_called_once()

    @patch("db.repositories.update_history.datetime")
    def test_device_separates_newer_app_install_from_last_version_report(self, clock):
        clock.now.return_value = datetime(2026, 12, 10, 4, 0, 2, tzinfo=timezone.utc)
        device_id = hashlib.sha256(DEVICE_KEY.encode()).hexdigest()

        def device():
            [item] = self.query(DEVICES_PATH, machine=device_id, includeUpdateSource="true", componentType="plugin")["items"]
            return item

        self.record_request(device_id, "2026-12-10T04:00:01.123456+00:00", component="plugin", client_version="1.4.18.125")
        app = self.event(fromVersion="1.4.18.125", toVersion="1.4.18.186")
        plugin = self.event(componentType="plugin", componentId="Fixture.Plugin", toVersion="2.0")
        self.assertEqual(self.submit(app).status_code, 200)
        self.assertIsNone(device()["installedAppVersionAfterReport"])
        self.assertEqual(self.submit_install(str(uuid4()), plugin, app).status_code, 200)
        later = self.event(componentType="plugin", componentId="Fixture.Plugin", updatedAt="2026-12-10T05:00:00Z")
        self.assertEqual(self.submit_install(str(uuid4()), later).status_code, 200)
        self.record_request(device_id, "2026-12-10T06:00:00+00:00", component="plugin")
        item = device()
        self.assertEqual(item["lastReportedAppVersion"], "1.4.18.125")
        self.assertEqual(item["installedAppVersionAfterReport"], "1.4.18.186")

        # A new report can also reflect a manual rollback. An older receipt must not override it.
        self.record_request(device_id, "2026-12-10T07:00:00+00:00", client_version="1.4.18.120")
        item = device()
        self.assertEqual(item["lastReportedAppVersion"], "1.4.18.120")
        self.assertIsNone(item["installedAppVersionAfterReport"])

    @patch("db.repositories.update_requests.lookup_update_ip_location", return_value="中国 · 上海市")
    @patch("db.repositories.update_history.lookup_update_ip_location", return_value="中国 · 北京市")
    @patch("db.repositories.update_history.datetime")
    def test_version_records_retain_each_check_and_use_first_receipt_even_for_downgrades(self, clock, *_):
        device = hashlib.sha256(DEVICE_KEY.encode()).hexdigest()
        params = {"machine": device, "view": "versions", "pageSize": 2}
        self.assertEqual(self.client.get(ADMIN_PATH, query_string=params).status_code, 401)
        for invalid in ({"machine": "UNIT-PC"}, {"machine": ""}, {"componentType": "plugin"}):
            response = self.client.get(ADMIN_PATH, headers=self.history_headers, query_string={**params, **invalid})
            self.assertEqual(response.status_code, 400)
        stamp = "2026-12-10T07:00:00+00:00"
        self.record_request(device, stamp, client_version="1.4.18.186", report_ip="192.0.2.1")
        self.record_request(device, stamp, client_version="1.4.18.186", report_ip="192.0.2.2", status=304)
        self.record_request("b" * 64, stamp, client_version="1.2.3", report_ip="192.0.2.3")
        self.record_request(device, stamp, component="plugin", client_version="1.4.18.186")
        self.record_request(device, stamp, kind="full")
        self.assertEqual(self.submit(self.event()).status_code, 200)

        # Installation clocks can lag the server. Accept the most recently received version, even if lower.
        clock.now.return_value = datetime(2026, 12, 10, 8, tzinfo=timezone.utc)
        upgrade = self.event(toVersion="1.4.18.187", updatedAt="2026-12-10T09:00:00Z")
        first = str(uuid4())
        self.assertEqual(self.submit_install(first, upgrade, address="192.0.2.4").status_code, 200)
        clock.now.return_value = datetime(2026, 12, 10, 8, 1, tzinfo=timezone.utc)
        downgrade = self.event(fromVersion="1.4.18.187", toVersion="1.4.18.125")
        plugin = self.event(componentType="plugin", componentId="Fixture.Plugin")
        self.assertEqual(self.submit_install(str(uuid4()), downgrade, plugin, address="192.0.2.5").status_code, 200)
        clock.now.return_value = datetime(2026, 12, 10, 8, 2, tzinfo=timezone.utc)
        self.assertEqual(self.submit_install(first, upgrade, address="192.0.2.6").status_code, 200)
        [overview] = self.query(DEVICES_PATH, machine=device, includeUpdateSource="true")["items"]
        self.assertEqual(overview["installedAppVersionAfterReport"], "1.4.18.125")
        first_page, second_page = (self.query(**params, page=page) for page in (1, 2))
        self.assertEqual(first_page["total"], 4)
        self.assertEqual([(item["kind"], item["version"], item["reportIp"]) for item in
                          first_page["items"] + second_page["items"]], [
            ("installed", "1.4.18.125", "192.0.2.5"), ("installed", "1.4.18.187", "192.0.2.4"),
            ("check", "1.4.18.186", "192.0.2.2"), ("check", "1.4.18.186", "192.0.2.1"),
        ])
        self.assertEqual(first_page["items"][0]["recordedAt"], "2026-12-10T08:01:00.0000000Z")
        self.assertEqual(first_page["items"][0]["timeSource"], "received")
        self.assertEqual(first_page["items"][0]["reportLocation"], "中国 · 北京市")
        self.assertEqual(second_page["items"][0]["reportLocation"], "中国 · 上海市")
        self.assertEqual(self.query(**params, before=stamp)["total"], 2)
        self.assertEqual(self.query(**params, page=3)["items"], [])

    @patch("db.repositories.update_requests.lookup_update_ip_location", return_value="中国 · 上海市")
    def test_missing_baseline_ip_shows_separate_latest_check_without_rewriting_history(self, _lookup):
        device_id = "a" * 64
        version = "1.4.18.108"
        self.record_request(device_id, "2026-12-11T07:59:50+00:00", client_version=version)
        self.record_request(device_id, "2026-12-24T09:40:48+00:00", client_version=version, report_ip="192.0.2.1")
        self.record_request(device_id, "2026-12-25T09:40:48+00:00", client_version=version, report_ip="192.0.2.2", status=304)
        self.record_request(device_id, "2026-12-25T09:41:00+00:00", component="plugin", client_version=version)
        self.record_request("b" * 64, "2026-12-25T09:42:00+00:00", client_version=version, report_ip="192.0.2.3")
        [item] = self.query(DEVICES_PATH, machine=device_id, includeUpdateSource="true")["items"]
        self.assertEqual(item["latestUpdateSource"], {
            "kind": "baseline", "updatedAt": "2026-12-11T07:59:50.0000000Z", "reportIp": None, "reportLocation": None,
        })
        self.assertEqual(item["fallbackCheckSource"], {
            "requestedAt": "2026-12-25T09:40:48+00:00", "reportIp": "192.0.2.2", "reportLocation": "中国 · 上海市",
        })
        [baseline] = self.query(view="timeline", machine=device_id)["items"]
        self.assertIsNone(baseline["reportIp"])
        self.assertEqual(baseline["firstReportedAt"], "2026-12-11T07:59:50+00:00")

    def test_device_source_matches_latest_change_even_after_other_checks_or_downloads(self):
        device_id = hashlib.sha256(DEVICE_KEY.encode()).hexdigest()

        def source():
            [device] = self.query(DEVICES_PATH, machine=device_id, includeUpdateSource="true")["items"]
            return device["latestUpdateSource"]

        self.assertEqual(self.submit(self.event(updatedAt="2026-12-11T00:00:00Z")).status_code, 200)
        self.assertIsNone(source())
        self.record_request(device_id, "2026-12-10T03:00:00+00:00", client_version="1.4.18.79", report_ip="192.0.2.1")
        self.assertEqual(source(), {
            "kind": "baseline", "updatedAt": "2026-12-10T03:00:00.0000000Z",
            "reportIp": "192.0.2.1", "reportLocation": None,
        })
        self.assertEqual(self.submit_install(str(uuid4()), self.event(), address="192.0.2.2").status_code, 200)
        self.record_request(device_id, "2026-12-10T04:10:00+00:00", client_version="1.4.18.80", report_ip="192.0.2.3")
        self.assertEqual(source()["reportIp"], "192.0.2.2")
        [device] = self.query(DEVICES_PATH, machine=device_id, includeUpdateSource="true")["items"]
        self.assertIsNone(device["fallbackCheckSource"])
        self.record_request(device_id, "2026-12-10T05:00:00+00:00", client_version="1.4.18.81", report_ip="2001:db8::4")
        self.record_request(device_id, "2026-12-10T05:02:00+00:00", client_version="1.4.18.81", report_ip="192.0.2.5")
        self.record_request(device_id, "2026-12-10T06:00:00+00:00", client_version="1.4.18.82", status=503)
        self.assertEqual(source(), {
            "kind": "observed", "updatedAt": "2026-12-10T05:00:00.0000000Z",
            "reportIp": "2001:db8::4", "reportLocation": None,
        })
        self.record_request(device_id, "2026-12-10T07:00:00+00:00", client_version="1.4.18.80")
        self.assertIsNone(source()["reportIp"])

    def test_device_source_does_not_mistake_initial_observation_for_a_later_update(self):
        device_id = hashlib.sha256(DEVICE_KEY.encode()).hexdigest()
        self.assertEqual(self.submit_install(str(uuid4()), self.event(), address="192.0.2.2").status_code, 200)
        self.record_request(device_id, "2026-12-10T06:00:00+00:00", client_version="1.4.18.80", report_ip="192.0.2.3")
        self.record_request("b" * 64, "2026-12-10T07:00:00+00:00", client_version="1.4.18.80", report_ip="192.0.2.4")
        first, second = self.query(DEVICES_PATH, includeUpdateSource="true")["items"]
        self.assertEqual(first["latestUpdateSource"]["reportIp"], "192.0.2.4")
        self.assertEqual(second["latestUpdateSource"]["reportIp"], "192.0.2.2")

    def test_installed_report_validation_and_history_permissions(self):
        operation = str(uuid4())
        event = self.event()
        plugin = self.event(componentType="plugin", componentId="Fixture.Plugin")
        self.assertEqual(self.submit_install(operation, event, key="").status_code, 401)
        for operation_id, components, extra in (
            ("not-a-uuid", [event], {}),
            (operation, [], {}),
            (operation, [event], {"events": [event]}),
            (operation, [event, {**plugin, "updatedAt": "2026-12-10T04:05:00Z"}], {}),
            (operation, [event, {**plugin, "eventId": event["eventId"]}], {}),
            (operation, [event, {**event, "eventId": str(uuid4())}], {}),
            (operation, [{**event, "fromVersion": DEVICE_KEY}], {}),
        ):
            with self.subTest(operation_id=operation_id, component_count=len(components), extra=extra):
                self.assertEqual(self.submit_install(operation_id, *components, **extra).status_code, 400)
        device_id = hashlib.sha256(DEVICE_KEY.encode()).hexdigest()
        params = {"view": "timeline", "machine": device_id}
        self.assertEqual(self.client.get(ADMIN_PATH, query_string=params).status_code, 401)
        for invalid in ({"machine": "UNIT-PC"}, {"view": "unknown"}, {"componentType": "plugin"}):
            result = self.client.get(
                ADMIN_PATH, headers=self.history_headers, query_string={**params, **invalid},
            )
            self.assertEqual(result.status_code, 400)
        self.assertEqual(self.query(**params)["total"], 0)
        components = [
            self.event(componentType="plugin", componentId=f"Fixture.Plugin{index}")
            for index in range(51)
        ]
        installed = self.submit_install(operation, *components)
        self.assertEqual(installed.status_code, 200)
        self.assertEqual(installed.json["accepted"], 51)
        [row] = self.query(**params)["items"]
        self.assertEqual(len(row["components"]), 51)

    @patch("db.repositories.update_requests.lookup_update_ip_location")
    def test_timeline_observed_runs_ignore_nonobservations_and_preserve_same_time_rollback(self, lookup):
        device_id = "a" * 64
        locations = {"192.0.2.42": "中国 · 合肥市", "198.51.100.50": "中国 · 深圳市", "198.51.100.51": "中国 · 南京市"}
        lookup.side_effect = locations.get
        for at, version, details in (
            ("01:08:00", "1.4.18.108", {}),
            ("01:39:00", "1.4.18.108", {"status": 304, "report_ip": "192.0.2.42"}),
            ("02:01:00", "1.4.18.109", {"component": "plugin"}),
            ("02:02:00", "1.4.18.109", {"kind": "full"}),
            ("02:03:00", "1.4.18.109", {"status": 500}),
            ("02:04:00", None, {}),
            ("10:23:00", "1.4.18.110", {"report_ip": "198.51.100.50"}),
            ("10:25:00", "1.4.18.110", {"status": 304, "report_ip": "198.51.100.51"}),
            ("10:25:00", "1.4.18.108", {}),
        ):
            self.record_request(device_id, f"2026-12-11T{at}+00:00", client_version=version, **details)
        self.record_request("b" * 64, "2026-12-11T02:00:00+00:00", client_version="1.4.18.109")
        self.assertEqual([call.args[0] for call in lookup.call_args_list], list(locations))
        lookup.reset_mock()
        params = {"machine": device_id.upper(), "view": "timeline", "pageSize": 1}
        expected = (
            ("1.4.18.108", "1.4.18.110", "10:25:00", "10:25:00", None),
            ("1.4.18.110", "1.4.18.108", "10:23:00", "10:25:00", "198.51.100.50"),
            ("1.4.18.108", None, "01:08:00", "01:39:00", None),
        )
        for page, (version, previous, first, last, report_ip) in enumerate(expected, start=1):
            with self.subTest(page=page):
                result = self.query(**params, page=page)
                self.assertEqual(result["total"], 3)
                [item] = result["items"]
                self.assertEqual((item["kind"], item["version"], item["previousVersion"]), ("observed", version, previous))
                self.assertEqual(item["firstReportedAt"], f"2026-12-11T{first}+00:00")
                self.assertEqual(item["lastReportedAt"], f"2026-12-11T{last}+00:00")
                self.assertEqual(item["reportIp"], report_ip)
                self.assertEqual(item["reportLocation"], locations.get(report_ip))
        lookup.assert_not_called()

    def test_timeline_collapses_only_matching_installs_before_runtime_observation(self):
        device_id = hashlib.sha256(DEVICE_KEY.encode()).hexdigest()
        for reported_at, version in (
            ("09:00", "1.4.18.108"),
            ("09:30", "1.4.18.108"),
            ("10:03", "1.4.18.110"),
            ("10:08", "1.4.18.110"),
            ("10:10", "1.4.18.107"),
        ):
            self.record_request(device_id, f"2026-12-11T{reported_at}:00+00:00", client_version=version)
        match = str(uuid4())
        plugin = str(uuid4())
        too_late = str(uuid4())
        for operation, event in (
            (match, self.event(fromVersion="1.4.18.108", toVersion="1.4.18.110",
                               updatedAt="2026-12-11T18:03:00+08:00")),
            (plugin, self.event(componentType="plugin", componentId="Fixture.Plugin",
                                fromVersion="1.4.18.110", toVersion="1.4.18.107", updatedAt="2026-12-11T10:09:00Z")),
            (too_late, self.event(fromVersion="1.4.18.110", toVersion="1.4.18.107",
                                  updatedAt="2026-12-11T10:10:00.0000001Z")),
        ):
            self.assertEqual(self.submit_install(operation, event).status_code, 200)
        query = {"view": "timeline", "machine": device_id, "pageSize": 2}
        newest, second, third = (self.query(**query, page=page) for page in range(1, 4))
        self.assertEqual([page["total"] for page in (newest, second, third)], [5, 5, 5])
        self.assertEqual(newest["items"][0]["operationId"], too_late)
        observed_change = newest["items"][1]
        self.assertEqual((observed_change["kind"], observed_change["previousVersion"], observed_change["version"]),
                         ("observed", "1.4.18.110", "1.4.18.107"))
        self.assertEqual([item["operationId"] for item in second["items"]], [plugin, match])
        baseline = third["items"][0]
        self.assertEqual((baseline["kind"], baseline["previousVersion"], baseline["version"]),
                         ("observed", None, "1.4.18.108"))
        self.assertEqual(baseline["firstReportedAt"], "2026-12-11T09:00:00+00:00")
        self.assertEqual(baseline["lastReportedAt"], "2026-12-11T09:30:00+00:00")

    def test_machine_aliases_literal_search_and_stable_pagination(self):
        version = "1.4.18.80"
        app_event = self.event(fromVersion=version, toVersion=version)
        plugin_event = self.event(componentType="plugin", componentId="Fixture.Plugin", fromVersion=None, toVersion="2.0.0")
        unrelated = self.event(fromVersion="1.5", toVersion="1.4")
        self.assertEqual(self.submit(app_event, machine="站位%_!OLD").status_code, 200)
        self.assertEqual(self.submit(plugin_event, machine="站位-NEW").status_code, 200)
        self.assertEqual(self.submit(unrelated, key=SECOND_DEVICE_KEY, machine="站位XYZ!OLD").status_code, 200)
        machine_id = hashlib.sha256(DEVICE_KEY.encode("utf-8")).hexdigest()

        old_name = self.query(machine="%_!")
        self.assertEqual(old_name, self.query(machine="站位-new"))
        self.assertEqual(old_name, self.query(machine=machine_id.upper()))
        self.assertEqual(old_name["total"], 2)
        first = self.query(machine=machine_id, pageSize=1)
        second = self.query(machine=machine_id, page=2, pageSize=1)
        self.assertEqual(first["total"], second["total"])
        self.assertEqual(first["items"] + second["items"], old_name["items"])
        self.assertEqual([item["eventId"] for item in old_name["items"]], sorted(
            (app_event["eventId"], plugin_event["eventId"]), reverse=True,
        ))
        self.assertEqual(self.query(machine=machine_id, page=3, pageSize=1)["items"], [])

        plugin_items = self.query(machine="%_!", componentType="plugin")["items"]
        self.assertEqual(plugin_items, [{
            "deviceId": machine_id, "machineName": "站位-NEW", "eventId": plugin_event["eventId"],
            "componentType": "plugin", "componentId": "Fixture.Plugin", "fromVersion": None,
            "toVersion": "2.0.0", "updatedAt": "2026-12-10T04:00:01.1234567Z",
        }])

    def test_both_admin_tabs_accept_machine_names_through_255_characters(self):
        self.ctx.active_config["access_analytics_enabled"] = True
        for name, key in (("工" * 129, DEVICE_KEY), ("\U0001f600" * 255, SECOND_DEVICE_KEY)):
            with self.subTest(length=len(name)):
                device = hashlib.sha256(key.encode("utf-8")).hexdigest()
                check = self.client.get("/api/app/latest-version", headers={
                    "X-Update-Device-Id": device, "X-Update-Machine": quote(name),
                })
                self.assertEqual(check.status_code, 200)
                self.assertEqual(self.submit(self.event(), machine=name, key=key).status_code, 200)
                self.assertTrue(self.ctx.access_recorder.flush())
                for path in (ADMIN_PATH, REQUESTS_PATH):
                    response = self.client.get(
                        path, query_string={"machine": name, "page": "", "pageSize": ""}, headers=self.history_headers,
                    )
                    self.assertEqual(response.status_code, 200)
                    self.assertEqual(response.headers["Cache-Control"], "no-store")
                    self.assertEqual((response.json["page"], response.json["pageSize"]), (1, 50))
                    self.assertEqual(response.json["total"], 1)
                    self.assertEqual(response.json["items"][0]["machineName"], name)
                    self.assertEqual(response.json["items"][0]["deviceId"], device)

    def test_overlong_headers_keep_version_checks_available_without_a_machine_label(self):
        self.ctx.active_config["access_analytics_enabled"] = True
        device = "a" * 64
        for name in ("a" * 256, "\U0001f600" * 256):
            with self.subTest(name_length=len(name), encoded_length=len(quote(name))):
                check = self.client.get("/api/app/latest-version", headers={
                    "X-Update-Device-Id": device, "X-Update-Machine": quote(name),
                })
                self.assertEqual(check.status_code, 200)
                self.assertEqual(self.submit(self.event(), machine=name).status_code, 400)
                for path in (ADMIN_PATH, REQUESTS_PATH):
                    response = self.client.get(path, query_string={"machine": name}, headers=self.history_headers)
                    self.assertEqual(response.status_code, 400)
        self.assertTrue(self.ctx.access_recorder.flush())
        by_id = self.client.get(REQUESTS_PATH, query_string={"machine": device}, headers=self.history_headers)
        self.assertEqual(by_id.status_code, 200)
        self.assertEqual(by_id.json["total"], 2)
        self.assertTrue(all(row["machineName"] is None for row in by_id.json["items"]))

    def test_device_summary_combines_requests_and_receipts_without_counting_anonymous_sources(self):
        device_id = hashlib.sha256(DEVICE_KEY.encode("utf-8")).hexdigest()
        reported_source = "9" * 24
        self.record_request(device_id, "2026-12-10T04:00:01+00:00", machine="OLD%_!STATION", client_version="1.4.18.79")
        self.record_request(
            device_id, "2026-12-10T04:00:01.123456+00:00", machine="EARLIER", component="plugin", client_version="1.4.18.80",
        )
        self.record_request(device_id, "2026-12-10T04:00:01.123457+00:00", machine=" ")
        self.record_request(None, "2026-12-10T05:00:00+00:00", source_hint=device_id)
        self.record_request("", "2026-12-10T06:00:00+00:00", source_hint=reported_source)
        event = self.event(updatedAt="2026-12-10T04:00:01.1234567Z")
        self.assertEqual(self.submit(event, machine="NEW-STATION").status_code, 200)
        self.assertEqual(self.submit(event, machine="RETRY-NAME").status_code, 200)

        result = self.query(DEVICES_PATH, machine="%_!")
        self.assertEqual(result, {
            "total": 1, "page": 1, "pageSize": 50, "items": [{
                "deviceId": device_id, "machineName": "NEW-STATION", "requestCount": 3, "downloadCount": 1,
                "lastRequestAt": "2026-12-10T04:00:01.1234570Z",
                "lastDownloadAt": "2026-12-10T04:00:01.1234567Z", "lastReportedAppVersion": "1.4.18.80",
                "latestDownload": {
                    "updatedAt": "2026-12-10T04:00:01.1234567Z", "componentType": "app", "componentId": "ColorVision",
                    "fromVersion": "1.4.18.79", "toVersion": "1.4.18.80",
                },
            }],
        })
        self.assertEqual(self.query(DEVICES_PATH), result)
        self.assertEqual(self.query(DEVICES_PATH, machine=device_id.upper()), result)
        self.assertEqual(self.query(DEVICES_PATH, machine=reported_source)["total"], 0)
        self.assertEqual(self.query(DEVICES_PATH, machine="xyz!")["total"], 0)

    def test_device_summary_scopes_counts_but_matches_names_and_versions_across_components(self):
        device_id = hashlib.sha256(DEVICE_KEY.encode("utf-8")).hexdigest()
        self.record_request(device_id, "2026-12-10T03:00:00+00:00", machine="Ä-STATION-OLD", client_version="1.4.18.60")
        self.record_request(
            device_id, "2026-12-10T04:00:00+00:00", machine="STATION-CURRENT", component="plugin", client_version="1.4.18.81",
        )
        self.record_request("b" * 64, "2026-12-10T05:00:00+00:00", machine="Ä-STATION-OLD")
        app_receipt = self.event(updatedAt="2026-12-10T03:00:00.0000001Z")
        plugin_receipt = self.event(
            updatedAt="2026-12-10T04:00:00.0000001Z", componentType="plugin", componentId="Fixture.Plugin",
        )
        self.assertEqual(self.submit(app_receipt, machine="STATION-APP").status_code, 200)
        self.assertEqual(self.submit(plugin_receipt, machine="STATION-LAST").status_code, 200)

        plugin = self.query(DEVICES_PATH, machine="Ä-station-old", componentType="plugin")
        self.assertEqual(plugin["total"], 1)
        self.assertEqual(plugin["items"], [{
            "deviceId": device_id, "machineName": "STATION-LAST", "requestCount": 1, "downloadCount": 1,
            "lastRequestAt": "2026-12-10T04:00:00.0000000Z",
            "lastDownloadAt": "2026-12-10T04:00:00.0000001Z", "lastReportedAppVersion": "1.4.18.81",
            "latestDownload": {
                "updatedAt": "2026-12-10T04:00:00.0000001Z", "componentType": "plugin", "componentId": "Fixture.Plugin",
                "fromVersion": "1.4.18.79", "toVersion": "1.4.18.80",
            },
        }])
        app = self.query(DEVICES_PATH, machine="station-last", componentType="app")
        self.assertEqual(app["items"], [{
            **plugin["items"][0], "lastRequestAt": "2026-12-10T03:00:00.0000000Z",
            "lastDownloadAt": "2026-12-10T03:00:00.0000001Z",
            "latestDownload": {
                "updatedAt": "2026-12-10T03:00:00.0000001Z", "componentType": "app", "componentId": "ColorVision",
                "fromVersion": "1.4.18.79", "toVersion": "1.4.18.80",
            },
        }])
        all_components = self.query(DEVICES_PATH, machine=device_id)["items"][0]
        self.assertEqual(all_components["lastDownloadAt"], plugin["items"][0]["lastDownloadAt"])
        self.assertEqual(all_components["latestDownload"], app["items"][0]["latestDownload"])

    def test_machine_ip_view_groups_before_paging_and_keeps_each_identity_searchable(self):
        direct, relay = "a" * 64, "b" * 64
        for device_id, name, ip, minute in (
            (direct, "Factory-PC", "192.0.2.1", 1),
            ("c" * 64, "Factory-PC", "192.0.2.2", 2),
            ("d" * 64, "Another-PC", "192.0.2.1", 3),
            ("e" * 64, "Factory-PC", None, 4),
            ("f" * 64, "Factory-PC", None, 5),
            ("1" * 64, None, "192.0.2.1", 6),
            ("2" * 64, None, "192.0.2.1", 7),
            (relay, "FACTORY-PC", "192.0.2.1", 8),
        ):
            self.record_request(device_id, f"2026-12-10T04:{minute:02}:00+00:00", machine=name,
                                report_ip=ip, client_version="1.4.18.199" if device_id == relay else "1.4.18.202")
        query = {"groupBy": "machineIp", "pageSize": 1}
        first = self.query(DEVICES_PATH, **query)
        self.assertEqual(first["total"], 7)
        [group] = first["items"]
        self.assertEqual(group["deviceId"], relay)
        self.assertTrue(group["grouped"])
        self.assertNotIn("members", group)
        self.assertNotIn(direct, json.dumps(group))
        self.assertEqual(group["requestCount"], 2)
        self.assertEqual(group["lastReportedAppVersion"], "1.4.18.199")
        self.assertEqual(group["lastRequestAt"], "2026-12-10T04:08:00.0000000Z")
        self.assertEqual(self.query(DEVICES_PATH, page=2, **query)["items"][0]["deviceId"], "2" * 64)
        self.assertEqual(self.query(DEVICES_PATH, page=8, **query)["items"], [])
        self.assertEqual(self.query(DEVICES_PATH, machine="factory-pc", machineMatch="exact", **query)["total"], 4)
        self.assertEqual(self.query(DEVICES_PATH, machine=direct, **query)["items"], [group])
        [exact] = self.query(DEVICES_PATH, machine=direct)["items"]
        self.assertNotIn("grouped", exact)
        self.assertEqual(exact["requestCount"], 1)
        self.assertEqual(self.query(DEVICES_PATH, includeUpdateSource="true")["total"], 8)

    @patch("db.repositories.update_history.datetime")
    def test_machine_ip_view_uses_displayed_fallback_and_latest_receipt_and_counts_feedback_once(self, clock):
        clock.now.return_value = datetime(2026, 12, 10, 7, tzinfo=timezone.utc)
        direct = hashlib.sha256(DEVICE_KEY.encode()).hexdigest()
        relay = hashlib.sha256(SECOND_DEVICE_KEY.encode()).hexdigest()
        ip = "192.0.2.9"
        self.record_request(direct, "2026-12-10T04:00:00+00:00", machine="UNIT-PC", client_version="1.4.18.202")
        self.record_request(direct, "2026-12-10T05:00:00+00:00", machine="UNIT-PC", client_version="1.4.18.202", report_ip=ip)
        self.record_request(relay, "2026-12-10T03:00:00+00:00", machine="UNIT-PC", client_version="1.4.18.183", report_ip=ip)
        self.record_request(direct, "2026-12-10T06:00:00+00:00", component="plugin")
        latest = self.event(updatedAt="2026-12-10T06:00:00Z", toVersion="1.4.18.199")
        self.assertEqual(self.submit(self.event(), key=DEVICE_KEY).status_code, 200)
        self.assertEqual(self.submit(latest, key=SECOND_DEVICE_KEY).status_code, 200)
        self.assertEqual(self.submit_install(str(uuid4()), latest, key=SECOND_DEVICE_KEY, address=ip).status_code, 200)
        for device_id in (relay, direct, direct, None):
            data = {"message": "sample", "machineName": "UNIT-PC"}
            if device_id:
                data["updateDeviceId"] = device_id
            self.assertEqual(self.client.post("/api/feedback", data=data).status_code, 201)
        query = {"groupBy": "machineIp", "includeUpdateSource": "true", "includeFeedback": "true"}
        auth = self.bearer(HISTORY_SCOPE + ",feedback:read")
        [group] = self.client.get(DEVICES_PATH, query_string=query, headers=auth).json["items"]
        self.assertEqual(group["requestCount"], 4)
        self.assertEqual(group["downloadCount"], 2)
        self.assertEqual(group["latestDownload"]["toVersion"], "1.4.18.199")
        self.assertEqual(group["installedAppVersionAfterReport"], "1.4.18.199")
        self.assertEqual(group["feedbackSummary"], {"count": 3, "legacyCount": 1})
        pending = self.client.get(DEVICES_PATH, query_string={**query, "view": "legacy"}, headers=auth)
        self.assertEqual(pending.json["total"], 0)  # Two update sources, one visible row.
        self.assertEqual(group["deviceId"], relay)
        linked = {"machine": relay, "groupBy": "machineIp"}
        self.assertEqual(self.query(REQUESTS_PATH, **linked)["total"], 4)
        self.assertEqual(self.query(REQUESTS_PATH, componentType="plugin", **linked)["total"], 1)
        self.assertEqual(self.query(ADMIN_PATH, **linked)["total"], 2)
        self.assertEqual(self.query(ADMIN_PATH, view="versions", **linked)["total"], 4)
        timeline = self.query(ADMIN_PATH, view="timeline", **linked)
        self.assertEqual(timeline["total"], 3)
        self.assertEqual([row["kind"] for row in timeline["items"]], ["installed", "observed", "observed"])
        self.assertEqual(self.query(ADMIN_PATH, view="timeline", page=2, pageSize=1, **linked)["items"], timeline["items"][1:2])
        self.assertEqual(self.query(REQUESTS_PATH, machine=relay)["total"], 1)
        feedback_query = dict(linked, view="feedback", includeFeedback="true", pageSize=2)
        feedback = self.client.get(DEVICES_PATH, query_string=feedback_query, headers=auth)
        self.assertEqual(feedback.status_code, 200)
        self.assertEqual(feedback.json["total"], 3)
        self.assertEqual(len(feedback.json["items"]), 2)
        self.assertEqual(self.client.get(DEVICES_PATH, query_string=feedback_query, headers=self.history_headers).status_code, 403)
        self.assertEqual(self.client.get(DEVICES_PATH, query_string=feedback_query, headers=self.bearer("feedback:read")).status_code, 403)
        [restricted] = self.query(DEVICES_PATH, **query)["items"]
        self.assertNotIn("feedbackSummary", restricted)
        [plugin] = self.query(DEVICES_PATH, componentType="plugin", **query)["items"]
        self.assertEqual(plugin["deviceId"], direct)
        self.assertNotIn("grouped", plugin)

    def test_device_summary_keeps_same_name_devices_separate_and_pages_by_precise_activity(self):
        request_ids = ["a" * 64, "f" * 64]
        for device_id in request_ids:
            self.record_request(device_id, "2026-12-10T04:00:00.123456+00:00", machine="SAME-NAME")
        download_id = hashlib.sha256(SECOND_DEVICE_KEY.encode("utf-8")).hexdigest()
        self.assertEqual(self.submit(
            self.event(updatedAt="2026-12-10T04:00:00.1234561Z"), key=SECOND_DEVICE_KEY, machine="SAME-NAME",
        ).status_code, 200)

        result = self.query(DEVICES_PATH, machine="same-name")
        self.assertEqual(result["total"], 3)
        self.assertEqual([row["deviceId"] for row in result["items"]], [download_id, *request_ids])
        self.assertEqual([row["requestCount"] for row in result["items"]], [0, 1, 1])
        self.assertEqual([row["downloadCount"] for row in result["items"]], [1, 0, 0])
        self.assertIsNone(result["items"][0]["lastRequestAt"])
        self.assertIsNone(result["items"][0]["lastReportedAppVersion"])
        self.assertIsNone(result["items"][1]["lastDownloadAt"])
        self.assertIsNone(result["items"][1]["latestDownload"])
        for page, item in enumerate(result["items"], 1):
            part = self.query(DEVICES_PATH, machine="same-name", page=page, pageSize=1)
            self.assertEqual(part, {"items": [item], "total": 3, "page": page, "pageSize": 1})
        self.assertEqual(
            self.query(DEVICES_PATH, machine="same-name", page=4, pageSize=1), {"items": [], "total": 3, "page": 4, "pageSize": 1},
        )

    def test_complete_device_id_selects_only_that_device_in_summary_and_details(self):
        target = hashlib.sha256(DEVICE_KEY.encode("utf-8")).hexdigest()
        other = hashlib.sha256(SECOND_DEVICE_KEY.encode("utf-8")).hexdigest()
        source_hint = "be" * 12
        self.record_request(target, "2026-12-10T04:00:00+00:00", machine="Ä-PC", source_hint=source_hint)
        self.record_request(other, "2026-12-10T05:00:00+00:00", machine=target)
        self.assertEqual(self.submit(self.event(), machine="Ä-PC", key=DEVICE_KEY).status_code, 200)
        self.assertEqual(self.submit(self.event(), machine=target, key=SECOND_DEVICE_KEY).status_code, 200)

        for path in (DEVICES_PATH, REQUESTS_PATH, ADMIN_PATH):
            with self.subTest(path=path):
                result = self.query(path, machine=target.upper())
                self.assertEqual(result["total"], 1)
                self.assertEqual([item["deviceId"] for item in result["items"]], [target])
        for machine in ("Ä-pc", source_hint.upper()):
            self.assertEqual([item["deviceId"] for item in self.query(REQUESTS_PATH, machine=machine)["items"]], [target])
        by_name = self.query(DEVICES_PATH, machine=target.upper(), machineMatch="exact")
        self.assertEqual([item["deviceId"] for item in by_name["items"]], [other])

    def test_exact_machine_candidates_reuse_all_historical_names_without_substring_matches(self):
        device = hashlib.sha256(DEVICE_KEY.encode("utf-8")).hexdigest()
        other = hashlib.sha256(SECOND_DEVICE_KEY.encode("utf-8")).hexdigest()
        self.record_request(device, "2026-12-10T03:00:00+00:00", machine="Straße-PC", component="plugin")
        self.record_request(other, "2026-12-10T03:00:00+00:00", machine="Straße-PC0")
        self.record_request("e" * 64, "2026-12-10T03:00:00+00:00", machine="Straße-PC0")
        self.assertEqual(self.submit(self.event(), machine="RENAMED").status_code, 200)
        self.assertEqual(self.submit(self.event(), machine="Straße-PC", key=SECOND_DEVICE_KEY).status_code, 200)

        summary = self.query(DEVICES_PATH, machine="STRASSE-pc", machineMatch="exact")
        self.assertEqual(summary["total"], 2)
        self.assertEqual({row["machineName"] for row in summary["items"]}, {"RENAMED", "Straße-PC"})
        self.assertEqual(self.query(DEVICES_PATH, machine="TRASSE-pc", machineMatch="exact")["total"], 0)
        self.assertEqual(self.query(DEVICES_PATH, machine="TRASSE-pc0", machineMatch="exact")["total"], 0)
        self.assertEqual(self.query(DEVICES_PATH, machine="STRAße-PC")["total"], 3)
        invalid_mode = self.client.get(DEVICES_PATH, query_string={"machineMatch": "invalid"}, headers=self.history_headers)
        self.assertEqual(invalid_mode.status_code, 400)

    def test_feedback_snapshot_uses_the_last_app_download_at_or_before_the_timestamp(self):
        device = hashlib.sha256(DEVICE_KEY.encode("utf-8")).hexdigest()
        first = self.event(updatedAt="2026-12-10T04:00:01.1234566Z")
        boundary = self.event(updatedAt="2026-12-10T04:00:01.1234567Z", toVersion="1.4.18.81")
        later = self.event(updatedAt="2026-12-10T04:00:01.1234568Z", toVersion="1.4.18.82")
        plugin = self.event(updatedAt="2026-12-10T04:00:01.1234567Z", componentType="plugin", componentId="Fixture.Plugin")
        self.assertEqual(self.submit(first, boundary, later, plugin, machine="SAME-NAME").status_code, 200)
        self.assertEqual(self.submit(self.event(), machine="SAME-NAME", key=SECOND_DEVICE_KEY).status_code, 200)

        snapshot = self.query(machine=device, componentType="app", before="2026-12-10T12:00:01.1234567+08:00", pageSize=1)
        self.assertEqual(snapshot["total"], 2)
        self.assertEqual([row["eventId"] for row in snapshot["items"]], [boundary["eventId"]])
        self.assertEqual(self.query(machine=device, before="2026-12-10T04:00:01Z")["total"], 0)
        for bad_time in ("", "2026-12-10T04:00:01", "2026-12-10T04:00:01+29:00"):
            status = self.client.get(ADMIN_PATH, query_string={"before": bad_time}, headers=self.history_headers)
            self.assertEqual(status.status_code, 400)
        status = self.client.get(ADMIN_PATH, query_string={"before": "2026-12-10T04:00:00Z"}, headers=self.bearer("feedback:read"))
        self.assertEqual(status.status_code, 403)

    def test_feedback_counts_batched_on_page_require_both_permissions_and_exact_ids(self):
        device = hashlib.sha256(DEVICE_KEY.encode("utf-8")).hexdigest()
        other = hashlib.sha256(SECOND_DEVICE_KEY.encode("utf-8")).hexdigest()
        machine_name = "Straße-PC"
        self.assertEqual(self.submit(self.event(updatedAt="2026-12-10T04:00:01Z"), machine=machine_name).status_code, 200)
        self.assertEqual(self.submit(self.event(updatedAt="2026-12-10T04:00:00Z"), machine=machine_name, key=SECOND_DEVICE_KEY).status_code, 200)
        for name, update_device_id in (
            (machine_name, device), (machine_name, device), ("STRASSE-PC", None), ("STRASSE-PC-EXTRA", None),
        ):
            data = {"message": "fixture feedback", "machineName": name}
            if update_device_id:
                data["updateDeviceId"] = update_device_id
            self.assertEqual(self.client.post("/api/feedback", data=data, content_type="multipart/form-data").status_code, 201)
        auth = self.bearer(HISTORY_SCOPE + ",feedback:read")
        query = {"includeFeedback": "true"}
        with patch.object(self.ctx.feedback_inventory, "snapshot", wraps=self.ctx.feedback_inventory.snapshot) as scan:
            both = self.client.get(DEVICES_PATH, query_string=query, headers=auth)
            self.assertEqual(both.status_code, 200)
            counts = {row["deviceId"]: row["feedbackSummary"] for row in both.json["items"]}
            self.assertEqual(counts, {
                device: {"count": 2, "legacyCount": 1},
                other: {"count": 0, "legacyCount": 1},
            })
            scan.assert_called_once()
            updates_only = self.query(DEVICES_PATH, **query)
            self.assertTrue(all("feedbackSummary" not in row for row in updates_only["items"]))
            unrequested = self.client.get(DEVICES_PATH, headers=auth)
            self.assertTrue(all("feedbackSummary" not in row for row in unrequested.json["items"]))
            denied = self.client.get(DEVICES_PATH, query_string=query, headers=self.bearer("feedback:read"))
            self.assertEqual(denied.status_code, 403)
            scan.assert_called_once()
        second_page = self.client.get(DEVICES_PATH, query_string={**query, "page": 2, "pageSize": 1}, headers=auth).json
        self.assertEqual(second_page["total"], 2)
        self.assertEqual(second_page["items"][0]["feedbackSummary"], {"count": 0, "legacyCount": 1})

    def test_legacy_feedback_candidates_follow_the_displayed_name_and_require_a_name(self):
        renamed = "a" * 64
        unnamed = "b" * 64
        self.record_request(renamed, "2026-12-10T04:00:00+00:00", machine="EARLIER")
        self.record_request(renamed, "2026-12-10T04:00:01+00:00", machine="CURRENT")
        self.record_request(unnamed, "2026-12-10T04:00:02+00:00")
        for name in ("EARLIER", "EARLIER", "current", ""):
            data = {"message": "fixture feedback", "machineName": name}
            self.assertEqual(self.client.post("/api/feedback", data=data, content_type="multipart/form-data").status_code, 201)

        auth = self.bearer(HISTORY_SCOPE + ",feedback:read")
        result = self.client.get(DEVICES_PATH, query_string={"machine": "earlier", "includeFeedback": "true"}, headers=auth)
        self.assertEqual(result.status_code, 200)
        self.assertEqual(result.json["total"], 1)
        self.assertEqual(result.json["items"][0]["machineName"], "CURRENT")
        self.assertEqual(result.json["items"][0]["feedbackSummary"], {"count": 0, "legacyCount": 1})
        no_name = self.client.get(DEVICES_PATH, query_string={"machine": unnamed, "includeFeedback": "true"}, headers=auth)
        self.assertEqual(no_name.status_code, 200)
        self.assertIsNone(no_name.json["items"][0]["machineName"])
        self.assertEqual(no_name.json["items"][0]["feedbackSummary"], {"count": 0, "legacyCount": 0})

    def test_device_display_name_is_an_opt_in_feedback_field_for_the_current_machine(self):
        device_id = "a" * 64
        self.record_request(device_id, "2026-12-10T04:00:00+00:00", machine="ORIGINAL")
        self.record_request(device_id, "2026-12-10T04:00:01+00:00", machine="CURRENT")
        root = self.storage / "Feedback"
        root.mkdir(exist_ok=True)
        notes = root / "机器备注.md"
        notes.write_text(
            "| 机器名 | 客户 | 远程软件 | 远程设备代码 | 备注 | 信息记录日期 | 设备显示名 |\n"
            "| --- | --- | --- | --- | --- | --- | --- |\n"
            "| ORIGINAL | internal | internal | internal | internal | internal | 旧名 |\n"
            "| current | internal | internal | internal | internal | internal | 合成工位 |\n",
            encoding="utf-8-sig",
        )
        auth = self.bearer(HISTORY_SCOPE + ",feedback:read")
        query = {"machine": "ORIGINAL", "includeFeedback": "true"}
        response = self.client.get(DEVICES_PATH, query_string=query, headers=auth)
        self.assertEqual(response.json["items"][0]["feedbackSummary"], {
            "count": 0, "legacyCount": 0, "machineDisplayName": "合成工位",
        })
        self.assertNotIn("internal", response.get_data(as_text=True))
        self.assertNotIn("feedbackSummary", self.query(DEVICES_PATH, **query)["items"][0])
        self.assertNotIn("feedbackSummary", self.client.get(DEVICES_PATH, headers=auth).json["items"][0])
        notes.write_bytes(b"\xff")
        self.assertEqual(self.client.get(DEVICES_PATH, query_string=query, headers=auth).json["items"][0]["feedbackSummary"],
                         {"count": 0, "legacyCount": 0})

    def test_display_name_write_round_trips_markdown_without_touching_other_cells(self):
        device_id = "a" * 64
        self.record_request(device_id, "2026-12-10T04:00:00+00:00", machine="UNIT-PC")
        root = self.storage / "Feedback"
        root.mkdir(exist_ok=True)
        notes = root / "机器备注.md"
        text = ("\ufeff# 机器备注\r\n\r\n| 机器名 | 客户 | 远程软件 | 远程设备代码 | 备注 | 信息记录日期 | 设备显示名 |\r\n"
                "| --- | --- | --- | --- | --- | --- | --- |\r\n"
                "| unit-pc | client | private | private | memo | 2026-01-01 | 旧名称 |\r\n\r\n## Other notes\n")
        notes.write_bytes(text.encode())
        path = f"/api/admin/update-devices/{device_id}/display-name"
        payload = {"machineName": "UNIT-PC", "previousDisplayName": "旧名称", "displayName": "新名称"}
        auth = self.bearer(HISTORY_SCOPE + ",feedback:manage")
        self.assertEqual(self.client.put(path, json=payload).status_code, 401)
        for scope in (HISTORY_SCOPE, "feedback:manage", HISTORY_SCOPE + ",feedback:read"):
            self.assertEqual(self.client.put(path, json=payload, headers=self.bearer(scope)).status_code, 403)
        with self.client.session_transaction() as session:
            session.update(authenticated=True, username="operator", role="admin")
        self.assertEqual(self.client.put(path, json=payload, headers={"Origin": "http://localhost"}).status_code, 403)
        with self.client.session_transaction() as session:
            session.clear()
        for invalid in ("", "  ", "a|b", "x\ny", "x" * 81, "<img>", "[link]", None):
            response = self.client.put(path, json={**payload, "displayName": invalid}, headers=auth)
            self.assertEqual(response.status_code, 400)
        self.assertEqual(self.client.put(path, json={**payload, "machineName": "SOMEONE-ELSE"}, headers=auth).status_code, 409)
        self.assertEqual(self.client.put(path.replace(device_id, "b" * 64), json=payload, headers=auth).status_code, 404)
        self.assertEqual(notes.read_bytes(), text.encode())
        response = self.client.put(path, json=payload, headers=auth)
        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.json, {"changed": True, "machineDisplayName": "新名称"})
        self.assertEqual(notes.read_bytes(), text.replace("旧名称", "新名称").encode())
        payload["previousDisplayName"] = "新名称"
        self.assertFalse(self.client.put(path, json=payload, headers=auth).json["changed"])
        with closing(self.ctx.get_db()) as db:
            [audit] = db.execute("SELECT target_id, detail FROM audit_log WHERE action = 'device_display_name_update'")
            self.assertEqual(audit["target_id"], device_id)
            self.assertNotIn("新名称", str(audit["detail"]))
        external = text.replace("旧名称", "手动名称").encode()
        notes.write_bytes(external)
        self.assertEqual(self.client.put(path, json=payload, headers=auth).status_code, 409)
        self.assertEqual(notes.read_bytes(), external)
        result = self.client.get(DEVICES_PATH, query_string={"includeFeedback": "true"}, headers=auth)
        self.assertEqual(result.json["items"][0]["feedbackSummary"]["machineDisplayName"], "手动名称")

    def test_display_name_insert_is_atomic_and_requires_an_unambiguous_table(self):
        from services.feedback_admin import MachineNameConflict, update_machine_display_name
        root = self.storage / "Feedback"
        root.mkdir(exist_ok=True)
        notes = root / "机器备注.md"
        header = ("| 机器名 | 客户 | 远程软件 | 远程设备代码 | 备注 | 信息记录日期 | 设备显示名 |\n"
                  "| --- | --- | --- | --- | --- | --- | --- |\n")
        suffix = "\n## Other\n| A | B |\n"
        original = (header + suffix).encode()
        notes.write_bytes(original)
        payload = {"machineName": "NEW-PC", "previousDisplayName": None, "displayName": "新增工位"}
        with patch("services.feedback_admin.os.replace", side_effect=OSError("fixture")):
            with self.assertRaises(OSError):
                update_machine_display_name(self.storage, "NEW-PC", payload)
        self.assertEqual(notes.read_bytes(), original)
        self.assertFalse(list(root.glob(".machine-names.*")))
        update_machine_display_name(self.storage, "NEW-PC", payload)
        row = "| NEW-PC |  |  |  |  |  | 新增工位 |\n"
        self.assertEqual(notes.read_bytes(), (header + row + suffix).encode())
        for text in (header + row * 2, header + "| NEW-PC | private |\n", "## broken"):
            notes.write_bytes(text.encode())
            with self.assertRaises(MachineNameConflict):
                update_machine_display_name(self.storage, "NEW-PC", payload)
            self.assertEqual(notes.read_bytes(), text.encode())

    def test_feedback_only_devices_join_before_paging_without_manufacturing_update_activity(self):
        shared, only, peer, unknown = ("a" * 64, "b" * 64, "c" * 64, "d" * 64)
        self.record_request(shared, "2026-12-10T03:00:00+00:00", machine="CURRENT", client_version="1.2.3")
        # Pre-existing files must work on the first query, without a new upload or an update check.
        root = self.storage / "Feedback"
        for number, (device, machine, received) in enumerate((
            (shared, "OLDER", "2026-12-10T03:01:00Z"),
            (only, "LINE-5", "2026-12-10T11:02:00+08:00"),
            (only, "", "2026-12-10T03:03:00.000001Z"),
            (peer, "LINE-5", "2026-12-10T03:03:00Z"),
            (unknown, "", ""),
            ("invalid", "ARCHIVE", "2026-12-10T03:04:00Z"),
        )):
            folder = root / "group" / f"sample-{number}"
            folder.mkdir(parents=True)
            (folder / "feedback.json").write_text(json.dumps({
                "feedbackId": folder.name, "machineName": machine, "updateDeviceId": device,
                "serverReceivedAt": received, "appVersion": "9.9.9.9", "message": "private text",
            }), encoding="utf-8")
        auth = self.bearer(HISTORY_SCOPE + ",feedback:read")

        def devices(**filters):
            response = self.client.get(DEVICES_PATH, query_string={"includeFeedback": "true", **filters}, headers=auth)
            self.assertEqual(response.status_code, 200)
            self.assertNotIn("private text", response.get_data(as_text=True))
            return response.json

        first = devices(pageSize=2, includeUpdateSource="true")
        self.assertEqual(first["total"], 4)
        self.assertEqual([item["deviceId"] for item in first["items"]], [only, peer])
        row = first["items"][0]
        self.assertTrue(row["feedbackOnly"])
        self.assertEqual(row["machineName"], "LINE-5")
        self.assertEqual(row["lastFeedbackAt"], "2026-12-10T03:03:00.0000010Z")
        self.assertEqual(row["feedbackSummary"]["count"], 2)
        for field in ("lastReportedAppVersion", "latestUpdateSource", "lastDownloadAt", "lastRequestAt", "latestDownload"):
            self.assertIsNone(row[field])
        self.assertEqual((row["requestCount"], row["downloadCount"]), (0, 0))
        second = devices(page=2, pageSize=2)
        self.assertEqual([item["deviceId"] for item in second["items"]], [shared, unknown])
        self.assertEqual(second["items"][0]["machineName"], "CURRENT")
        self.assertEqual(second["items"][0]["lastReportedAppVersion"], "1.2.3")
        self.assertNotIn("feedbackOnly", second["items"][0])
        self.assertIsNone(second["items"][1]["machineName"])
        self.assertEqual(devices(machine=only.upper())["items"][0]["deviceId"], only)
        self.assertEqual(devices(machine="line-5", machineMatch="exact")["total"], 2)
        self.assertEqual(devices(machine="line", machineMatch="exact")["total"], 0)
        self.assertEqual(devices(machine="line")["total"], 2)
        self.assertEqual(devices(componentType="app")["total"], 1)
        self.assertEqual(devices(componentType="plugin")["total"], 0)
        self.assertEqual(self.query(DEVICES_PATH, includeFeedback="true")["total"], 1)
        self.assertEqual(self.client.get(DEVICES_PATH, headers=auth).json["total"], 1)
        self.assertEqual(self.query(REQUESTS_PATH, machine=only)["total"], 0)
        self.assertEqual(self.query(machine=only)["total"], 0)
        self.record_request(peer, "2026-12-10T02:00:00+00:00", component="plugin")
        plugin = devices(componentType="plugin")["items"][0]
        self.assertEqual(plugin["machineName"], "LINE-5")
        self.assertEqual(plugin["lastFeedbackAt"], "2026-12-10T03:03:00.0000000Z")
        self.assertNotIn("feedbackOnly", plugin)
        self.record_request(only, "2026-12-10T04:00:00+00:00", machine="NEW-NAME", client_version="2.0")
        merged = devices()
        self.assertEqual(merged["total"], 4)
        self.assertEqual(merged["items"][0]["machineName"], "NEW-NAME")
        self.assertEqual(merged["items"][0]["feedbackSummary"]["count"], 2)
        self.assertNotIn("feedbackOnly", merged["items"][0])

    def test_feedback_only_name_edit_and_legacy_groups_are_permission_scoped(self):
        device = "e" * 64
        for name, device_id in (("LINE-5", device), ("LINE-5", None), ("line-5", None), ("OLD", None), ("", None)):
            data = {"message": "example", "machineName": name}
            if device_id:
                data["updateDeviceId"] = device_id
            self.assertEqual(self.client.post("/api/feedback", data=data, content_type="multipart/form-data").status_code, 201)
        notes = self.storage / "Feedback" / "机器备注.md"
        notes.write_text("| 机器名 | 客户 | 远程软件 | 远程设备代码 | 备注 | 信息记录日期 | 设备显示名 |\n"
                         "| --- | --- | --- | --- | --- | --- | --- |\n", encoding="utf-8")
        auth = self.bearer(HISTORY_SCOPE + ",feedback:manage")
        path = f"/api/admin/update-devices/{device}/display-name"
        payload = {"machineName": "LINE-5", "previousDisplayName": None, "displayName": "五号工位"}
        self.assertEqual(self.client.put(path, json={**payload, "machineName": "OLD"}, headers=auth).status_code, 409)
        self.assertEqual(self.client.put(path, json=payload, headers=auth).status_code, 200)
        filters = {"includeFeedback": "true", "machine": "五号"}
        result = self.client.get(DEVICES_PATH, query_string=filters, headers=auth).json
        self.assertEqual(result["total"], 1)
        self.assertEqual(result["items"][0]["feedbackSummary"], {
            "count": 1, "legacyCount": 2, "machineDisplayName": "五号工位",
        })
        self.assertEqual(self.query(DEVICES_PATH, **filters)["total"], 0)
        legacy = {"includeFeedback": "true", "view": "legacy"}
        self.assertEqual(self.client.get(DEVICES_PATH, query_string=legacy, headers=self.history_headers).status_code, 403)
        self.assertEqual(self.client.get(DEVICES_PATH, query_string={"view": "legacy"}, headers=auth).status_code, 403)
        names = self.client.get(DEVICES_PATH, query_string={**legacy, "pageSize": 1}, headers=auth).json
        self.assertEqual((names["total"], len(names["items"])), (2, 1))
        group = self.client.get(DEVICES_PATH, query_string={**legacy, "machine": "五号"}, headers=auth).json
        self.assertEqual(group["total"], 1)
        self.assertEqual(group["items"][0]["count"], 2)
        self.assertNotIn("deviceId", group["items"][0])
        self.assertEqual(group["items"][0]["machineName"].casefold(), "line-5")
        pending = {**legacy, "groupBy": "machineIp"}
        self.assertEqual(self.client.get(DEVICES_PATH, query_string=pending, headers=self.history_headers).status_code, 403)
        remaining = self.client.get(DEVICES_PATH, query_string=pending, headers=auth).json
        self.assertEqual([item["machineName"] for item in remaining["items"]], ["OLD"])
        self.assertEqual(self.client.get(DEVICES_PATH, query_string={**pending, "machine": "五号"}, headers=auth).json["total"], 0)
        with patch.object(self.ctx.feedback_inventory, "snapshot", side_effect=PermissionError()):
            self.assertEqual(self.client.get(DEVICES_PATH, query_string=legacy, headers=auth).status_code, 503)
            self.assertEqual(self.client.get(DEVICES_PATH, query_string=pending, headers=auth).status_code, 503)

    def test_legacy_groups_track_current_device_rows_without_an_age_limit_or_rewriting_feedback(self):
        for day, name in enumerate(("LINE-10", "Other", "line-1", "LINE-1"), 1):
            folder = self.storage / "Feedback" / f"old-{day}"
            folder.mkdir(parents=True)
            (folder / "feedback.json").write_text(json.dumps({
                "feedbackId": folder.name, "machineName": name, "serverReceivedAt": f"2025-01-{day:02}T00:00:00Z",
            }), encoding="utf-8")
        auth = self.bearer(HISTORY_SCOPE + ",feedback:read")

        def devices(**filters):
            args = {"includeFeedback": "true", "groupBy": "machineIp", **filters}
            result = self.client.get(DEVICES_PATH, query_string=args, headers=auth)
            self.assertEqual(result.status_code, 200)
            return result.json

        self.assertEqual(devices(view="legacy")["total"], 3)
        self.record_request("a" * 64, "2026-12-10T04:00:00+00:00", machine="Line-1",
                            report_ip="192.0.2.1", client_version="1.2.3")
        first = devices(view="legacy", pageSize=1)
        self.assertEqual((first["total"], first["items"][0]["machineName"]), (2, "Other"))
        self.assertEqual(first["items"][0]["candidateCount"], 0)
        self.assertEqual(devices(view="legacy", page=2, pageSize=1)["items"][0]["machineName"], "LINE-10")
        self.assertEqual(devices()["items"][0]["feedbackSummary"], {"count": 0, "legacyCount": 2})
        history = self.client.get("/api/feedback", query_string={"legacy_machine": "Line-1"}, headers=auth).json
        self.assertEqual(history["total"], 2)
        self.assertTrue(all(not item.get("update_device_id") for item in history["items"]))

        # A second same-name row makes the assignment ambiguous even if it is on a different page.
        self.record_request("b" * 64, "2026-12-11T04:00:00+00:00", machine="LINE-1",
                            report_ip="192.0.2.2", client_version="1.2.3")
        ambiguous = devices(view="legacy", pageSize=1)
        self.assertEqual(ambiguous["total"], 3)
        self.assertEqual((ambiguous["items"][0]["count"], ambiguous["items"][0]["candidateCount"]), (2, 2))
        self.assertEqual(devices(pageSize=1)["items"][0]["legacyCandidateCount"], 2)
        self.assertEqual(devices(machine="a" * 64)["items"][0]["legacyCandidateCount"], 2)
        self.assertNotIn("legacyCandidateCount", self.query(DEVICES_PATH, machine="a" * 64)["items"][0])
        self.record_request("b" * 64, "2026-12-12T04:00:00+00:00", machine="RENAMED")
        self.assertEqual(devices(view="legacy")["total"], 2)
        self.assertNotIn("legacyCandidateCount", devices(machine="a" * 64)["items"][0])
        self.record_request("a" * 64, "2026-12-13T04:00:00+00:00", machine="ALSO-RENAMED")
        self.assertEqual(devices(view="legacy")["items"][0]["candidateCount"], 0)

    def test_unavailable_feedback_does_not_turn_into_a_zero_count_or_fail_the_device_list(self):
        self.assertEqual(self.submit(self.event()).status_code, 200)
        auth = self.bearer(HISTORY_SCOPE + ",feedback:read")
        query = {"includeFeedback": "true"}
        empty = self.client.get(DEVICES_PATH, query_string=query, headers=auth)
        self.assertEqual(empty.status_code, 200)
        self.assertEqual(empty.json["items"][0]["feedbackSummary"], {"count": 0, "legacyCount": 0})
        with patch.object(self.ctx, "storage_getter", return_value=self.root / "missing-storage"):
            unavailable_storage = self.client.get(DEVICES_PATH, query_string=query, headers=auth)
        with patch.object(self.ctx.feedback_inventory, "snapshot", side_effect=PermissionError("fixture I/O failure")):
            unavailable_inventory = self.client.get(DEVICES_PATH, query_string=query, headers=auth)
        for response in (unavailable_storage, unavailable_inventory):
            self.assertEqual(response.status_code, 200)
            self.assertEqual(response.json["total"], 1)
            self.assertNotIn("feedbackSummary", response.json["items"][0])

    def test_bad_fields_batches_and_overflow_are_rejected(self):
        for event in (
            self.event(eventId="not-uuid"), self.event(componentType="other"), self.event(componentId="OtherApp"),
            self.event(updatedAt="2026-12-10T12:00:01"), self.event(updatedAt="2026-12-10T12:00:01+08:91"),
            self.event(toVersion=""), self.event(fromVersion=1),
        ):
            with self.subTest(event=event):
                self.assertEqual(self.submit(event).status_code, 400)
        escaped_json = json.dumps({"machineName": "UNIT-PC", "events": [self.event(toVersion="\ud800")]})
        self.assertEqual(self.client.post(
            UPDATE_HISTORY_PATH, data=escaped_json, content_type="application/json",
            headers={"X-Update-Device-Key": DEVICE_KEY},
        ).status_code, 400)
        self.assertEqual(self.submit().status_code, 400)
        self.assertEqual(self.submit(*(self.event() for _ in range(51))).status_code, 400)
        valid = json.dumps({"machineName": "UNIT-PC", "events": [self.event()]}).encode("ascii")
        oversized = valid.ljust(MAX_UPDATE_HISTORY_BYTES + 64, b" ")
        for overrides in ({}, {"wsgi.input_terminated": True, "CONTENT_LENGTH": ""}):
            response = self.client.post(
                UPDATE_HISTORY_PATH, headers={"X-Update-Device-Key": DEVICE_KEY},
                data=oversized, content_type="application/json", environ_overrides=overrides,
            )
            self.assertEqual(response.status_code, 413)
        for query in (
            {"page": "huge"}, {"page": "999999999999999999999"}, {"pageSize": 101},
            {"componentType": "other"}, {"machine": "name\x00station"},
        ):
            for path in (ADMIN_PATH, REQUESTS_PATH, DEVICES_PATH):
                with self.subTest(path=path, query=query):
                    response = self.client.get(path, query_string=query, headers=self.history_headers)
                    self.assertEqual(response.status_code, 400)
        self.assertEqual(self.query()["total"], 0)

    @patch("db.repositories.update_history.time", return_value=120)
    def test_request_limits_are_scoped_and_expire(self, now):
        event = self.event()
        for _ in range(SUBMIT_DEVICE_LIMIT):
            self.assertEqual(self.submit(event).status_code, 200)
        limited = self.submit(event)
        self.assertEqual(limited.status_code, 429)
        self.assertEqual(limited.headers["Retry-After"], "60")
        self.assertEqual(self.submit(event, key=SECOND_DEVICE_KEY).status_code, 200)
        now.return_value += 60
        self.assertEqual(self.submit(event).status_code, 200)
        self.assertEqual(self.query()["total"], 2)

    def test_credential_is_absent_from_responses_storage_and_slow_request_logs(self):
        self.ctx.slow_request_threshold_ms = 0
        stream = StringIO()
        with redirect_stdout(stream):
            rejected = self.submit(self.event(), machine=DEVICE_KEY)
            self.assertEqual(rejected.status_code, 400)
            accepted = self.submit(self.event(unused=DEVICE_KEY))
            self.assertEqual(accepted.status_code, 200)
            self.assertNotIn(DEVICE_KEY, rejected.get_data(as_text=True))
            self.assertNotIn(DEVICE_KEY, accepted.get_data(as_text=True))
            self.assertNotIn(DEVICE_KEY, json.dumps(self.query()))
        self.assertIn("POST /api/app/update-history", stream.getvalue())
        self.assertNotIn(DEVICE_KEY, stream.getvalue())
        with closing(self.ctx.get_db()) as db:
            self.assertNotIn(DEVICE_KEY, "\n".join(db.iterdump()))

    def test_existing_v31_database_bootstraps_tables_without_inventing_receipts(self):
        cache = self.ctx.cache
        device_id = hashlib.sha256(DEVICE_KEY.encode()).hexdigest()
        self.assertEqual(self.submit_install(str(uuid4()), self.event()).status_code, 200)
        self.record_request(device_id, "2026-12-10T01:08:00+00:00", client_version="1.4.18.79", report_ip="198.51.100.1")
        with closing(self.ctx.get_db()) as db, db:
            self.assertEqual(read_schema_version(db), CURRENT_SCHEMA_VERSION)
            db.execute("DROP TABLE update_history")
            db.execute("DROP TABLE update_history_submit_rate_limits")
            db.execute("ALTER TABLE update_install_history DROP COLUMN received_at")
            for table in ("update_install_history", "update_request_log"):
                db.execute(f"ALTER TABLE {table} DROP COLUMN report_location")
                db.execute(f"ALTER TABLE {table} DROP COLUMN report_ip")
            db.execute("INSERT INTO download_log (plugin_id, version) VALUES ('legacy', '1.2.3')")
        cache.init_db()
        self.assertEqual(self.query()["total"], 0)
        self.assertEqual(self.submit(self.event()).status_code, 200)
        cache.init_db()
        self.assertEqual(self.query()["total"], 1)
        installed, observed = self.query(view="timeline", machine=device_id)["items"]
        self.assertEqual(installed["kind"], "installed")
        self.assertIsNone(installed["reportIp"])
        self.assertIsNone(installed["reportLocation"])
        self.assertEqual(observed["kind"], "observed")
        self.assertIsNone(observed["reportIp"])
        self.assertIsNone(observed["reportLocation"])
        old_install, old_check = self.query(view="versions", machine=device_id)["items"]
        self.assertEqual(old_install["recordedAt"], installed["completedAt"])
        self.assertEqual(old_install["timeSource"], "completed")
        self.assertIsNone(old_check["reportIp"])
        [device] = self.query(DEVICES_PATH, machine=device_id, includeUpdateSource="true")["items"]
        self.assertEqual(device["installedAppVersionAfterReport"], old_install["version"])
        with closing(self.ctx.get_db()) as db:
            self.assertEqual(read_schema_version(db), CURRENT_SCHEMA_VERSION)
            self.assertEqual(db.execute("SELECT plugin_id FROM download_log").fetchone()[0], "legacy")

        self.assertEqual(self.client.get("/api/health").json["status"], "ok")
        self.assertTrue(prepare_public_catalogs(cache, self.storage)["ready"])
        ready = self.client.get("/api/ready?scope=public")
        self.assertEqual(ready.status_code, 200)
        self.assertTrue(ready.json["ready"])

    @patch("db.repositories.update_history.lookup_update_ip_location", return_value="中国 · 北京市")
    @patch("db.repositories.update_requests.lookup_update_ip_location", return_value="中国 · 深圳市")
    def test_location_column_migration_preserves_recorded_ips_without_requerying(self, observation_lookup, receipt_lookup):
        device_id = hashlib.sha256(DEVICE_KEY.encode()).hexdigest()
        self.assertEqual(self.submit_install(str(uuid4()), self.event(), address="198.51.100.2").status_code, 200)
        self.record_request(device_id, "2026-12-10T01:08:00+00:00", client_version="1.4.18.79", report_ip="198.51.100.1")
        with closing(self.ctx.get_db()) as db, db:
            db.execute("ALTER TABLE update_install_history DROP COLUMN report_location")
            db.execute("ALTER TABLE update_request_log DROP COLUMN report_location")
        observation_lookup.reset_mock()
        receipt_lookup.reset_mock()

        self.ctx.cache.init_db()
        results = self.query(view="timeline", machine=device_id)["items"]
        self.assertEqual([(row["reportIp"], row["reportLocation"]) for row in results],
                         [("198.51.100.2", None), ("198.51.100.1", None)])
        observation_lookup.assert_not_called()
        receipt_lookup.assert_not_called()
