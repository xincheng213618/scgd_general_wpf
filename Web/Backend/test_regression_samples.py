"""End-to-end admin requests against an isolated register and synthetic feedback."""
import json
import tempfile
import unittest
from contextlib import ExitStack, closing
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

from flask import Flask

from db.schema_version import CURRENT_SCHEMA_VERSION, read_schema_version
from db_cache import CacheManager
from routes import admin_api
from routes.request_context import current_request_context
from services.api_key_service import create_api_key
from services.auth_policy import AuthPolicy
from services.csrf_protection import register_csrf_protection
from services.permission_service import replace_role_permissions


class RegressionSamplesTests(unittest.TestCase):
    url = "/api/admin/regression-samples"
    sample = {"feedbackId": "demo", "sampleRef": "W51-42", "algorithm": "发光区",
              "expected": "只保留中间的矩形区域", "fixedVersion": "1.4.18.204"}

    def setUp(self):
        stack = ExitStack()
        self.addCleanup(stack.close)
        self.root = Path(stack.enter_context(tempfile.TemporaryDirectory()))
        self.feedback = self.root / "Feedback" / "TEST" / "demo" / "feedback.json"
        self.feedback.parent.mkdir(parents=True)
        self.feedback.write_text('{"feedbackId":"demo","ownerUserId":5}', encoding="utf-8")
        self.cache = CacheManager(self.root / "test.db")
        self.cache.init_db()
        stack.enter_context(patch.object(admin_api, "_ctx", admin_api._ctx))
        app = Flask(__name__)
        app.config.update(TESTING=True, SECRET_KEY="isolated-samples")
        register_csrf_protection(app)
        admin_api.register_admin_api_routes(app, SimpleNamespace(
            cache=self.cache, auth_policy=AuthPolicy(self.cache, lambda: ("unused", "unused")),
            request_context_factory=current_request_context, storage_getter=lambda: self.root,
        ))
        self.client = app.test_client()
        self.manager = self.key("feedback:manage")

    def key(self, scope):
        record = create_api_key(self.cache, name="testing", scopes=scope)
        return {"Authorization": "Bearer " + record["key"]}

    def add(self, **changes):
        response = self.client.post(self.url, headers=self.manager, json={**self.sample, **changes})
        self.assertEqual(response.status_code, 200, response.json)
        return self.url + "/" + response.json["id"]

    def search(self, **params):
        response = self.client.get(self.url, query_string=params, headers=self.manager)
        self.assertEqual(response.status_code, 200, response.get_data(as_text=True))
        self.assertEqual(response.headers["Cache-Control"], "no-store")
        return response.json

    def test_permission_matrix_and_immutable_link_to_feedback(self):
        self.assertEqual(self.client.get(self.url).status_code, 401)
        with self.client.session_transaction() as s:
            s.update(role="user", username="operator", user_id=5, user_authenticated=True)
        replace_role_permissions(self.cache, "user", ["feedback:read", "feedback:manage"])
        self.assertEqual(self.client.get(self.url).status_code, 403)
        self.assertEqual(self.client.post(self.url, json=self.sample).status_code, 403)
        with self.client.session_transaction() as s:
            s.update(authenticated=True, role="admin")
        self.assertEqual(self.client.post(self.url, json=self.sample, headers={"Origin": "http://localhost"}).status_code, 403)
        with self.client.session_transaction() as s:
            s.clear()
        reader = self.key("feedback:read")
        self.assertEqual(self.client.post(self.url, headers=reader, json=self.sample).status_code, 403)
        self.assertEqual(self.client.post(self.url, headers=self.manager,
                                          json={**self.sample, "feedbackId": "absent"}).status_code, 404)
        before = self.feedback.read_bytes()
        url = self.add()
        self.assertFalse(self.client.get(self.url, headers=reader).json["canManage"])
        self.assertEqual(self.client.get(url + "/history", headers=self.key("stats:read")).status_code, 403)
        self.assertEqual(self.client.put(url, headers=self.manager, json={**self.sample, "revision": 1}).status_code, 400)
        self.assertEqual(self.feedback.read_bytes(), before)
        self.assertEqual(list(self.feedback.parent.iterdir()), [self.feedback])

    def test_retest_target_and_changed_expectations_keep_old_run_evidence(self):
        url = self.add()
        result = {"testedVersion": "1.5", "outcome": "fail", "observed": "多识别一处", "revision": 1}
        save = lambda values: self.client.post(url + "/results", json=values, headers=self.manager)
        self.assertEqual(save(result).json["revision"], 2)
        self.assertEqual(save(result).status_code, 409)
        self.assertEqual(self.search(target="1.6", outcome="pending")["total"], 1)
        self.assertEqual(save({"revision": 2, "testedVersion": "1.6", "outcome": "pass"}).status_code, 200)
        self.assertEqual(self.search(target="1.5")["items"][0]["outcome"], "fail")
        self.assertEqual(self.search()["items"][0]["outcome"], "pass")
        new = {**self.sample, "expected": "忽略右侧漏光", "revision": 3}
        new.pop("feedbackId")
        self.assertEqual(self.client.put(url, headers=self.manager, json=new).json["revision"], 4)
        self.assertEqual(self.search(target="1.6")["items"][0]["outcome"], "pending")
        self.assertEqual(save({**result, "revision": 4, "outcome": "blocked"}).status_code, 200)
        history = self.client.get(url + "/history?limit=4", headers=self.manager).json
        self.assertEqual(history["total"], 5)
        self.assertEqual(history["items"][0]["definition"]["expected"], new["expected"])
        self.assertEqual(history["items"][2]["definition"]["expected"], self.sample["expected"])
        self.assertEqual(history["items"][3]["observed"], result["observed"])
        with closing(self.cache.get_read_db()) as db:
            details = list(db.execute("SELECT detail FROM audit_log WHERE target_type='regression_sample'"))
            self.assertEqual(len(details), 5)
            self.assertTrue(all(row[0].startswith("revision=") and "漏光" not in row[0] for row in details))

    def test_edit_cannot_reuse_archived_identity_or_change_either_history(self):
        first = self.add()
        second = self.add(sampleRef="W51-43")
        response = self.client.put(first, json={"archived": True, "revision": 1}, headers=self.manager)
        self.assertEqual(200, response.status_code)
        edited = {**self.sample, "revision": 1}
        edited.pop("feedbackId")
        response = self.client.put(second, json=edited, headers=self.manager)
        self.assertEqual(409, response.status_code)
        for url, ref, revision in ((first, "W51-42", 2), (second, "W51-43", 1)):
            history = self.client.get(url + "/history", headers=self.manager).json
            self.assertEqual((ref, revision), (history["sample"]["sampleRef"], history["total"]))

    def test_atomic_rollback_and_archive_roundtrip(self):
        url = self.add()
        self.assertEqual(self.client.post(self.url, headers=self.manager, json=self.sample).status_code, 409)
        with closing(self.cache.get_db()) as db:
            db.execute("""CREATE TRIGGER reject_run BEFORE INSERT ON regression_events
                      BEGIN SELECT RAISE(ABORT,'write unavailable'); END""")
        archive = lambda rev, state: self.client.put(url, json={"archived": state, "revision": rev}, headers=self.manager)
        self.assertEqual(archive(1, True).status_code, 503)
        self.assertEqual(self.search()["items"][0]["revision"], 1)
        with closing(self.cache.get_db()) as db:
            db.execute("DROP TRIGGER reject_run")
        self.assertEqual(archive(1, True).status_code, 200)
        self.assertEqual(self.search()["total"], 0)
        self.assertEqual(self.search(archived="true")["total"], 1)
        self.assertEqual(self.client.post(url + "/results", headers=self.manager,
                                          json={"testedVersion": "1", "revision": 2, "outcome": "pass"}).status_code, 409)
        self.assertEqual(archive(2, False).status_code, 200)
        self.assertEqual(self.search(archived="false")["items"][0]["revision"], 3)

    def test_count_before_paging_literal_filters_and_invalid_input(self):
        self.add(algorithm="Single", sampleRef="a%_")
        self.add(algorithm="Single", sampleRef="abc")
        self.add(algorithm="Other")
        page = self.search(algorithm="Single", feedbackId="demo", limit=1, offset=1)
        self.assertEqual((page["total"], page["counts"]["pending"], len(page["items"])), (2, 2, 1))
        self.assertEqual(self.search(query="%_")["total"], 1)
        for suffix in ("?target=a&target=b", "?limit=0", "?archived=unknown", "?outcome=foo", "?ignore=1"):
            self.assertEqual(self.client.get(self.url + suffix, headers=self.manager).status_code, 400)
        for payload in ({**self.sample, "expected": " "}, {**self.sample, "sampleRef": "bad\nid"},
                        {**self.sample, "actor": "fake"}, [], None):
            self.assertEqual(self.client.post(self.url, headers=self.manager, data=json.dumps(payload),
                                              content_type="application/json").status_code, 400)
        self.assertEqual(self.client.post(self.url, headers=self.manager,
                                          json={"large": "a" * 65536}).status_code, 413)

    def test_upgrade_from_v32_preserves_existing_records_and_registers_support_tables(self):
        with closing(self.cache.get_db()) as db, db:
            for name in ("regression_events", "regression_samples", "workstation_revisions", "workstations", "db_restore_drills"):
                db.execute(f"DROP TABLE {name}")
            db.execute("UPDATE schema_version SET value=32 WHERE key='version'")
            db.execute("INSERT INTO audit_log(action,created_at) VALUES ('preexisting','2026-01-01')")
        self.cache.init_db()
        self.cache.init_db()
        with closing(self.cache.get_read_db()) as db:
            self.assertEqual(read_schema_version(db), CURRENT_SCHEMA_VERSION)
            self.assertIsNotNone(db.execute("SELECT 1 FROM audit_log WHERE action='preexisting'").fetchone())
            for name in ("regression_events", "regression_samples", "workstation_revisions", "workstations", "db_restore_drills"):
                self.assertEqual(db.execute(f"SELECT COUNT(*) FROM {name}").fetchone()[0], 0)
