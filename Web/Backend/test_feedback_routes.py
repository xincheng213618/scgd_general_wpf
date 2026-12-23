from __future__ import annotations

import base64
import copy
import hashlib
import importlib
import io
import json
import os
import shutil
import tempfile
import unittest
from unittest import mock
from pathlib import Path

from flask import request

from app_setup import RuntimeOverrides, create_app_and_context
from config_loader import DEFAULT_CONFIG
from routes.public_api import register_public_api
from routes.public_pages import PublicPageContext, register_public_pages
from routes.admin_api import AdminApiContext, register_admin_api_routes
from services.api_key_service import create_api_key, revoke_api_key
from services.artifact_delivery import ArtifactDeliveryService
from services.auth_service import create_user
from services.csrf_protection import register_csrf_protection
from services import feedback_admin
from services.permission_service import replace_role_permissions
from services.session_service import revoke_all_user_sessions


class FeedbackRouteTests(unittest.TestCase):
    def setUp(self):
        # Blueprint registration swaps module contexts; restore them before other
        # route suites use the application's original database and auth policy.
        for name in ("admin_api", "public_api", "public_pages"):
            module = importlib.import_module(f"routes.{name}")
            context_patch = mock.patch.object(module, "_ctx", module._ctx)
            context_patch.start()
            self.addCleanup(context_patch.stop)
        self._temp = tempfile.TemporaryDirectory()
        self.root = Path(self._temp.name)
        self.storage = self.root / "storage"
        self.storage.mkdir()
        self.config = copy.deepcopy(DEFAULT_CONFIG)
        self.config.update({
            "storage_path": str(self.storage),
            "secret_key": "isolated-feedback-test-secret",
            "upload_auth": {"username": "config-admin", "password": "test-secret"},
        })
        app, self.ctx, _, helpers = create_app_and_context(RuntimeOverrides(
            config=lambda: self.config,
            storage=lambda: self.storage,
            db_path=lambda: self.root / "feedback-tests.db",
        ))
        app.config["TESTING"] = True
        self.ctx.artifact_delivery = ArtifactDeliveryService()
        register_public_pages(app, PublicPageContext(
            cache=helpers["cache"],
            storage=self.storage,
            config_getter=lambda: self.config,
            get_upload_auth=helpers["get_upload_auth"],
            check_web_session_auth=helpers["check_web_session_auth"],
            dist_dir=self.root / "dist",
        ))
        register_public_api(app, self.ctx)
        register_admin_api_routes(app, AdminApiContext(
            cache=helpers["cache"], jobs=helpers["cache"].jobs,
            storage_getter=lambda: self.storage, config_getter=lambda: self.config,
            config_path_getter=lambda: self.root / "config.json", get_db=helpers["get_db"],
            auth_policy=helpers["auth_policy"], request_context_factory=helpers["request_context_factory"],
            operations_admin=mock.Mock(), refresh_plugin_index=mock.Mock(),
            refresh_all_plugin_index=mock.Mock(), get_plugin_index_state=mock.Mock(),
            is_plugin_index_populated=mock.Mock(), get_plugin_catalog_from_index=mock.Mock(),
            human_size=str,
            feedback_inventory=self.ctx.feedback_inventory,
        ))
        register_csrf_protection(app)
        self.app = app
        self.cache = helpers["cache"]
        self.recorder = helpers["access_recorder"]

        self.alice, error = create_user(
            self.cache,
            "alice-user",
            "alice password phrase 123",
            role="user",
            account_origin="administrator_created",
        )
        self.assertIsNone(error)
        self.bob, error = create_user(
            self.cache,
            "bob-user",
            "bob password phrase 456",
            role="user",
            account_origin="administrator_created",
        )
        self.assertIsNone(error)
        self.developer, error = create_user(
            self.cache,
            "sdk-developer",
            "developer password 789",
            role="developer",
            account_origin="administrator_created",
        )
        self.assertIsNone(error)

    def tearDown(self):
        self.recorder.close()
        self._temp.cleanup()

    @staticmethod
    def _login(client, username: str, password: str):
        response = client.post("/api/auth/login", json={"username": username, "password": password})
        assert response.status_code == 200, response.get_data(as_text=True)
        return response.get_json()

    @staticmethod
    def _submit(client, *, machine: str, message: str, fields=None, headers=None):
        return client.post(
            "/api/feedback",
            data={
                "message": message,
                "userName": "untrusted-local-name",
                "machineName": machine,
                "machineInfo": f"{machine} / Windows",
                "files": (io.BytesIO(b"diagnostics"), "diagnostics.zip"),
                **(fields or {}),
            },
            content_type="multipart/form-data",
            headers=headers,
        )

    def test_feedback_upload_resume_offsets_hashes_and_idempotent_receipt(self):
        client = self.app.test_client()
        url = "/api/feedback/uploads"
        headers = {"X-Feedback-Upload": "a" * 64, "X-Update-Device-Id": "b" * 64}
        files = [{"name": "trace.zip", "size": len(data), "sha256": hashlib.sha256(data).hexdigest()}
                 for data in (b"abcdef", b"", b"xyz")]
        body = {"message": "trace", "machineName": "AR-TEST", "ownerUserId": "1234", "files": files}
        def put(offset, data):
            return client.put(url, data=data, headers={**headers, "Upload-Offset": str(offset)})

        self.assertEqual(client.post(url, json=body, headers=headers).json["offset"], 0)
        self.assertEqual(put(0, b"abc").json["offset"], 3)
        self.assertEqual(put(0, b"abc").status_code, 409)
        self.assertEqual(put(4, b"ef").status_code, 409)
        self.assertEqual(put(3, b"defx").status_code, 400)
        self.assertEqual(client.post(url + "/complete", headers=headers).status_code, 409)
        self.assertFalse((self.storage / "Feedback").exists())
        self.assertEqual(client.post(url, json={**body, "message": "other"}, headers=headers).status_code, 409)
        resumed = self.app.test_client().post(url, json=body, headers=headers)
        self.assertEqual(resumed.json["offset"], 3)
        self.assertEqual(put(3, b"def").json["offset"], 6)
        self.assertFalse(put(6, b"xyz").json["complete"])
        dev = self.app.test_client()
        self._login(dev, "sdk-developer", "developer password 789")
        self.assertEqual(dev.get("/api/feedback").json["total"], 0)
        result = client.post(url + "/complete", headers=headers)
        self.assertEqual(result.status_code, 201)
        self.assertTrue(result.json["complete"])
        self.assertEqual(dev.get("/api/feedback").json["total"], 1)
        self.assertEqual(client.post(url + "/complete", headers=headers).json, result.json)
        self.assertEqual(client.post(url, json=body, headers=headers).json, result.json)
        folder = self.storage / "Feedback" / "AR-TEST" / result.json["feedbackId"]
        self.assertEqual(len(list(folder.parent.iterdir())), 1)
        metadata = json.loads((folder / "feedback.json").read_text("utf-8"))
        self.assertEqual(metadata["updateDeviceId"], "b" * 64)
        self.assertIsNone(metadata["ownerUserId"])
        self.assertEqual([(folder / name).read_bytes() for name in metadata["files"]], [b"abcdef", b"", b"xyz"])
        self.assertIn(result.json["feedbackId"], (self.storage / "Feedback" / "index.html").read_text("utf-8"))

    def test_feedback_upload_rejects_invalid_or_unowned_sessions_and_corruption(self):
        url = "/api/feedback/uploads"
        key = {"X-Feedback-Upload": "d" * 64}
        headers = {**key, "Upload-Offset": "0"}
        client = self.app.test_client()
        self._login(client, "alice-user", "alice password phrase 123")
        item = {"name": "test.txt", "size": 3, "sha256": hashlib.sha256(b"abc").hexdigest()}
        body = {"files": [item]}
        self.assertEqual(client.post(url, json=body).status_code, 400)
        self.assertEqual(client.post(url, json=body, headers={**key, "X-Feedback-Require-Existing": "1"}).status_code, 410)
        for invalid in ({"size": -1}, {"sha256": "bad"}, {"name": ".admin.json"}, {"name": "Feedback.JSON."}):
            self.assertEqual(client.post(url, headers=key, json={"files": [{**item, **invalid}]}).status_code, 400)
        self.assertEqual(client.post(url, json={"files": [item] * 11}, headers=key).status_code, 400)
        self.assertEqual(client.post(url, headers={**key, "Origin": "https://other.example"}, json=body).status_code, 403)
        self.assertEqual(client.post(url, json=body, headers=key).status_code, 200)
        other = self.app.test_client()
        self.assertEqual(other.post(url, json=body, headers=key).status_code, 404)
        self.assertEqual(other.put(url, data=b"abc", headers=headers).status_code, 404)
        self.assertEqual(client.put(url, data=b"abc", headers=key).status_code, 400)
        self.assertEqual(client.put(url, data=b"x" * (4 * 1024 * 1024 + 1), headers=headers).status_code, 413)
        self.assertEqual(client.put(url, data=b"bad", headers=headers).json["offset"], 3)
        self.assertEqual(client.post(url + "/complete", headers=key).status_code, 422)
        self.assertFalse((self.storage / "Feedback").exists())
        self.assertEqual(client.post(url, json=body, headers=key).json["offset"], 0)
        with mock.patch("services.feedback_uploads.write_feedback_json", side_effect=OSError("disk full")):
            self.assertEqual(client.put(url, data=b"ab", headers=headers).status_code, 503)
        self.assertEqual(client.post(url, json=body, headers=key).json["offset"], 0)
        self.assertEqual(client.put(url, data=b"abc", headers=headers).json["offset"], 3)
        with mock.patch("services.feedback_uploads.refresh_feedback_index", side_effect=OSError("lost response")):
            self.assertEqual(client.post(url + "/complete", headers=key).status_code, 503)
        result = client.post(url, json=body, headers=key)
        self.assertTrue(result.json["complete"])
        self.assertEqual(client.get("/api/feedback").json["total"], 1)

    def test_upload_session_expiration_does_not_remove_a_published_record_or_active_upload(self):
        client = self.app.test_client()
        url = "/api/feedback/uploads"
        old = {"X-Feedback-Upload": "1" * 64}
        active = {"X-Feedback-Upload": "2" * 64}
        body = {"files": [{"name": "empty", "size": 0, "sha256": hashlib.sha256(b"").hexdigest()}]}
        self.assertEqual(client.post(url, json=body, headers=old).status_code, 200)
        result = client.post(url + "/complete", headers=old)
        folder = self.storage / "Feedback" / "UNKNOWN" / result.json["feedbackId"]
        self.assertTrue((folder / "empty").is_file())
        expired = next((self.storage / ".feedback-uploads").iterdir())
        os.utime(expired, (1_600_000_000, 1_600_000_000))
        with mock.patch("services.feedback_uploads._next_sweep", 0):
            self.assertEqual(client.post(url, json=body, headers=active).status_code, 200)
        self.assertFalse(expired.exists())
        self.assertTrue((folder / "empty").is_file())
        self.assertEqual(client.post(url, json=body, headers={**old, "X-Feedback-Require-Existing": "1"}).status_code, 410)
        self.assertEqual(client.post(url + "/complete", headers=active).status_code, 201)

    def test_feedback_is_not_restricted_by_package_upload_cap(self):
        self.app.config["MAX_CONTENT_LENGTH"] = 64

        response = self._submit(
            self.app.test_client(), machine="LARGE-FEEDBACK-PC", message="feedback upload cap",
        )

        self.assertEqual(response.status_code, 201)
        self.assertEqual(self.app.config["MAX_CONTENT_LENGTH"], 64)
        with self.app.test_request_context("/api/packages", method="POST"):
            self.assertEqual(request.max_content_length, 64)

    def test_two_accounts_are_isolated_and_direct_attachment_urls_do_not_bypass_scope(self):
        alice_client = self.app.test_client()
        bob_client = self.app.test_client()
        self._login(alice_client, "alice-user", "alice password phrase 123")
        self._login(bob_client, "bob-user", "bob password phrase 456")
        alice_id = self._submit(alice_client, machine="PC-ALICE", message="alice issue").get_json()["feedbackId"]
        bob_id = self._submit(bob_client, machine="PC-BOB", message="bob issue").get_json()["feedbackId"]

        alice_list = alice_client.get("/api/feedback?query=bob&limit=20&offset=0").get_json()
        self.assertEqual(alice_list["total"], 0)
        self.assertEqual(alice_list["summary"]["records"], 1)
        alice_summary = alice_client.get("/api/feedback?view=summary").get_json()
        self.assertEqual(set(alice_summary), {"summary", "access"})
        self.assertEqual(alice_summary["summary"], alice_list["summary"])
        self._submit(bob_client, machine="PC-BOB", message="another bob issue")
        self.assertEqual(bob_client.get("/api/feedback?view=summary").get_json()["summary"]["records"], 2)
        self.assertEqual(alice_client.get("/api/feedback?view=summary").get_json()["summary"]["records"], 1)
        self.assertEqual(alice_client.get(f"/api/feedback/{bob_id}").status_code, 404)
        self.assertEqual(
            alice_client.get(f"/api/feedback/{bob_id}/attachments/diagnostics.zip").status_code,
            404,
        )
        own_download = alice_client.get(f"/api/feedback/{alice_id}/attachments/diagnostics.zip")
        self.assertEqual(own_download.status_code, 200)
        self.assertEqual(own_download.data, b"diagnostics")
        self.assertIn(alice_id, own_download.headers["Content-Disposition"])
        self.assertEqual(own_download.headers["Accept-Ranges"], "bytes")
        self.assertEqual(own_download.headers["X-Content-Type-Options"], "nosniff")
        own_download.close()

    def test_anonymous_revoked_and_read_only_credentials_have_distinct_access(self):
        anonymous = self.app.test_client()
        self.assertEqual(anonymous.get("/api/feedback").status_code, 401)
        self.assertEqual(anonymous.get("/api/feedback?view=summary").status_code, 401)
        legacy_id = self._submit(anonymous, machine="LEGACY-PC", message="anonymous issue").get_json()["feedbackId"]

        alice_client = self.app.test_client()
        self._login(alice_client, "alice-user", "alice password phrase 123")
        alice_id = self._submit(alice_client, machine="PC-ALICE", message="owned issue").get_json()["feedbackId"]
        revoke_all_user_sessions(self.cache, int(self.alice["id"]), reason="test")
        self.assertEqual(alice_client.get("/api/feedback").status_code, 401)
        self.assertEqual(alice_client.get("/api/account/feedback-devices").status_code, 401)

        developer_client = self.app.test_client()
        self._login(developer_client, "sdk-developer", "developer password 789")
        result = developer_client.get("/api/feedback?limit=20&offset=0").get_json()
        self.assertEqual(result["access"], {"scope": "all", "can_manage": False})
        self.assertEqual({item["feedback_id"] for item in result["items"]}, {legacy_id, alice_id})

        key = create_api_key(
            self.cache,
            name="feedback-downloader",
            scopes="feedback:read",
            created_by="test",
        )
        key_result = anonymous.get(
            "/api/feedback?limit=20&offset=0",
            headers={"Authorization": f"Bearer {key['key']}"},
        )
        self.assertEqual(key_result.status_code, 200)
        self.assertEqual(key_result.get_json()["access"]["scope"], "all")
        revoke_api_key(self.cache, key["id"])
        self.assertEqual(anonymous.get(
            "/api/feedback?limit=20&offset=0",
            headers={"Authorization": f"Bearer {key['key']}"},
        ).status_code, 401)

        expired = create_api_key(
            self.cache,
            name="expired-feedback-downloader",
            scopes="feedback:read",
            created_by="test",
        )
        db = self.cache.get_db()
        try:
            db.execute(
                "UPDATE api_keys SET expires_at = ? WHERE id = ?",
                ("2020-01-01T00:00:00+00:00", expired["id"]),
            )
            db.commit()
        finally:
            db.close()
        self.assertEqual(anonymous.get(
            "/api/feedback?limit=20&offset=0",
            headers={"Authorization": f"Bearer {expired['key']}"},
        ).status_code, 401)

    def test_personal_feedback_scope_is_owner_only_even_with_full_inbox_access(self):
        _, error = create_user(self.cache, "db-admin", "db admin password 123", role="admin")
        self.assertIsNone(error)
        other = self.app.test_client()
        self._login(other, "alice-user", "alice password phrase 123")
        fields = {"updateDeviceId": "a" * 64, "appVersion": "1.2.3"}
        other_id = self._submit(other, machine="SHARED", message="other issue", fields=fields).json["feedbackId"]
        self._submit(self.app.test_client(), machine="SHARED", message="anonymous", fields=fields)
        own_access = {"scope": "own", "can_manage": False}
        for username, password in (("db-admin", "db admin password 123"), ("sdk-developer", "developer password 789")):
            with self.subTest(username=username):
                client = self.app.test_client()
                self._login(client, username, password)
                own_id = self._submit(client, machine="SHARED", message="personal", fields=fields).json["feedbackId"]
                listing = client.get("/api/feedback?scope=own&owner_user_id=" + str(self.alice["id"])).json
                self.assertEqual(listing["access"], own_access)
                self.assertEqual([item["feedback_id"] for item in listing["items"]], [own_id])
                self.assertNotIn("update_device_id", listing["items"][0])
                self.assertEqual(client.get("/api/feedback?scope=own&view=summary").json["summary"]["records"], 1)
                self.assertEqual(client.get("/api/feedback?scope=own&view=selection").status_code, 403)
                self.assertEqual(client.get("/api/feedback?scope=own&device_id=" + "a" * 64).status_code, 403)
                self.assertEqual(client.get(f"/api/feedback/{other_id}?scope=own").status_code, 404)
                self.assertEqual(client.get(f"/api/feedback/{other_id}/attachments/diagnostics.zip?scope=own").status_code, 404)
                detail = client.get(f"/api/feedback/{own_id}?scope=own").json
                self.assertEqual(detail["access"], own_access)
                self.assertNotIn("update_device_id", detail)
                with client.get(f"/api/feedback/{own_id}/attachments/diagnostics.zip?scope=own") as download:
                    self.assertEqual(download.data, b"diagnostics")
                    self.assertEqual(download.headers["Cache-Control"], "no-store")
                devices = client.get("/api/account/feedback-devices?scope=all")
                self.assertEqual(devices.headers["Cache-Control"], "no-store")
                self.assertEqual(devices.json, {
                    "items": [{"machine_name": "SHARED", "app_version": "1.2.3", "feedback_count": 1,
                               "latest_feedback_id": own_id, "latest_at": detail["created_at"]}],
                    "limit": 20, "offset": 0, "total": 1, "unidentified_count": 0,
                })
                self.assertEqual(client.get(f"/api/feedback/{other_id}").json["update_device_id"], "a" * 64)
                self.assertEqual(client.get("/api/feedback").json["access"]["scope"], "all")

    def test_personal_feedback_requires_a_database_session(self):
        anonymous = self.app.test_client()
        configured = self.app.test_client()
        self._login(configured, "config-admin", "test-secret")
        key = create_api_key(self.cache, name="inbox", scopes="feedback:read", created_by="test")
        basic = base64.b64encode(b"config-admin:test-secret").decode("ascii")
        for path in (
            "/api/account/feedback-devices", "/api/feedback?scope=own",
            "/api/feedback/unknown?scope=own", "/api/feedback/unknown/attachments/file?scope=own",
        ):
            with self.subTest(path=path):
                self.assertEqual(anonymous.get(path).status_code, 401)
                self.assertEqual(anonymous.get(path, headers={"Authorization": f"Basic {basic}"}).status_code, 401)
                self.assertEqual(anonymous.get(path, headers={"Authorization": f"Bearer {key['key']}"}).status_code, 401)
                self.assertEqual(configured.get(path).status_code, 403)

    def test_feedback_devices_validate_paging_and_distinguish_unavailable_storage(self):
        client = self.app.test_client()
        self._login(client, "alice-user", "alice password phrase 123")
        path = "/api/account/feedback-devices"
        self.assertEqual(client.get(path).json["total"], 0)
        for query in ("limit=0", "limit=101", "offset=-1", "offset=invalid"):
            self.assertEqual(client.get(f"{path}?{query}").status_code, 400)
        with mock.patch.object(self.ctx.feedback_inventory, "snapshot", side_effect=PermissionError):
            self.assertEqual(client.get(path).status_code, 503)

    def test_admin_user_devices_share_personal_projection_but_add_ids_only_for_admin(self):
        alice = self.app.test_client()
        self._login(alice, "alice-user", "alice password phrase 123")
        bob = self.app.test_client()
        self._login(bob, "bob-user", "bob password phrase 456")
        self._submit(bob, machine="SHARED", message="other account", fields={"updateDeviceId": "a" * 64})
        self._submit(alice, machine="SHARED", message="unidentified")
        device_ids = {}
        for device_id in ("a" * 64, "b" * 64):
            result = self._submit(alice, machine="SHARED", message="owned", fields={"updateDeviceId": device_id})
            device_ids[result.json["feedbackId"]] = device_id
        admin = self.app.test_client()
        self._login(admin, "config-admin", "test-secret")
        path = f"/api/admin/users/{self.alice['id']}/feedback-devices"
        response = admin.get(path, query_string={"owner_user_id": self.bob["id"]})
        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.headers["Cache-Control"], "no-store")
        personal = alice.get("/api/account/feedback-devices?limit=10&include_device_id=true").json
        self.assertEqual((personal["total"], personal["unidentified_count"]), (2, 1))
        expected = []
        for item in personal["items"]:
            self.assertNotIn("update_device_id", item)
            expected.append({**item, "update_device_id": device_ids[item["latest_feedback_id"]]})
        self.assertEqual(response.json, {**personal, "items": expected})
        second = admin.get(f"{path}?offset=1&limit=1").json
        self.assertEqual(second["items"], response.json["items"][1:])
        self.assertEqual(second["total"], 2)
        self.assertEqual(admin.get("/api/admin/users/99999/feedback-devices").status_code, 404)
        self.assertEqual(admin.get(f"{path}?limit=0").status_code, 400)
        self.assertEqual(admin.get(f"{path}?offset=-1").status_code, 400)
        with mock.patch.object(self.ctx.feedback_inventory, "snapshot", side_effect=PermissionError):
            self.assertEqual(admin.get(path).status_code, 503)

    def test_admin_user_devices_require_users_and_updates_and_full_feedback_access(self):
        path = f"/api/admin/users/{self.bob['id']}/feedback-devices"
        anonymous = self.app.test_client()
        reader = self.app.test_client()
        self._login(reader, "sdk-developer", "developer password 789")
        ordinary = self.app.test_client()
        self._login(ordinary, "alice-user", "alice password phrase 123")
        required = {"users:manage", "updates:history:read", "feedback:read"}
        _, error = replace_role_permissions(self.cache, "user", required)
        self.assertIsNone(error)
        with mock.patch.object(self.ctx.feedback_inventory, "snapshot", side_effect=AssertionError("forbidden disk access")):
            self.assertEqual(anonymous.get(path).status_code, 401)
            self.assertEqual(ordinary.get(path).status_code, 403)
            key = create_api_key(self.cache, name="limited", scopes="feedback:read,updates:history:read", created_by="test")
            self.assertEqual(anonymous.get(path, headers={"Authorization": f"Bearer {key['key']}"}).status_code, 403)
            for missing in sorted(required):
                with self.subTest(missing=missing):
                    _, error = replace_role_permissions(self.cache, "developer", required - {missing})
                    self.assertIsNone(error)
                    self.assertEqual(reader.get(path).status_code, 403)
                    self.assertEqual(reader.get("/api/admin/users/99999/feedback-devices").status_code, 403)
        _, error = replace_role_permissions(self.cache, "developer", required)
        self.assertIsNone(error)
        self.assertEqual(reader.get(path).status_code, 200)

    def test_update_device_filters_preserve_legacy_candidates_and_ownership(self):
        owner = self.app.test_client()
        self._login(owner, "alice-user", "alice password phrase 123")
        current_device = "a" * 64
        other_device = "b" * 64
        records = {}
        for label, name, fields in (
            ("current", "Straße-PC", {"updateDeviceId": current_device}),
            ("renamed", "NEW-PC", {"updateDeviceId": current_device}),
            ("same-name", "Straße-PC", {"updateDeviceId": other_device}),
            ("legacy", "Straße-PC", {}),
            ("partial", "Straße-PC-EXTRA", {}),
        ):
            submission = self._submit(owner, machine=name, message=label, fields=fields)
            self.assertEqual(submission.status_code, 201)
            records[label] = submission.json["feedbackId"]

        developer = self.app.test_client()
        self._login(developer, "sdk-developer", "developer password 789")
        exact = developer.get("/api/feedback", query_string={"device_id": current_device})
        self.assertEqual(exact.status_code, 200)
        self.assertEqual(exact.headers["Cache-Control"], "no-store")
        self.assertEqual({item["feedback_id"] for item in exact.json["items"]}, {records["current"], records["renamed"]})
        self.assertEqual({item["update_device_id"] for item in exact.json["items"]}, {current_device})
        self.assertEqual(exact.json["summary"]["records"], 2)
        legacy = developer.get("/api/feedback", query_string={"legacy_machine": "STRASSE-pc"}).json
        self.assertEqual([item["feedback_id"] for item in legacy["items"]], [records["legacy"]])
        name_search = developer.get("/api/feedback", query_string={"machine": "strasse-pc"}).json
        self.assertEqual(name_search["total"], 4)
        self.assertEqual(developer.get(f"/api/feedback/{records['current']}").json["update_device_id"], current_device)
        self.assertEqual(developer.get("/api/admin/stats/update-devices").status_code, 403)
        for invalid in ("", current_device.upper(), current_device[:63]):
            self.assertEqual(developer.get("/api/feedback", query_string={"device_id": invalid}).status_code, 400)
        long_name = "工" * 255
        long_feedback = self._submit(owner, machine=long_name, message="legacy long name").json["feedbackId"]
        long_match = developer.get("/api/feedback", query_string={"legacy_machine": long_name}).json
        self.assertEqual([item["feedback_id"] for item in long_match["items"]], [long_feedback])
        self.assertEqual(developer.get("/api/feedback", query_string={"legacy_machine": long_name + "工"}).status_code, 400)

        self.assertTrue(all("update_device_id" not in item for item in owner.get("/api/feedback").json["items"]))
        self.assertNotIn("update_device_id", owner.get(f"/api/feedback/{records['current']}").json)
        for filters in ({"device_id": current_device}, {"legacy_machine": "Straße-PC"}):
            self.assertEqual(owner.get("/api/feedback", query_string=filters).status_code, 403)
            self.assertEqual(owner.get("/api/feedback", query_string={**filters, "view": "summary"}).status_code, 403)
        # Owner-only projection must not remove a field from the shared inventory cache.
        self.assertEqual(developer.get("/api/feedback", query_string={"device_id": current_device}).json["total"], 2)
        updates_key = create_api_key(self.cache, name="updates-only", scopes="updates:history:read")
        token = {"Authorization": f"Bearer {updates_key['key']}", "X-Update-Device-Id": current_device}
        self.assertEqual(self.app.test_client().get("/api/feedback", headers=token).status_code, 403)

    def test_feedback_device_id_accepts_valid_header_and_form_without_changing_upload_access(self):
        client = self.app.test_client()
        field = "c" * 64
        header = "d" * 64
        for index, (form_value, header_value, expected) in enumerate((
            (field, header, header), (field, "D" * 64, field), (None, header, header), (None, None, None),
            (field + " ", None, None), ("C" * 64, None, None), ("x" * 1024, None, None), ("../" + field, "bad", None),
        )):
            with self.subTest(index=index):
                fields = {"updateDeviceId": form_value} if form_value is not None else {}
                headers = {"X-Update-Device-Id": header_value} if header_value is not None else {}
                result = self._submit(client, machine="FIXTURE-PC", message="fixture", fields=fields, headers=headers)
                self.assertEqual(result.status_code, 201)
                self.assertNotIn("updateDeviceId", result.json)
                directory = self.storage / "Feedback" / "FIXTURE-PC" / result.json["feedbackId"]
                metadata = json.loads((directory / "feedback.json").read_text(encoding="utf-8"))
                if expected is None:
                    self.assertNotIn("updateDeviceId", metadata)
                else:
                    self.assertEqual(metadata["updateDeviceId"], expected)
                self.assertIsNone(metadata["ownerUserId"])
                self.assertEqual((directory / "diagnostics.zip").read_bytes(), b"diagnostics")
        self.assertEqual(client.get("/api/feedback", headers={"X-Update-Device-Id": header}).status_code, 401)

    def test_fixed_basic_account_downloads_attachment_and_writes_database_audit(self):
        client = self.app.test_client()
        feedback_id = self._submit(client, machine="FIXED-ACCOUNT-PC", message="fixed account check").get_json()["feedbackId"]
        token = base64.b64encode(b"config-admin:test-secret").decode("ascii")
        headers = {"Authorization": f"Basic {token}"}

        listing = client.get("/api/feedback?limit=20&offset=0", headers=headers)
        self.assertEqual(listing.status_code, 200)
        self.assertIn(feedback_id, {item["feedback_id"] for item in listing.get_json()["items"]})
        self.assertEqual(client.get(f"/api/feedback/{feedback_id}", headers=headers).status_code, 200)
        attachment = client.get(f"/api/feedback/{feedback_id}/attachments/diagnostics.zip", headers=headers)
        self.assertEqual(attachment.status_code, 200)
        self.assertEqual(attachment.data, b"diagnostics")
        attachment.close()

        db = self.cache.get_db()
        try:
            audit = db.execute(
                "SELECT actor_id, target_id, detail FROM audit_log WHERE action = ? AND target_id = ?",
                ("feedback_attachment_download", feedback_id),
            ).fetchone()
            self.assertEqual(tuple(audit), ("config-admin", feedback_id, "attachment=diagnostics.zip"))
        finally:
            db.close()

    def test_queue_searches_full_message_names_and_current_handling_without_leaking_into_own_view(self):
        admin, owner, reader = (self.app.test_client() for _ in range(3))
        self._login(admin, "config-admin", "test-secret")
        self._login(owner, "alice-user", "alice password phrase 123")
        self._login(reader, "sdk-developer", "developer password 789")
        identifier = self._submit(owner, machine="TEST-B", message="长描述" * 90 + "冷启动超时").json["feedbackId"]
        self._submit(admin, machine="TEST-C", message="冷启动超时")
        (self.storage / "Feedback" / "机器备注.md").write_text(
            "| 机器名 | 客户 | 远程软件 | 远程设备代码 | 备注 | 信息记录日期 | 设备显示名 |\n"
            "|---|---|---|---|---|---|---|\n| TEST-B | | | | 仅供维护 | | 三号工位 |\n", encoding="utf-8")
        url = "/api/admin/feedback-queue"
        self.assertEqual(self.app.test_client().get(url).status_code, 401)
        self.assertEqual(owner.get(url).status_code, 403)
        self.assertEqual(admin.get(url + "?scope=own").status_code, 400)
        self.assertEqual(reader.get(url + "?view=selection&status=new").status_code, 403)
        self.assertEqual(admin.get(url + "?view=selection&status=resolved").status_code, 400)
        for field in ("focus", "sort", "view"):
            self.assertEqual(admin.get(url, query_string={field: "unknown"}).status_code, 400)
        for malformed in ("exact_machine=yes&machine=A", "exact_machine=true", "exact_version=true&app_version=%20",
                          "status=resolved", "query=one&query=two", "machineName=wrong"):
            self.assertEqual(admin.get(url + "?view=selection&status=open&" + malformed).status_code, 400)

        update = f"/api/admin/feedback/{identifier}/handling"
        for revision, conclusion in enumerate(("旧的排查结论", "内部处理建议")):
            self.assertEqual(admin.put(update, json={
                "conclusion": conclusion, "fixed_version": "1.5.21.9", "verification": "复测正常", "revision": revision,
            }).status_code, 200)
        with mock.patch("services.feedback_admin._sha256", side_effect=AssertionError("list must not read file bodies")):
            labels = admin.get(url, query_string={"machine": "三号"}).json
            self.assertEqual(labels["total"], 1)
            self.assertEqual(labels["items"][0]["machine_display_name"], "三号工位")
            self.assertEqual(labels["breakdown"]["machines"], [{"value": "TEST-B", "label": "三号工位", "count": 1}])
            self.assertEqual(admin.get(url, query_string={"query": "仅供维护"}).json["total"], 0)
            self.assertEqual(reader.get(url, query_string={"query": "三号工位"}).json["total"], 0)
            self.assertEqual(reader.get(url, query_string={"query": "旧的排查结论"}).json["total"], 0)
            for needle, field in (("内部处理", "conclusion"), ("复测正常", "verification"), ("1.5.21.9", "fixed_version"),
                                  ("alice-user", "owner_username"), ("diagnostics.ZIP", "attachment")):
                result = reader.get(url, query_string={"query": needle, "machine": "test-b"})
                self.assertEqual(result.status_code, 200)
                self.assertEqual(result.headers["Cache-Control"], "no-store")
                self.assertEqual(result.json["access"], {"scope": "all", "can_manage": False})
                self.assertEqual(result.json["summary"]["records"], 1)
                item = result.json["items"][0]
                self.assertEqual(item["matched_field"], field)
                self.assertEqual(item["handling_summary"]["fixed_version"], "1.5.21.9")
                for hidden in ("_search", "machine_display_name", "handling", "message", "attachments"):
                    self.assertNotIn(hidden, item)

        for needle in ("三号工位", "内部处理", "1.5.21.9", "复测正常"):
            self.assertEqual(owner.get("/api/feedback", query_string={"query": needle, "scope": "own", "search": "full"})
                             .json["total"], 0)
        result = owner.get("/api/feedback", query_string={"scope": "own", "search": "full", "query": "冷启动"}).json
        self.assertEqual(result["summary"]["records"], 1)
        self.assertEqual(result["items"][0]["feedback_id"], identifier)
        self.assertIn("冷启动", result["items"][0]["message_preview"])
        self.assertNotIn("handling_summary", result["items"][0])
        self.assertEqual(owner.get("/api/feedback", query_string={"query": "冷启动"}).json["total"], 0)
        for client in (owner, reader, admin):
            public = client.get("/api/feedback?search=full").get_data(as_text=True)
            for secret in ("三号工位", "内部处理", "1.5.21.9", "handling_summary", "_search"):
                self.assertNotIn(secret, public)

    def test_matching_descriptions_use_full_text_and_do_not_expose_other_owners_to_personal_pages(self):
        admin, owner = self.app.test_client(), self.app.test_client()
        self._login(admin, "config-admin", "test-secret")
        self._login(owner, "alice-user", "alice password phrase 123")
        prefix = "图像预览异常" * 32
        base = self._submit(owner, machine="QA-1", message=prefix + "\n  Error 42").json["feedbackId"]
        other = self._submit(admin, machine="QA-2", message=prefix + " Error   42").json["feedbackId"]
        for suffix in (" Error 43", " error 42", " Error 42。"):
            self._submit(admin, machine="QA-2", message=prefix + suffix)
        for _ in range(2):
            self._submit(admin, machine="QA-2", message="")
        self.assertEqual(admin.put(f"/api/admin/feedback/{other}/status", json={"status": "resolved"}).status_code, 200)
        url = "/api/admin/feedback-queue"
        result = admin.get(url, query_string={"status": "open", "machine": "QA-1", "focus": "repeated"}).json
        self.assertEqual(result["total"], 1)
        self.assertEqual(result["items"][0]["same_description"], {"other_count": 1, "resolved_count": 1})
        self.assertEqual(admin.get(url + "?focus=repeated").json["total"], 2)
        matches = admin.get(url, query_string={"same_description": base, "status": "resolved"}).json
        self.assertEqual([item["feedback_id"] for item in matches["items"]], [other])
        self.assertEqual(matches["items"][0]["same_description"]["resolved_count"], 0)
        self.assertEqual(admin.get(url + "?same_description=missing").status_code, 400)
        self.assertEqual(admin.get(url + "?view=selection&status=open&same_description=" + base).status_code, 400)
        self.assertEqual(owner.get(url + "?same_description=" + base).status_code, 403)
        personal = owner.get("/api/feedback?scope=own&search=full&query=Error").json
        self.assertEqual(personal["total"], 1)
        self.assertNotIn("same_description", personal["items"][0])
        self.assertNotIn(other, json.dumps(personal))

    def test_queue_selection_keeps_status_search_and_focus_and_rejects_unavailable_storage(self):
        admin = self.app.test_client()
        self._login(admin, "config-admin", "test-secret")
        url = "/api/admin/feedback-queue"
        matched = [self._submit(admin, machine="TEST-1", message="图像异常").json["feedbackId"] for _ in range(4)]
        self._submit(admin, machine="TEST-11", message="图像异常")
        self._submit(admin, machine="TEST-1", message="其他问题")
        admin.post("/api/feedback", data={"machineName": "TEST-1", "message": "图像异常"})
        for identifier, status in zip(matched[2:], ("in_progress", "resolved")):
            self.assertEqual(admin.put(f"/api/admin/feedback/{identifier}/status", json={"status": status}).status_code, 200)
        filters = {"machine": "test-1", "exact_machine": "true", "query": "图像", "status": "new",
                   "focus": "has_files", "limit": 1, "offset": 1}
        page = admin.get(url, query_string=filters).json
        self.assertEqual(page["total"], 2)
        self.assertEqual(len(page["items"]), 1)
        self.assertEqual(page["summary"]["status_counts"], {"new": 2, "in_progress": 1, "resolved": 1})
        self.assertEqual(page["focus_counts"]["no_files"], 1)
        self.assertEqual(page["breakdown"]["machines"][0]["count"], 2)
        for status, expected in (("new", matched[:2]), ("in_progress", matched[2:3]), ("open", matched[:3])):
            selection = admin.get(url, query_string={**filters, "status": status, "view": "selection"}).json
            self.assertEqual(selection["total"], len(expected))
            self.assertCountEqual(selection["feedback_ids"], expected)
        with mock.patch.object(self.ctx.feedback_inventory, "snapshot", side_effect=PermissionError):
            self.assertEqual(admin.get(url).status_code, 503)
            self.assertEqual(admin.get(url, query_string={**filters, "view": "selection"}).status_code, 503)

    def test_account_submission_requires_a_database_session_for_every_request_and_never_falls_back_to_anonymous(self):
        customer, anon, admin = (self.app.test_client() for _ in range(3))
        self._login(admin, "config-admin", "test-secret")
        login = self._login(customer, "alice-user", "alice password phrase 123")
        csrf = {"Origin": "http://localhost", "X-CSRF-Token": login["csrf_token"]}
        chunks = "/api/account/feedback/uploads"
        upload = {**csrf, "X-Feedback-Upload": "1" * 64}
        manifest = {"message": "支持多附件", "machineName": "QA", "ownerUserId": str(self.bob["id"]),
                    "files": [{"name": "note.txt", "size": 4, "sha256": hashlib.sha256(b"test").hexdigest()}]}
        for client in (anon, admin):
            self.assertEqual(client.post(chunks, json=manifest, headers={"X-Feedback-Upload": "1" * 64}).status_code, 401)
        self.assertFalse((self.storage / "Feedback").exists())
        self.assertEqual(customer.post(chunks, json=manifest, headers={"Origin": "http://localhost"}).status_code, 403)
        text_headers = {**csrf, "X-Feedback-Upload": "2" * 64}
        note = {"message": "图\n" * 1999 + "异常", "ownerUsername": "bob-user", "files": []}
        self.assertEqual(anon.post(chunks, json=note, headers=text_headers).status_code, 401)
        self.assertEqual(customer.post("/api/feedback/uploads", json=note, headers=text_headers).status_code, 400)
        self.assertEqual(customer.post(chunks, json={**note, "message": "  "}, headers=text_headers).status_code, 400)
        self.assertEqual(customer.post(chunks, json=note, headers=text_headers).json["total"], 0)
        text = customer.post(chunks + "/complete", headers=text_headers)
        self.assertEqual(text.status_code, 201)
        recovered = customer.post(chunks, json=note, headers={**text_headers, "X-Feedback-Require-Existing": "1"})
        self.assertEqual(recovered.json, text.json)
        detail = customer.get(f"/api/feedback/{text.json['feedbackId']}?scope=own").json
        self.assertEqual(detail["message"], note["message"])
        self.assertEqual(detail["attachments"], [])
        self.assertEqual(detail["owner_username"], "alice-user")
        self.assertEqual(customer.post(chunks, json=manifest, headers=upload).json["offset"], 0)
        self.assertEqual(anon.put(chunks, headers={**upload, "Upload-Offset": "0"}, data=b"test").status_code, 401)
        self.assertEqual(customer.put(chunks, headers={**upload, "Upload-Offset": "0"}, data=b"test").json["offset"], 4)
        self.assertEqual(anon.post(chunks + "/complete", headers=upload).status_code, 401)
        receipt = customer.post(chunks + "/complete", headers=upload)
        self.assertEqual(receipt.status_code, 201)
        page = customer.get("/api/feedback?scope=own").json
        self.assertEqual({item["feedback_id"] for item in page["items"]}, {text.json["feedbackId"], receipt.json["feedbackId"]})
        self.assertTrue(all(item["owner_user_id"] == self.alice["id"] for item in page["items"]))

    def test_browser_login_submission_binds_verified_account_not_forged_form_owner(self):
        client = self.app.test_client()
        login = self._login(client, "alice-user", "alice password phrase 123")
        response = client.post(
            "/api/feedback",
            data={
                "message": "browser issue",
                "machineName": "BROWSER-PC",
                "ownerUserId": str(self.bob["id"]),
                "ownerUsername": "bob-user",
            },
            headers={
                "Origin": "http://localhost",
                "Sec-Fetch-Site": "same-origin",
                "X-CSRF-Token": login["csrf_token"],
            },
        )
        self.assertEqual(response.status_code, 201)
        detail = client.get(f"/api/feedback/{response.get_json()['feedbackId']}").get_json()
        self.assertEqual(detail["owner_user_id"], self.alice["id"])
        self.assertEqual(detail["owner_username"], "alice-user")

    def test_forced_password_change_session_cannot_submit_or_read_feedback(self):
        forced, error = create_user(
            self.cache,
            "forced-change-user",
            "temporary password phrase 123",
            role="user",
            must_change_password=True,
            account_origin="administrator_created",
        )
        self.assertIsNone(error)
        self.assertIsNotNone(forced)
        client = self.app.test_client()
        self._login(client, "forced-change-user", "temporary password phrase 123")

        self.assertEqual(client.get("/api/feedback").status_code, 403)
        for path in ("/api/account/feedback-devices", "/api/feedback?scope=own"):
            response = client.get(path)
            self.assertEqual(response.status_code, 403)
            self.assertEqual(response.json["code"], "password_change_required")
        drawer = client.get("/api/admin/feedback/unknown/drawer")
        self.assertEqual(drawer.status_code, 403)
        self.assertEqual(drawer.json["code"], "password_change_required")
        self.assertEqual(
            self._submit(client, machine="FORCED-PC", message="blocked issue").status_code,
            403,
        )

    def test_status_response_keeps_management_access_and_inbox_refreshes(self):
        client = self.app.test_client()
        login = self._login(client, "config-admin", "test-secret")
        identifier = self._submit(client, machine="PC-ADMIN", message="issue").get_json()["feedbackId"]
        headers = {"Origin": "http://localhost", "X-ColorVision-Web": "1", "X-CSRF-Token": login["csrf_token"]}
        with mock.patch("services.feedback_admin._sha256", side_effect=AssertionError("must not hash")):
            for status in ("in_progress", "resolved", "in_progress"):
                response = client.put(f"/api/admin/feedback/{identifier}/status", json={"status": status}, headers=headers)
                self.assertEqual(response.status_code, 200)
                self.assertEqual(response.get_json()["access"], {"scope": "all", "can_manage": True})
                self.assertEqual(response.get_json()["status"], status)
                inbox = client.get("/api/feedback?status=in_progress").get_json()
                self.assertEqual(inbox["total"], int(status == "in_progress"))
                self.assertEqual(inbox["summary"]["status_counts"][status], 1)

    def test_browser_detail_can_skip_hashing_but_default_download_manifest_keeps_hash(self):
        client = self.app.test_client()
        self._login(client, "config-admin", "test-secret")
        identifier = self._submit(client, machine="PC-ADMIN", message="issue").get_json()["feedbackId"]
        with mock.patch("services.feedback_admin._sha256", side_effect=AssertionError("must not hash")):
            response = client.get(f"/api/feedback/{identifier}?include_hashes=false")
            self.assertEqual(response.status_code, 200)
            self.assertNotIn("sha256", response.get_json()["attachments"][0])
        full = client.get(f"/api/feedback/{identifier}").get_json()
        self.assertEqual(len(full["attachments"][0]["sha256"]), 64)

    def test_handling_authorization_csrf_conflict_and_public_data_boundary(self):
        admin = self.app.test_client()
        login = self._login(admin, "config-admin", "test-secret")
        owner = self.app.test_client()
        self._login(owner, "alice-user", "alice password phrase 123")
        identifier = self._submit(owner, machine="PC-ALICE", message="issue").get_json()["feedbackId"]
        url = f"/api/admin/feedback/{identifier}/handling"
        payload = {"conclusion": "内部诊断", "fixed_version": "1.2.3", "verification": "已复测", "revision": 0}
        anonymous = self.app.test_client()
        self.assertEqual(anonymous.get(url).status_code, 401)
        self.assertEqual(owner.get(url).status_code, 403)
        self.assertEqual(owner.put(url, json=payload).status_code, 403)
        reader = self.app.test_client()
        self._login(reader, "sdk-developer", "developer password 789")
        self.assertEqual(reader.get(url).status_code, 200)
        self.assertEqual(reader.put(url, json=payload).status_code, 403)
        for scope in ("feedback:read", "feedback:manage"):
            key = create_api_key(self.cache, name="handling-test", scopes=scope, created_by="test")
            self.assertEqual(anonymous.get(url, headers={"Authorization": f"Bearer {key['key']}"}).status_code, 200)
        headers = {"Origin": "http://localhost", "X-ColorVision-Web": "1"}
        self.assertEqual(admin.put(url, json=payload, headers=headers).status_code, 403)
        headers["X-CSRF-Token"] = login["csrf_token"]
        saved = admin.put(url, json=payload, headers=headers)
        self.assertEqual(saved.status_code, 200, saved.get_data(as_text=True))
        self.assertEqual(saved.get_json()["actor_id"], "config-admin")
        self.assertEqual(reader.get(url).get_json()["conclusion"], payload["conclusion"])
        self.assertEqual(admin.put(url, json=payload, headers=headers).status_code, 409)
        self.assertEqual(admin.put(url, json={**payload, "revision": 1, "actor_id": "forged"}, headers=headers).status_code, 400)
        self.assertNotIn("handling", owner.get(f"/api/feedback/{identifier}").get_json())
        self.assertNotIn("内部诊断", owner.get("/api/feedback").get_data(as_text=True))
        self.assertEqual(owner.get(f"/api/feedback/{identifier}/attachments/.admin.json").status_code, 404)
        again = admin.put(url, json={**payload, "revision": 1}, headers=headers)
        self.assertFalse(again.get_json()["changed"])
        self.assertEqual(admin.get("/api/admin/feedback/missing/handling").status_code, 404)
        db = self.cache.get_db()
        try:
            self.assertEqual(db.execute("SELECT COUNT(*) FROM audit_log WHERE action = 'feedback_handling_update'").fetchone()[0], 1)
        finally:
            db.close()

    def test_admin_drawer_reads_current_detail_and_handling_with_one_lookup(self):
        admin = self.app.test_client()
        login = self._login(admin, "config-admin", "test-secret")
        identifier = self._submit(admin, machine="PC-DRAWER", message="issue").json["feedbackId"]
        admin_detail = f"/api/admin/feedback/{identifier}"
        public_detail = f"/api/feedback/{identifier}?include_hashes=false"
        headers = {"Origin": "http://localhost", "X-ColorVision-Web": "1", "X-CSRF-Token": login["csrf_token"]}
        saved = admin.put(f"{admin_detail}/handling", headers=headers, json={
            "conclusion": "internal result", "fixed_version": "1.2.3", "verification": "passed", "revision": 0,
        })
        self.assertEqual(saved.status_code, 200)
        published = admin.get(public_detail).json
        handling = admin.get(f"{admin_detail}/handling").json
        self.assertNotIn("handling", published)
        self.assertNotIn("handling", admin.get(admin_detail).json)
        self.assertEqual(len(admin.get(admin_detail).json["attachments"][0]["sha256"]), 64)

        with mock.patch.object(feedback_admin, "_locate_feedback", wraps=feedback_admin._locate_feedback) as locate, \
             mock.patch.object(feedback_admin, "_read_json_object", wraps=feedback_admin._read_json_object) as read_json, \
             mock.patch.object(feedback_admin, "_sha256", side_effect=AssertionError("must not hash")):
            response = admin.get(f"{admin_detail}/drawer")
        self.assertEqual(response.status_code, 200)
        self.assertIn("no-store", response.headers["Cache-Control"])
        self.assertEqual(response.json, {**published, "handling": {"record": handling}})
        self.assertEqual(locate.call_count, 1)
        self.assertEqual(sum(call.args[0].name == ".admin.json" for call in read_json.call_args_list), 1)

        directory = next((self.storage / "Feedback").glob(f"*/{identifier}"))
        shutil.copytree(directory, directory.parent / "duplicate-record")
        duplicate = admin.get(f"{admin_detail}/drawer")
        self.assertEqual(duplicate.status_code, 404)
        self.assertEqual(duplicate.json, admin.get(public_detail).json)
        missing = admin.get("/api/admin/feedback/missing/drawer")
        self.assertEqual((missing.status_code, missing.json), (404, {"error": "Feedback not found"}))

    def test_admin_drawer_requires_handling_scope_and_full_inbox_access(self):
        owner = self.app.test_client()
        self._login(owner, "alice-user", "alice password phrase 123")
        identifier = self._submit(owner, machine="PC-OWNER", message="issue").json["feedbackId"]
        url = f"/api/admin/feedback/{identifier}/drawer"
        anonymous = self.app.test_client()
        self.assertEqual(anonymous.get(url).status_code, 401)
        self.assertEqual(owner.get(url).status_code, 403)
        _, error = replace_role_permissions(self.cache, "user", ["feedback:read"])
        self.assertIsNone(error)
        with mock.patch.object(feedback_admin, "_locate_feedback", side_effect=AssertionError("forbidden reads disk")):
            self.assertEqual(owner.get(url).status_code, 403)
        response = owner.get(f"/api/feedback/{identifier}?include_hashes=false&include_handling=true")
        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.json["access"], {"scope": "own", "can_manage": False})
        self.assertNotIn("handling", response.json)

        reader = self.app.test_client()
        self._login(reader, "sdk-developer", "developer password 789")
        self.assertEqual(reader.get(url).json["access"], {"scope": "all", "can_manage": False})
        for scope, can_manage in (("feedback:read", False), ("feedback:manage", True), ("admin:*", True)):
            with self.subTest(scope=scope):
                key = create_api_key(self.cache, name="drawer-test", scopes=scope, created_by="test")
                response = anonymous.get(url, headers={"Authorization": f"Bearer {key['key']}"})
                self.assertEqual(response.status_code, 200)
                self.assertEqual(response.json["access"], {"scope": "all", "can_manage": can_manage})

    def test_personal_session_remains_owner_only_during_feedback_permission_edits(self):
        owner = self.app.test_client()
        login = self._login(owner, "alice-user", "alice password phrase 123")
        identifier = self._submit(owner, machine="PC-OWNER", message="own").json["feedbackId"]
        root = "/api/admin/feedback"
        record = f"{root}/{identifier}"
        for scope in ("feedback:read", "feedback:manage"):
            _, error = replace_role_permissions(self.cache, "user", [scope])
            self.assertIsNone(error)
            for url in (root, root + "-queue", record, record + "/handling", record + "/drawer",
                        record + "/preview?filename=diagnostics.zip", record + "/attachments/diagnostics.zip"):
                with self.subTest(scope=scope, url=url):
                    self.assertEqual(owner.get(url).status_code, 403)
            headers = {"Origin": "http://localhost", "X-CSRF-Token": login["csrf_token"], "X-ColorVision-Web": "1"}
            for url, payload in (
                (record + "/handling", {"conclusion": "private", "verification": "", "fixed_version": "", "revision": 0}),
                (record + "/status", {"status": "resolved"}),
                (root + "/status", {"status": "resolved", "feedback_ids": [identifier]}),
            ):
                self.assertEqual(owner.put(url, json=payload, headers=headers).status_code, 403)
            personal = owner.get(f"/api/feedback/{identifier}").json
            self.assertEqual(personal["access"], {"scope": "own", "can_manage": False})
            self.assertEqual(personal["status"], "new")

    def test_admin_drawer_keeps_detail_when_handling_is_unreadable(self):
        admin = self.app.test_client()
        self._login(admin, "config-admin", "test-secret")
        identifier = self._submit(admin, machine="PC-DRAWER", message="issue").json["feedbackId"]
        directory = next((self.storage / "Feedback").glob(f"*/{identifier}"))
        state = directory / ".admin.json"
        state.write_text('{"status":"in_progress","handling":', encoding="utf-8")
        base = f"/api/admin/feedback/{identifier}"
        handling = admin.get(f"{base}/handling")
        self.assertEqual(handling.status_code, 500)
        response = admin.get(f"{base}/drawer")
        self.assertEqual(response.status_code, 200)
        self.assertFalse(response.json["state_valid"])
        self.assertEqual(response.json["message"], "issue")
        self.assertEqual(response.json["attachments"][0]["name"], "diagnostics.zip")
        self.assertEqual(response.json["handling"], handling.json)

        stat = Path.stat

        def stat_without_access(path, *args, **kwargs):
            if path == state:
                raise PermissionError("fixture sidecar is unavailable")
            return stat(path, *args, **kwargs)

        with mock.patch.object(Path, "stat", autospec=True, side_effect=stat_without_access):
            response = admin.get(f"{base}/drawer")
        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.json["handling"], handling.json)

    def test_bulk_requires_manage_csrf_and_audits_only_actual_changes(self):
        admin = self.app.test_client()
        login = self._login(admin, "config-admin", "test-secret")
        identifiers = [self._submit(admin, machine="PC-ADMIN", message=f"issue {i}").get_json()["feedbackId"] for i in range(3)]
        payload = {"feedback_ids": identifiers[:2] + ["missing"], "status": "resolved"}
        anonymous = self.app.test_client()
        selection = "/api/feedback?view=selection&status=open&machine=pc-admin"
        self.assertEqual(anonymous.get(selection).status_code, 401)
        self.assertEqual(set(admin.get(selection).json["feedback_ids"]), set(identifiers))
        self.assertEqual(anonymous.put("/api/admin/feedback/status", json=payload).status_code, 401)
        reader = self.app.test_client()
        self._login(reader, "sdk-developer", "developer password 789")
        self.assertEqual(reader.get(selection).status_code, 403)
        self.assertEqual(reader.put("/api/admin/feedback/status", json=payload).status_code, 403)
        key = create_api_key(self.cache, name="read-only", scopes="feedback:read", created_by="test")
        self.assertEqual(anonymous.put("/api/admin/feedback/status", json=payload,
                                      headers={"Authorization": f"Bearer {key['key']}"}).status_code, 403)
        headers = {"Origin": "http://localhost", "X-ColorVision-Web": "1"}
        self.assertEqual(admin.put("/api/admin/feedback/status", json=payload, headers=headers).status_code, 403)
        headers["X-CSRF-Token"] = login["csrf_token"]
        result = admin.put("/api/admin/feedback/status", json=payload, headers=headers)
        self.assertEqual(result.status_code, 200)
        self.assertEqual((result.get_json()["changed"], result.get_json()["failed"]), (2, 1))
        again = admin.put("/api/admin/feedback/status", json=payload, headers=headers).get_json()
        self.assertEqual((again["changed"], again["unchanged"]), (0, 2))
        self.assertEqual(admin.get(f"/api/feedback/{identifiers[2]}").get_json()["status"], "new")
        self.assertEqual(admin.get(selection).json, {"feedback_ids": [identifiers[2]], "total": 1})
        db = self.cache.get_db()
        try:
            self.assertEqual(db.execute("SELECT COUNT(*) FROM audit_log WHERE action = 'feedback_status_update'").fetchone()[0], 2)
        finally:
            db.close()


if __name__ == "__main__":
    unittest.main()
