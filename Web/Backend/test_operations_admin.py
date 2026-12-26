from __future__ import annotations

import base64
import copy
import json
import tempfile
import unittest
from datetime import datetime, timedelta, timezone
from pathlib import Path

import app as marketplace_app
from db.repositories.operations_admin import SqliteOperationsAdminQuery


class OperationsAdminTests(unittest.TestCase):
    def setUp(self):
        self.temp_dir = tempfile.TemporaryDirectory()
        self.root = Path(self.temp_dir.name)
        self.storage = self.root / "storage"
        self.storage.mkdir()
        self.original_storage = marketplace_app.STORAGE
        self.original_db_path = marketplace_app.DB_PATH
        self.original_config = copy.deepcopy(marketplace_app.CONFIG)
        self.original_secret = marketplace_app.app.secret_key
        marketplace_app.STORAGE = self.storage
        marketplace_app.DB_PATH = self.root / "marketplace.db"
        marketplace_app.CONFIG = copy.deepcopy(marketplace_app.CONFIG)
        marketplace_app.CONFIG["access_analytics_enabled"] = False
        marketplace_app.CONFIG["storage_path"] = str(self.storage)
        marketplace_app.CONFIG["upload_auth"] = {
            "username": "admin",
            "password": "secret",
        }
        marketplace_app.CONFIG["secret_key"] = "operations-admin-test"
        marketplace_app.app.secret_key = "operations-admin-test"
        marketplace_app.app.config["TESTING"] = True
        marketplace_app.init_db()
        self.client = marketplace_app.app.test_client()
        self._seed_operations()

    def tearDown(self):
        marketplace_app.STORAGE = self.original_storage
        marketplace_app.DB_PATH = self.original_db_path
        marketplace_app.CONFIG = self.original_config
        marketplace_app.app.secret_key = self.original_secret
        self.temp_dir.cleanup()

    @staticmethod
    def _auth():
        token = base64.b64encode(b"admin:secret").decode()
        return {"Authorization": f"Basic {token}"}

    def _seed_operations(self):
        now = datetime.now(timezone.utc)
        recent = now.isoformat()
        stale = (now - timedelta(minutes=5)).isoformat()
        snapshot = json.dumps({
            "application": "ColorVision",
            "version": "1.4.12.40",
            "isRunning": True,
            "uptimeSeconds": 3600,
            "capturedAt": recent,
            "process": {"memoryMb": 512.5, "processId": 9988},
            "mainWindow": {"exists": True, "state": "Normal", "isVisible": True},
            "secureOperations": {
                "isRunning": True,
                "pairedDeviceCount": 2,
                "relayConfigured": True,
                "relayRunning": True,
            },
            "endpoint": "https://private.example/relay",
            "userName": "private-user",
        })
        db = marketplace_app._cache.get_db()
        try:
            db.executemany(
                """INSERT INTO operations_hosts
                   (host_id, display_name, app_version, status, capabilities,
                    snapshot, last_seen_at, created_at, updated_at)
                   VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)""",
                [
                    ("host-online", "Inspection 1", "1.4.12.40", "online",
                     json.dumps(["ops.status.read", "ops.diagnostics.bundle.create"]),
                     snapshot, recent, stale, recent),
                    ("host-stale", "Inspection 2", "1.4.12.39", "online",
                     "not-json", "not-json", stale, stale, stale),
                ],
            )
            db.execute(
                "INSERT INTO operations_relay_host_identities VALUES (?, ?, ?, ?, ?)",
                ("host-online", "private-certificate-der", "private-certificate-fingerprint", stale, recent),
            )
            db.executemany(
                """INSERT INTO operations_relay_devices
                   (host_id, device_id, display_name, public_key_spki, scopes,
                    approved_at, revoked_at, updated_at)
                   VALUES (?, ?, ?, ?, ?, ?, ?, ?)""",
                [
                    ("host-online", "device-active", "Support Tablet",
                     "private-active-public-key",
                     json.dumps(["ops.status.read", "ops.jobs.create"]),
                     stale, None, recent),
                    ("host-stale", "device-revoked", "Retired Phone",
                     "private-revoked-public-key",
                     json.dumps(["ops.status.read"]),
                     stale, recent, recent),
                ],
            )
            db.executemany(
                """INSERT INTO operations_tasks
                   (task_id, host_id, capability_id, payload, status,
                    idempotency_key, created_by, created_at, expires_at, delivered_at)
                   VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?)""",
                [
                    ("task-pending", "host-online", "ops.diagnostics.request",
                     json.dumps({"reason": "private support reason"}), "queued",
                     "pending-1", "1", recent, (now + timedelta(minutes=10)).isoformat(), None),
                    ("task-failed", "host-online", "ops.deployment.verify",
                     json.dumps({"releasePath": "D:/private/release"}), "failed",
                     "failed-1", "1", stale, recent, stale),
                ],
            )
            db.execute(
                """INSERT INTO operations_tasks
                   (task_id, host_id, capability_id, payload, status,
                    idempotency_key, created_by, created_at, expires_at, delivered_at,
                    source_type, device_id, request_body, request_timestamp,
                    request_nonce, request_signature)
                   VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)""",
                ("task-device", "host-online", "ops.diagnostics.request", "{}", "completed",
                 "device-1", "device-active", stale, recent, stale,
                 "device", "device-active", "private-signed-request-body", recent,
                 "private-request-nonce", "private-request-signature"),
            )
            db.execute(
                """INSERT INTO operations_task_receipts
                   (receipt_id, task_id, host_id, status, evidence, created_at)
                   VALUES (?, ?, ?, ?, ?, ?)""",
                ("receipt-1", "task-failed", "host-online", "failed",
                 json.dumps({"error": "private machine path"}), recent),
            )
            db.executemany(
                "INSERT INTO operations_support_events VALUES (?, ?, ?, ?, ?, ?)",
                [
                    ("event-1", "host-online", "session-active", "session.requested", "{}", stale),
                    ("event-2", "host-online", "session-active", "session.active", "{}", recent),
                    ("event-3", "host-online", "session-active", "message",
                     json.dumps({"text": "private support message"}), recent),
                    ("event-4", "host-stale", "session-closed", "session.requested", "{}", stale),
                    ("event-5", "host-stale", "session-closed", "session.closed", "{}", recent),
                ],
            )
            db.commit()
        finally:
            db.close()

    def test_overview_is_admin_only_bounded_and_sanitized(self):
        self.assertEqual(
            self.client.get("/api/admin/operations/overview").status_code,
            401,
        )
        response = self.client.get(
            "/api/admin/operations/overview?hostLimit=20&activityLimit=20",
            headers=self._auth(),
        )
        self.assertEqual(response.status_code, 200)
        result = response.get_json()
        self.assertEqual(result["summary"], {
            "activeSupportSessions": 1,
            "activeRelayDevices": 1,
            "deviceTasks": 1,
            "failedTasks": 1,
            "onlineHosts": 1,
            "pendingTasks": 1,
            "revokedRelayDevices": 1,
            "signedRelayHosts": 1,
            "staleHosts": 1,
            "totalHosts": 2,
            "totalRelayDevices": 2,
            "totalTasks": 3,
        })
        self.assertTrue(result["hosts"][0]["online"])
        self.assertTrue(result["hosts"][0]["signedRelayReady"])
        self.assertFalse(result["hosts"][1]["online"])
        self.assertFalse(result["hosts"][1]["signedRelayReady"])
        self.assertEqual(result["hosts"][0]["snapshot"]["process"], {"memoryMb": 512.5})
        self.assertEqual(len(result["relayDevices"]), 2)
        self.assertTrue(result["relayDevices"][0]["active"])
        self.assertEqual(result["relayDevices"][0]["scopes"], ["ops.status.read", "ops.jobs.create"])
        failed_task = next(
            item for item in result["recentTasks"] if item["taskId"] == "task-failed"
        )
        self.assertEqual(failed_task["receiptCount"], 1)
        device_task = next(
            item for item in result["recentTasks"] if item["taskId"] == "task-device"
        )
        self.assertEqual(device_task["sourceType"], "device")
        self.assertEqual(device_task["deviceName"], "Support Tablet")
        self.assertEqual(result["supportSessions"][0]["messageCount"], 1)

        serialized = json.dumps(result, ensure_ascii=False)
        for sensitive in (
            "private.example",
            "private-user",
            "private support reason",
            "private machine path",
            "private support message",
            "processId",
            "releasePath",
            "private-certificate-der",
            "private-certificate-fingerprint",
            "private-active-public-key",
            "private-revoked-public-key",
            "private-signed-request-body",
            "private-request-nonce",
            "private-request-signature",
        ):
            self.assertNotIn(sensitive, serialized)

    def test_overview_rejects_unbounded_limits(self):
        too_many = self.client.get(
            "/api/admin/operations/overview?hostLimit=201",
            headers=self._auth(),
        )
        invalid = self.client.get(
            "/api/admin/operations/overview?activityLimit=nope",
            headers=self._auth(),
        )
        self.assertEqual(too_many.status_code, 400)
        self.assertEqual(invalid.status_code, 400)

    def test_support_summary_covers_sessions_outside_visible_rows(self):
        latest = (datetime.now(timezone.utc) + timedelta(minutes=1)).isoformat()
        db = marketplace_app._cache.get_db()
        try:
            db.execute("INSERT INTO operations_support_events VALUES (?, ?, ?, ?, ?, ?)",
                       ("newest", "host-stale", "session-closed", "message", "{}", latest))
            db.commit()
        finally:
            db.close()

        result = self.client.get("/api/admin/operations/overview?activityLimit=1", headers=self._auth()).get_json()
        self.assertEqual(result["summary"]["activeSupportSessions"], 1)
        (session,) = result["supportSessions"]
        self.assertEqual(session["sessionId"], "session-closed")
        self.assertEqual(session["state"], "session.closed")
        self.assertEqual(session["messageCount"], 1)

    def test_latest_receipt_is_chosen_by_row_when_timestamps_match(self):
        received_at = datetime.now(timezone.utc).isoformat()
        db = marketplace_app._cache.get_db()
        try:
            db.executemany(
                """INSERT INTO operations_task_receipts
                   (receipt_id, task_id, host_id, status, created_at) VALUES (?, ?, ?, ?, ?)""",
                [
                    ("receipt-first", "task-pending", "host-online", "accepted", received_at),
                    ("receipt-second", "task-pending", "host-online", "completed", received_at),
                ],
            )
            db.commit()
        finally:
            db.close()

        result = self.client.get(
            "/api/admin/operations/overview?hostId=host-online&activityLimit=1",
            headers=self._auth(),
        ).get_json()
        (task,) = result["recentTasks"]
        self.assertEqual(task["taskId"], "task-pending")
        self.assertEqual(task["receiptCount"], 2)
        self.assertEqual(task["lastReceiptStatus"], "completed")
        self.assertEqual(task["lastReceiptAt"], received_at)

    def test_host_summary_keeps_overview_permissions_filters_and_counts(self):
        path = "/api/admin/operations/overview?view=hosts-summary"
        self.assertEqual(self.client.get(path).status_code, 401)
        response = self.client.get(path, headers=self._auth())
        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.get_json(), {"totalHosts": 2, "onlineHosts": 1})

        filtered = self.client.get(f"{path}&hostId=host-stale", headers=self._auth())
        self.assertEqual(filtered.status_code, 200)
        self.assertEqual(filtered.get_json(), {"totalHosts": 1, "onlineHosts": 0})
        self.assertEqual(self.client.get(f"{path}&hostId=unknown", headers=self._auth()).status_code, 404)
        self.assertEqual(self.client.get(f"{path}&hostId=", headers=self._auth()).status_code, 400)

    def test_host_summary_queries_only_host_counts_at_the_same_online_cutoff(self):
        now = datetime(2026, 12, 11, 2, 0, tzinfo=timezone.utc)
        cutoff = now - timedelta(seconds=90)
        db = marketplace_app._cache.get_db()
        try:
            db.executemany("UPDATE operations_hosts SET last_seen_at=? WHERE host_id=?", [
                (cutoff.isoformat(), "host-online"),
                ((cutoff - timedelta(seconds=1)).isoformat(), "host-stale"),
            ])
            db.commit()
        finally:
            db.close()

        statements = []

        def traced_connection():
            connection = marketplace_app._cache.get_db()
            connection.set_trace_callback(statements.append)
            return connection

        query = SqliteOperationsAdminQuery(traced_connection)
        counts = query.get_host_counts(now=now)
        self.assertEqual(counts, {"totalHosts": 2, "onlineHosts": 1})
        self.assertEqual(len(statements), 1)
        self.assertIn("FROM operations_hosts", statements[0])
        full = query.get_overview(now=now, host_limit=1, activity_limit=1)
        self.assertEqual(counts, {key: full["summary"][key] for key in counts})

    def test_host_filter_scopes_counts_and_all_lists_before_limits(self):
        now = datetime.now(timezone.utc)
        db = marketplace_app._cache.get_db()
        try:
            db.execute("UPDATE operations_tasks SET host_id='host-stale' WHERE task_id='task-failed'")
            for task_id, expires in (("stale-expired", now - timedelta(minutes=2)), ("stale-pending", now + timedelta(minutes=5))):
                db.execute(
                    """INSERT INTO operations_tasks
                       (task_id, host_id, capability_id, payload, status, idempotency_key, created_by, created_at, expires_at)
                       VALUES (?, 'host-stale', 'ops.status.read', '{}', 'queued', ?, '1', ?, ?)""",
                    (task_id, task_id, (now - timedelta(minutes=4)).isoformat(), expires.isoformat()),
                )
            db.commit()
        finally:
            db.close()
        unfiltered = self.client.get("/api/admin/operations/overview?hostLimit=1&activityLimit=1", headers=self._auth()).get_json()
        self.assertEqual(unfiltered["hosts"][0]["hostId"], "host-online")
        self.assertEqual(unfiltered["summary"]["pendingTasks"], 2)
        response = self.client.get("/api/admin/operations/overview?hostId=host-stale&hostLimit=1&activityLimit=1", headers=self._auth())
        self.assertEqual(response.status_code, 200)
        result = response.get_json()
        self.assertEqual(result["hostId"], "host-stale")
        self.assertEqual(result["summary"], {
            "totalHosts": 1, "onlineHosts": 0, "staleHosts": 1,
            "totalTasks": 3, "pendingTasks": 1, "failedTasks": 1, "deviceTasks": 0,
            "activeSupportSessions": 0, "signedRelayHosts": 0,
            "totalRelayDevices": 1, "activeRelayDevices": 0, "revokedRelayDevices": 1,
        })
        for name in ("hosts", "relayDevices", "recentTasks", "supportSessions"):
            self.assertEqual(len(result[name]), 1, name)
            self.assertEqual(result[name][0]["hostId"], "host-stale", name)
        self.assertNotIn("private-", json.dumps(result))

    def test_host_filter_rejects_invalid_or_unknown_identifiers(self):
        for host_id in ("", "x" * 129, "bad\x00id"):
            self.assertEqual(self.client.get("/api/admin/operations/overview", query_string={"hostId": host_id}, headers=self._auth()).status_code, 400)
        self.assertEqual(self.client.get("/api/admin/operations/overview?hostId=unknown", headers=self._auth()).status_code, 404)


if __name__ == "__main__":
    unittest.main()
