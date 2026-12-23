from __future__ import annotations

import codecs
import stat
import tempfile
import unittest
import zipfile
from contextlib import closing
from pathlib import Path
from types import SimpleNamespace
from unittest import mock

from flask import Flask

from db_cache import CacheManager
from routes import admin_api
from routes.request_context import current_request_context
from services.api_key_service import create_api_key
from services.auth_policy import AuthPolicy
from services.permission_service import replace_role_permissions


class FeedbackPreviewTests(unittest.TestCase):
    url = "/api/admin/feedback/example/preview"
    package = "ColorVision_Diagnostics_20261223_101112_example.zip"

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root = Path(temp.name)
        self.directory = root / "Feedback" / "MACHINE" / "example"
        self.directory.mkdir(parents=True)
        (self.directory / "feedback.json").write_text('{"feedbackId":"example","ownerUserId":42}', encoding="utf-8")
        self.cache = CacheManager(root / "test.db")
        self.cache.init_db()
        app = Flask(__name__)
        app.config.update(TESTING=True, SECRET_KEY="isolated-preview-test")
        context = SimpleNamespace(
            cache=self.cache, auth_policy=AuthPolicy(self.cache, lambda: ("test-admin", "test-only")),
            request_context_factory=current_request_context, storage_getter=lambda: root,
        )
        patch = mock.patch.object(admin_api, "_ctx", admin_api._ctx)
        patch.start()
        self.addCleanup(patch.stop)
        admin_api.register_admin_api_routes(app, context)
        self.client = app.test_client()
        self.reader = app.test_client()
        with self.reader.session_transaction() as session:
            session.update(username="reader", user_id=7, role="developer", user_authenticated=True)

    def preview(self, filename=package, entry=None):
        params = {"filename": filename}
        if entry is not None:
            params["entry"] = entry
        return self.reader.get(self.url, query_string=params)

    def test_preview_requires_full_access_even_for_the_owner_and_audits_without_content(self):
        with zipfile.ZipFile(self.directory / self.package, "w") as archive:
            archive.writestr("AppLogs/PrivatePC/20261223.txt", "sample text")
        params = {"filename": self.package, "entry": "AppLogs/PrivatePC/20261223.txt"}
        self.assertEqual(self.client.get(self.url, query_string=params).status_code, 401)
        with self.client.session_transaction() as session:
            session.update(username="owner", user_id=42, role="user", user_authenticated=True)
        self.assertEqual(self.client.get(self.url, query_string=params).status_code, 403)
        _, error = replace_role_permissions(self.cache, "user", ["feedback:read"])
        self.assertIsNone(error)
        self.assertEqual(self.client.get(self.url, query_string=params).status_code, 403)
        with self.client.session_transaction() as session:
            session.clear()

        response = self.preview(**params)
        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.headers["Cache-Control"], "no-store")
        self.assertEqual(response.headers["X-Content-Type-Options"], "nosniff")
        self.assertEqual(response.json["text"], "sample text")
        with closing(self.cache.get_db()) as db:
            rows = db.execute("SELECT actor_id, target_id, detail FROM audit_log "
                              "WHERE action = 'feedback_attachment_preview'").fetchall()
            self.assertEqual([tuple(row) for row in rows], [("reader", "example", f"attachment={self.package}; preview=member")])
        for scope, status in (("stats:read", 403), ("feedback:read", 200), ("feedback:manage", 200), ("admin:*", 200)):
            key = create_api_key(self.cache, name="isolated", scopes=scope, created_by="test")
            response = self.client.get(self.url, query_string=params, headers={"Authorization": "Bearer " + key["key"]})
            self.assertEqual(response.status_code, status, scope)

    def test_app_logs_events_and_system_info_are_text_only_and_mask_common_credentials(self):
        name = "AppLogs/AppData/20261223.txt"
        text = "启动\r\nERROR <script>alert(1)</script>\r\nAuthorization: Bearer sample\r\n密码：sample\r\n"
        with zipfile.ZipFile(self.directory / self.package, "w", compression=zipfile.ZIP_DEFLATED) as archive:
            archive.writestr("WindowsEvents/", "")
            archive.writestr(name, text.encode("utf-8-sig"))
            archive.writestr("WindowsEvents/Application.txt", "应用事件".encode("utf-16"))
            archive.writestr("SystemInfo.txt", "Name: ColorVision\nCommandLine: private\n")
            archive.writestr("MvsLogs/camera.LOG.2", "相机断开".encode("gb18030"))
        before = list(self.directory.iterdir())
        listing = self.preview().json
        self.assertEqual((listing["kind"], listing["total"], listing["truncated"]), ("archive", 4, False))
        self.assertTrue(all(row["previewable"] for row in listing["entries"]))
        result = self.preview(entry=name)
        self.assertTrue(result.is_json)
        self.assertEqual(result.json, {
            "kind": "text", "filename": self.package, "entry": name, "size_bytes": len(text.encode("utf-8-sig")),
            "encoding": "UTF-8", "range": "full", "truncated": False, "redacted_lines": 2,
            "text": "启动\r\nERROR <script>alert(1)</script>\r\n[已隐藏]\r\n[已隐藏]\r\n",
        })
        self.assertEqual(self.preview(entry="SystemInfo.txt").json["text"], "Name: ColorVision\n[已隐藏]\n")
        self.assertEqual(self.preview(entry="WindowsEvents/Application.txt").json["text"], "应用事件")
        self.assertEqual(self.preview(entry="MvsLogs/camera.LOG.2").json["text"], "相机断开")
        self.assertCountEqual(self.directory.iterdir(), before)

    def test_plain_and_compressed_logs_keep_recent_text_across_multibyte_boundaries(self):
        with zipfile.ZipFile(self.directory / self.package, "w", compression=zipfile.ZIP_DEFLATED) as archive:
            for size in (128 * 1024, 128 * 1024 + 1, 256 * 1024 + 5):
                name = f"trace-{size}.log"
                data = ("早" * (size // 3 - 8)).encode()
                data += b"x" * (size - len(data) - 9) + b"ERROR end"
                (self.directory / name).write_bytes(data)
                archive.writestr(name, data)
        for path in self.directory.glob("*.log"):
            plain = self.preview(path.name).json
            member = self.preview(entry=path.name).json
            self.assertNotIn("entry", plain)
            self.assertEqual(plain["text"], member["text"])
            self.assertTrue(plain["text"].endswith("ERROR end"))
            self.assertLessEqual(len(plain["text"].encode()), 128 * 1024)
            self.assertEqual(plain["range"], "full" if path.stat().st_size == 128 * 1024 else "tail")
            self.assertEqual(member["range"], plain["range"])
        (self.directory / "unicode.txt").write_bytes(codecs.BOM_UTF16_BE + ("开" * 80000 + "结尾").encode("utf-16-be"))
        self.assertTrue(self.preview("unicode.txt").json["text"].endswith("结尾"))

    def test_very_large_deflated_member_shows_only_a_bounded_prefix(self):
        with zipfile.ZipFile(self.directory / self.package, "w", compression=zipfile.ZIP_DEFLATED) as archive:
            with archive.open("large.txt", "w", force_zip64=True) as output:
                output.write("开始".encode("utf-8"))
                for _ in range(256):
                    output.write(b"x" * 65536)
                output.write(b"end")
        result = self.preview(entry="large.txt").json
        self.assertEqual((result["range"], result["truncated"]), ("head", True))
        self.assertEqual(len(result["text"].encode()), 128 * 1024)
        self.assertTrue(result["text"].startswith("开始"))

    def test_a_credential_label_cut_off_by_the_tail_window_still_masks_the_first_line(self):
        data = b"Password=" + b"private-value\nERROR transfer failed\n".ljust(128 * 1024, b"x")
        (self.directory / "trace.log").write_bytes(data)
        with zipfile.ZipFile(self.directory / self.package, "w", compression=zipfile.ZIP_DEFLATED) as archive:
            archive.writestr("trace.log", data)
        for result in (self.preview("trace.log").json, self.preview(entry="trace.log").json):
            self.assertEqual(result["redacted_lines"], 1)
            self.assertNotIn("private-value", result["text"])
            self.assertIn("ERROR transfer failed", result["text"])

    def test_directories_duplicates_links_and_sensitive_formats_do_not_offer_preview(self):
        blocked = ["Config/current.txt", "License/index.txt", "Database/dump.sql", "inner.zip", "trace.dmp", "env.json"]
        unsafe = ["../trace.log", "C:/trace.log", "/outside.log", "a/./b.log", ".admin.json"]
        link = zipfile.ZipInfo("symlink.log")
        link.create_system = 3
        link.external_attr = (stat.S_IFLNK | 0o777) << 16
        with zipfile.ZipFile(self.directory / self.package, "w") as archive:
            for name in blocked + unsafe:
                archive.writestr(name, "sensitive")
            archive.writestr(link, "../private")
            archive.writestr("same.txt", "first")
            with self.assertWarns(UserWarning):
                archive.writestr("same.txt", "second")
        listing = self.preview().json
        self.assertTrue(listing["truncated"])
        blocked.extend(["symlink.log", "same.txt"])
        self.assertCountEqual([item["name"] for item in listing["entries"]], blocked)
        self.assertTrue(all(not item["previewable"] and item["reason"] for item in listing["entries"]))
        for name in blocked:
            self.assertEqual(self.preview(entry=name).status_code, 415, name)
        for name in unsafe + ["x\\trace.log", "absent.log"]:
            self.assertEqual(self.preview(entry=name).status_code, 404, name)

    def test_listing_cap_prefers_logs_and_overlarge_central_directory_is_rejected(self):
        with zipfile.ZipFile(self.directory / self.package, "w") as archive:
            for i in range(1001):
                archive.writestr(f"binary/{i}.dat", b"")
            archive.writestr("update.log", "current")
        summary = self.preview().json
        self.assertEqual((summary["total"], len(summary["entries"]), summary["truncated"]), (1002, 1000, True))
        self.assertEqual(summary["entries"][0]["name"], "update.log")
        with zipfile.ZipFile(self.directory / self.package, "w") as archive:
            for i in range(17):
                item = zipfile.ZipInfo(f"file{i}.txt")
                item.comment = b"a" * 65535
                archive.writestr(item, b"")
        self.assertEqual(self.preview().status_code, 413)
        self.assertEqual(self.preview(entry="file1.txt").status_code, 413)

    def test_bad_files_and_ambiguous_requests_fail_without_returning_internal_paths(self):
        (self.directory / "trace.txt").write_bytes(b"\x00\x00binary")
        (self.directory / "settings.txt").write_text("private", encoding="utf-8")
        (self.directory / "broken.zip").write_bytes(b"not a ZIP")
        self.assertEqual(self.preview("trace.txt").status_code, 415)
        self.assertEqual(self.preview("settings.txt").status_code, 415)
        self.assertEqual(self.preview("broken.zip").status_code, 422)
        self.assertEqual(self.preview("trace.txt", entry="file.log").status_code, 400)
        for name in ("../trace.txt", "trace.txt:alternate", "feedback.json", ".admin.json", "missing.txt"):
            self.assertEqual(self.preview(name).status_code, 404, name)
        for query in ("", "filename=trace.txt&filename=second", "filename=trace.txt&entry=", "filename=trace.txt&scope=own"):
            self.assertEqual(self.reader.get(self.url + "?" + query).status_code, 400)
        path = self.directory / self.package
        with zipfile.ZipFile(path, "w") as archive:
            archive.writestr("log.txt", b"original")
        path.write_bytes(path.read_bytes().replace(b"original", b"modified"))
        self.assertEqual(self.preview().status_code, 200)  # Member data is only touched on request.
        result = self.preview(entry="log.txt")
        self.assertEqual(result.status_code, 422)
        self.assertNotIn(str(self.directory), result.json["error"])
        self.assertNotIn("modified", result.json["error"])


if __name__ == "__main__":
    unittest.main()
