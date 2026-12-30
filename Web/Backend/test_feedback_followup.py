"""Field follow-up through the real admin blueprint with disposable data only."""

import json
import tempfile
import unittest
from contextlib import ExitStack, closing
from datetime import datetime, timezone
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch
from uuid import uuid4

from flask import Flask

from db_cache import CacheManager
from routes import admin_api
from routes.request_context import current_request_context
from services.api_key_service import create_api_key
from services.auth_policy import AuthPolicy
from services.csrf_protection import register_csrf_protection
from services.feedback_admin import FeedbackInventoryIndex, get_feedback_detail, query_feedback
from services.permission_service import replace_role_permissions


DEVICE = "a" * 64
OTHER = "b" * 64
TARGET = "1.4.18.204"
OLD = "1.4.18.99"
LATER = "1.4.18.1000"
PATH = "/api/admin/feedback/demo/followup"
LIST = "/api/admin/feedback-followups"


def instant(minute):
    return f"2026-02-10T06:{minute:02}:00.0000000Z"


class FeedbackFollowupTests(unittest.TestCase):
    def setUp(self):
        stack = ExitStack()
        self.addCleanup(stack.close)
        clock = stack.enter_context(patch("routes.feedback_followup.datetime"))
        clock.now.return_value = datetime(2026, 2, 16, tzinfo=timezone.utc)
        self.root = Path(stack.enter_context(tempfile.TemporaryDirectory()))
        self.config = {"access_analytics_retention_days": 1}
        self.index = FeedbackInventoryIndex()
        self.directory = self.feedback("demo")
        self.cache = CacheManager(self.root / "test.db")
        self.cache.init_db()
        stack.enter_context(patch.object(admin_api, "_ctx", admin_api._ctx))
        app = Flask(__name__)
        app.config.update(TESTING=True, SECRET_KEY="isolated-followup-test")
        register_csrf_protection(app)
        admin_api.register_admin_api_routes(app, SimpleNamespace(
            cache=self.cache, auth_policy=AuthPolicy(self.cache, lambda: ("unused", "unused")),
            request_context_factory=current_request_context, storage_getter=lambda: self.root,
            feedback_inventory=self.index, config_getter=lambda: self.config,
        ))
        self.client = app.test_client()
        self.manager = self.key("feedback:manage,updates:history:read")
        self.data = {"target": TARGET, "tested_version": TARGET, "device_id": DEVICE, "result": "passed",
                     "note": "private retest result", "handling_revision": 1, "revision": 0}

    def key(self, scopes):
        token = create_api_key(self.cache, name="test", scopes=scopes)["key"]
        return {"Authorization": "Bearer " + token}

    def feedback(self, identifier, *, device=DEVICE, version=TARGET, created="2026-02-10T14:10:00+08:00"):
        directory = self.root / "Feedback" / "LAB-PC" / identifier
        directory.mkdir(parents=True)
        (directory / "feedback.json").write_text(json.dumps({
            "feedbackId": identifier, "updateDeviceId": device, "machineName": "LAB-PC",
            "serverReceivedAt": created, "ownerUserId": 5, "appVersion": OLD, "message": identifier,
        }), encoding="utf-8")
        (directory / ".admin.json").write_text(json.dumps({
            "status": "resolved", "handling": {"fixed_version": version, "revision": 1, "history": [],
                                                "verification": "尚未验证", "conclusion": "fixed"},
        }), encoding="utf-8")
        return directory

    def check(self, version, minute, *, device=DEVICE, status=200, component="app", kind="check"):
        with closing(self.cache.get_db()) as db, db:
            db.execute(
                """INSERT INTO update_request_log
                   (device_id, machine_name, report_ip, day, requested_at, component_type, request_kind,
                    client_version, target_version, status)
                   VALUES (?, 'LAB-PC', '192.0.2.1', '2026-02-10', ?, ?, ?, ?, ?, ?)""",
                (device, f"2026-02-10T06:{minute:02}:00+00:00", component, kind, version, TARGET, status),
            )

    def download(self, timestamp=instant(11)):
        with closing(self.cache.get_db()) as db, db:
            db.execute(
                """INSERT INTO update_history
                   (device_id, event_id, machine_name, component_type, component_id, to_version, updated_at)
                   VALUES (?, ?, 'LAB-PC', 'app', 'ColorVision', ?, ?)""", (DEVICE, str(uuid4()), TARGET, timestamp),
            )

    def install(self, version, completed, received, plugin=False):
        parts = [{"componentType": "plugin", "toVersion": TARGET}]
        if not plugin:
            parts.append({"componentType": "app", "toVersion": version})
        with closing(self.cache.get_db()) as db, db:
            db.execute(
                """INSERT INTO update_install_history
                   (device_id, operation_id, machine_name, completed_at, received_at, components_json)
                   VALUES (?, ?, 'LAB-PC', ?, ?, ?)""",
                (DEVICE, str(uuid4()), instant(completed), instant(received) if received else None, json.dumps(parts)),
            )

    def read(self, path=PATH, **params):
        response = self.client.get(path, headers=self.manager, query_string=params)
        self.assertEqual(response.status_code, 200, response.json)
        self.assertEqual(response.headers["Cache-Control"], "no-store")
        return response.json

    def save(self, **changes):
        return self.client.put(PATH, json={**self.data, **changes}, headers=self.manager)

    def test_only_the_original_device_and_real_app_reports_can_confirm_running(self):
        self.check(TARGET, 9)
        self.check(OLD, 10)
        self.check(TARGET, 11, device=OTHER)
        self.check(TARGET, 12, status=500)
        self.check(TARGET, 13, kind="package")
        self.check(TARGET, 14, component="plugin")
        self.install(TARGET, 15, 16, plugin=True)
        self.download()
        first = self.read()
        self.assertEqual(first["retest"], "none")
        self.assertEqual(first["observation"]["state"], "downloaded")
        self.assertEqual(first["observation"]["last_version"], OLD)
        self.assertEqual(first["observation"]["checked_at"], instant(10))
        self.assertNotIn("target_checked_at", first["observation"])
        self.install(TARGET, 17, 18)
        after = self.read()["observation"]
        self.assertEqual(after["state"], "installed")
        self.assertEqual(after["install"]["completed_at"], instant(17))
        self.assertEqual(after["install"]["received_at"], instant(18))
        self.check(TARGET, 19, status=304)
        self.assertEqual(self.read()["observation"]["state"], "running")
        self.check(OLD, 19)  # Server sequence breaks a tie at the same instant.
        for minute in range(20, 54):
            self.check(OLD, minute)
        rollback = self.read()["observation"]
        self.assertEqual(rollback["state"], "older_again")
        self.assertEqual(rollback["target_checked_at"], instant(19))
        self.check(LATER, 54)
        self.assertEqual(self.read()["observation"]["state"], "advanced")

    def test_skipped_release_and_client_clock_ahead_of_its_own_receipt(self):
        self.install(TARGET, 20, 9)
        item = self.read()["observation"]
        self.assertEqual(item["state"], "uncertain")
        self.assertEqual(item["skewed_install"]["received_at"], instant(9))
        self.assertNotIn("install", item)
        self.check(LATER, 21)
        self.assertEqual(self.read()["observation"]["state"], "higher")
        self.assertEqual(self.save(tested_version=LATER).status_code, 200)
        item = self.read(LIST, group="attention")["items"][0]
        self.assertEqual(item["retest"], "passed_other")
        self.assertEqual(self.read(LIST, group="passed")["total"], 0)
        self.assertEqual(self.save(revision=1, result="inconclusive", tested_version="").status_code, 200)
        self.assertEqual(self.read()["retest"], "inconclusive")

    def test_partial_windows_delayed_receipts_clock_skew_and_legacy_installs(self):
        self.config["access_analytics_enabled"] = False
        self.install(TARGET, 4, 18)
        self.download("9999-12-31T00:00:00.0000000Z")
        result = self.read()
        self.assertFalse(result["checks_enabled"])
        row = result["observation"]
        self.assertTrue(row["partial_window"])
        self.assertTrue(row["clock_skew"])
        self.assertEqual(row["state"], "uncertain")
        self.assertNotIn("install", row)
        self.assertNotIn("downloaded_at", row)
        self.assertEqual(row["delayed_install"]["completed_at"], instant(4))
        self.install(TARGET, 20, None)
        observed = self.read()["observation"]
        self.assertEqual(observed["state"], "installed")
        self.assertIsNone(observed["install"]["received_at"])
        self.check(TARGET, 21)
        self.install(OLD, 5, 22)  # delayed arrival cannot overwrite later runtime observations
        self.assertEqual(self.read()["observation"]["state"], "running")
        self.install(OLD, 23, 24)
        self.assertEqual(self.read()["observation"]["state"], "other_install")

    def test_old_app_check_before_receipt_flush_or_with_legacy_receipt_needs_timing_review(self):
        self.install(TARGET, 17, 20)
        self.check(OLD, 15)
        self.assertEqual("installed", self.read()["observation"]["state"])

        # A successful check can trigger delivery of the pending installation receipt.
        self.check(OLD, 19)
        observed = self.read()["observation"]
        self.assertEqual("uncertain", observed["state"])
        self.assertEqual(OLD, observed["last_version"])
        self.assertEqual(instant(19), observed["checked_at"])
        self.assertEqual(instant(17), observed["install"]["completed_at"])
        self.assertEqual(instant(20), observed["install"]["received_at"])
        self.assertNotIn("target_checked_at", observed)
        self.assertEqual(1, self.read(LIST, group="attention", state="uncertain")["total"])
        self.assertEqual(0, self.read(LIST, group="waiting")["total"])
        self.check(OLD, 21)
        self.assertEqual("changed", self.read()["observation"]["state"])

        self.install(TARGET, 22, None)
        self.assertEqual("installed", self.read()["observation"]["state"])
        self.check(OLD, 23)
        self.assertEqual("uncertain", self.read()["observation"]["state"])
        self.check(TARGET, 24)
        self.assertEqual("running", self.read()["observation"]["state"])

    def test_unidentified_or_undated_records_and_non_version_text_do_not_match(self):
        self.feedback("legacy", device=None)
        self.feedback("invalid-date", created="bad")
        self.feedback("plugin", version=f"Plugin {TARGET}")
        self.feedback("range", version=f"{OLD} ~ {TARGET}")
        self.check(TARGET, 11)
        for identifier, state in (("legacy", "no_device"), ("invalid-date", "unknown_time"),
                                  ("plugin", "no_target"), ("range", "no_target")):
            item = self.read(PATH.replace("demo", identifier))
            self.assertEqual(item["observation"], {"state": state})
        preview = self.read(PATH.replace("demo", "range"), target=TARGET)
        self.assertEqual(preview["observation"]["state"], "running")
        self.assertEqual(preview["fixed_version"], f"{OLD} ~ {TARGET}")
        self.assertEqual(self.read(LIST)["total"], 3)
        for path, query in ((LIST, "limit=101"), (LIST, "group=obsolete"), (LIST, "state=passed"), (LIST, "target=1.4.18"),
                            (PATH, "target="), (PATH, "device_id=" + OTHER), (PATH, f"target={TARGET}&target={LATER}")):
            self.assertEqual(self.client.get(f"{path}?{query}", headers=self.manager).status_code, 400)

    def test_release_list_groups_before_paging_and_uses_individual_receipt_times(self):
        self.feedback("late", created=instant(17))
        self.feedback("earlier", created=instant(8))
        self.feedback("other", device=OTHER)
        self.feedback("legacy", device=None)
        self.feedback("new-release", version=LATER)
        self.check(TARGET, 11)
        self.check(LATER, 12, device=OTHER)
        newest = self.read(LIST)
        self.assertEqual(newest["target"], LATER)
        self.assertEqual(newest["total"], 1)
        page = self.read(LIST, target=TARGET, group="ready", offset=1, limit=1)
        self.assertEqual(page["device_count"], 2)
        self.assertEqual(page["unidentified_count"], 1)
        self.assertEqual(page["counts"], {"all": 5, "ready": 2, "attention": 2, "waiting": 1, "passed": 0})
        self.assertEqual(page["total"], 2)
        self.assertEqual([x["feedback_id"] for x in page["items"]], ["earlier"])
        self.assertEqual(self.read(LIST, target=TARGET, group="waiting")["items"][0]["feedback_id"], "late")
        self.assertEqual(self.save().status_code, 200)
        running = self.read(LIST, target=TARGET, state="running", group="ready")
        self.assertEqual(running["feedback_count"], 5)
        self.assertEqual(running["state_counts"], {"running": 2, "unknown": 1, "higher": 1, "no_device": 1})
        self.assertEqual(running["counts"], {"all": 2, "ready": 1, "attention": 0, "waiting": 0, "passed": 1})
        self.assertEqual([item["feedback_id"] for item in running["items"]], ["earlier"])
        passed = self.read(LIST, target=TARGET, group="passed")
        self.assertEqual(passed["total"], 1)
        self.assertNotIn("private retest result", json.dumps(passed))
        self.assertEqual(self.save(revision=1, result="failed").status_code, 200)
        self.assertEqual(self.read(LIST, target=TARGET)["counts"]["attention"], 3)

    def test_summary_matches_release_filters_without_feedback_or_identity_data(self):
        self.feedback("second")
        self.feedback("other", device=OTHER)
        self.feedback("previous", version=OLD)
        self.check(TARGET, 11)
        self.check(TARGET, 12, device=OTHER)
        self.check(OLD, 14, device=OTHER)
        self.assertEqual(self.read(LIST, summary=1), {"target": TARGET, "ready": 2, "older_again": 1})
        self.assertEqual(self.save().status_code, 200)
        result = self.read(LIST, summary=1, target=TARGET)
        self.assertEqual(result, {"target": TARGET, "ready": 1, "older_again": 1})
        self.assertEqual(result["ready"], self.read(LIST, group="ready")["total"])
        self.assertEqual(result["older_again"], self.read(LIST, state="older_again")["total"])
        self.assertEqual(self.read(LIST, summary=1, target=LATER), {"target": LATER, "ready": 0, "older_again": 0})
        for query in ("summary=bad", "summary=1&group=ready", "summary=1&limit=5", "summary=1&summary=1"):
            self.assertEqual(self.client.get(LIST + "?" + query, headers=self.manager).status_code, 400)

    def test_retest_is_explicit_scoped_and_independent_of_status_and_old_verification_text(self):
        original = (self.directory / "feedback.json").read_bytes()
        self.assertEqual(self.save(actor_id="forged").status_code, 400)
        self.assertEqual(self.save(result="automatic").status_code, 400)
        self.assertEqual(self.save(tested_version="").status_code, 400)
        self.assertEqual(self.save(note="x" * 501).status_code, 400)
        self.assertEqual(self.save(note="\ud800").status_code, 400)
        self.assertEqual(self.save(device_id=OTHER).status_code, 409)
        self.assertEqual(self.save(handling_revision=0).status_code, 409)
        saved = self.save()
        self.assertEqual(saved.status_code, 200)
        self.assertEqual(saved.json["entry"]["revision"], 1)
        self.assertEqual(self.save().status_code, 409)
        self.assertEqual(self.read()["retest"], "passed")
        self.assertEqual(self.read(target=LATER)["retest"], "none")
        changed = self.client.put(PATH.replace("followup", "status"), headers=self.manager, json={"status": "in_progress"})
        self.assertEqual(changed.status_code, 200)
        handling = self.client.put(PATH.replace("followup", "handling"), headers=self.manager, json={
            "revision": 1, "fixed_version": LATER, "verification": "passed", "conclusion": "review",
        })
        self.assertEqual(handling.status_code, 200)
        self.assertEqual(self.read()["retest"], "none")
        self.assertEqual(self.read()["history"][0], saved.json["entry"])
        state = json.loads((self.directory / ".admin.json").read_text(encoding="utf-8"))
        self.assertEqual(state["status"], "in_progress")
        self.assertEqual(state["handling"]["verification"], "passed")
        self.assertEqual((self.directory / "feedback.json").read_bytes(), original)
        self.assertNotIn("private retest result", json.dumps(query_feedback(self.root, owner_user_id=5)))
        self.assertNotIn("private retest result", json.dumps(get_feedback_detail(self.root, "demo", owner_user_id=5)))
        with closing(self.cache.get_read_db()) as db:
            self.assertEqual([row[0] for row in db.execute("SELECT detail FROM audit_log WHERE action='feedback_retest'")],
                             ["retest revision: 1"])

    def test_retest_history_is_bounded_and_a_different_device_cannot_inherit_a_pass(self):
        for revision in range(21):
            response = self.save(revision=revision)
            self.assertEqual(response.status_code, 200, response.json)
        latest = self.read()
        self.assertEqual(latest["revision"], 21)
        self.assertEqual([r["revision"] for r in latest["history"]], list(range(21, 1, -1)))
        meta = self.directory / "feedback.json"
        value = json.loads(meta.read_bytes())
        meta.write_text(json.dumps({**value, "updateDeviceId": OTHER}), encoding="utf-8")
        self.assertEqual(self.save(revision=21).status_code, 409)
        self.assertEqual(self.read()["retest"], "none")

    def test_ambiguous_and_damaged_records_are_never_overwritten(self):
        path = self.directory / ".admin.json"
        before = path.read_bytes()
        with patch("services.feedback_admin.os.replace", side_effect=OSError):
            self.assertEqual(self.save().status_code, 503)
        self.assertEqual(path.read_bytes(), before)
        data = json.loads(before)
        data["retests"] = [{"revision": 7}]
        path.write_text(json.dumps(data), encoding="utf-8")
        self.assertEqual(self.save().status_code, 503)
        self.assertEqual(self.read(LIST)["items"][0]["retest"], "invalid")
        self.assertEqual(json.loads(path.read_bytes()), data)
        duplicate = self.feedback("copy")
        (duplicate / "feedback.json").write_bytes((self.directory / "feedback.json").read_bytes())
        self.index.invalidate()
        self.assertEqual(self.read(LIST)["total"], 0)
        self.assertEqual(self.read(LIST, summary=1), {"target": None, "ready": 0, "older_again": 0})
        self.assertEqual(self.save().status_code, 404)

    def test_both_permissions_are_required_even_when_managing_feedback_or_owning_it(self):
        for path in (LIST, LIST + "?summary=1", PATH):
            self.assertEqual(self.client.get(path).status_code, 401)
        for scope in ("feedback:read", "feedback:manage", "updates:history:read"):
            headers = self.key(scope)
            for path in (LIST, LIST + "?summary=1", PATH):
                self.assertEqual(self.client.get(path, headers=headers).status_code, 403, scope)
            self.assertEqual(self.client.put(PATH, headers=headers, json=self.data).status_code, 403)
        reader = self.key("feedback:read,updates:history:read")
        self.assertEqual(self.client.get(PATH, headers=reader).status_code, 200)
        self.assertEqual(self.client.get(LIST + "?summary=1", headers=reader).status_code, 200)
        self.assertEqual(self.client.put(PATH, headers=reader, json=self.data).status_code, 403)
        _, error = replace_role_permissions(self.cache, "user", ["feedback:read", "updates:history:read"])
        self.assertIsNone(error)
        with self.client.session_transaction() as session:
            session.update(username="owner", user_id=5, role="user", user_authenticated=True)
        self.assertEqual(self.client.get(PATH).status_code, 403)
        self.assertEqual(self.client.get(LIST + "?summary=1").status_code, 403)
        with self.client.session_transaction() as session:
            session.update(authenticated=True, role="admin", _csrf_token="test-csrf")
        browser = {"Origin": "http://localhost"}
        self.assertEqual(self.client.put(PATH, headers=browser, json=self.data).status_code, 403)
        browser["X-CSRF-Token"] = "test-csrf"
        self.assertEqual(self.client.put(PATH, headers=browser, json=self.data).status_code, 200)
