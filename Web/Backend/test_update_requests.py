from contextlib import closing
import unittest
from types import SimpleNamespace
from unittest.mock import patch
from urllib.parse import quote

from flask import request
from werkzeug.routing import Rule

import test_app_download_routes
from db.repositories.update_requests import list_update_requests
from routes.update_requests import _update_target, register_update_request_tracking
from services.access_analytics import AccessAnalyticsRecorder
from services.app_publication import set_published_app_version


class UpdateRequestTests(unittest.TestCase):
    def setUp(self):
        fixture = test_app_download_routes.AppDownloadRouteTests()
        self.addCleanup(fixture.doCleanups)
        fixture.setUp()
        self.cache = fixture.cache
        self.client = fixture.client
        self.app = fixture.app
        self.config = {"secret_key": "isolated-test-key"}
        self.recorder = AccessAnalyticsRecorder(flush_interval_seconds=0.05)
        self.addCleanup(self.recorder.close)
        register_update_request_tracking(self.app, SimpleNamespace(
            cache=self.cache, active_config=self.config, access_recorder=self.recorder, active_db_path=self.cache.db_path,
        ))
        set_published_app_version(self.cache, fixture.storage, fixture.version)

    def rows(self, **filters):
        self.assertTrue(self.recorder.flush(), self.recorder.status())
        return list_update_requests(
            self.cache.get_read_db, machine=filters.get("machine", ""), component_type="", page=1, page_size=50,
        )["items"]

    @patch("db.repositories.update_requests.lookup_update_ip_location", return_value="中国 · 北京市")
    def test_old_and_named_version_checks_and_package_requests(self, lookup):
        address = "2001:db8::42"
        env = {"REMOTE_ADDR": "2001:0DB8:0:0:0:0:0:42"}
        first = self.client.get("/api/app/latest-version", environ_base=env)
        self.assertEqual(first.json, {"version": "1.2.3.4"})
        device = "a" * 64
        name = "工位_03"
        headers = {"If-None-Match": first.headers["ETag"], "X-Update-Machine": quote(name),
                   "X-Update-Device-Id": device, "X-Client-Version": "1.0.0.7",
                   "X-Forwarded-For": "203.0.113.200"}
        self.assertEqual(self.client.get("/api/app/latest-version", headers=headers, environ_base=env).status_code, 304)
        with self.client.get("/api/app/updates/1.2.3.4/download", environ_base=env, headers={"Range": "bytes=0-0"}) as download:
            self.assertEqual(download.status_code, 206)
            self.assertEqual(len(download.data), 1)

        result = self.rows()
        self.assertEqual(len(result), 3)
        self.assertEqual([row["status"] for row in result], [206, 304, 200])
        self.assertTrue(all(row["targetVersion"] == "1.2.3.4" for row in result))
        self.assertIsNone(result[-1]["machineName"])
        self.assertIsNone(result[-1]["deviceId"])
        self.assertIsNone(result[-1]["fromVersion"])
        self.assertEqual(self.rows(machine="_")[0]["machineName"], name)
        self.assertEqual(self.rows(machine=device)[0]["fromVersion"], "1.0.0.7")
        self.assertEqual(len(self.rows(machine=result[0]["sourceHint"])), 3)
        self.assertEqual(self.rows(machine="%"), [])
        self.assertTrue(all("reportIp" not in row for row in result))
        self.assertTrue(all("reportLocation" not in row for row in result))
        lookup.assert_called_once_with(address)
        with closing(self.cache.get_read_db()) as db:
            rows = db.execute("SELECT report_ip, report_location FROM update_request_log ORDER BY id")
            self.assertEqual([tuple(row) for row in rows], [(None, None), (address, "中国 · 北京市"), (None, None)])
            self.assertEqual(db.execute("SELECT count(*) FROM update_history").fetchone()[0], 0)

    def test_disabled_collection_does_not_change_the_update_response(self):
        self.config["access_analytics_enabled"] = False
        self.assertEqual(self.client.get("/api/app/latest-version").json, {"version": "1.2.3.4"})
        self.assertEqual(self.rows(), [])

    def test_legacy_file_paths_only_recognize_update_artifacts(self):
        probes = [
            ("legacy_files", "filepath", "LATEST_RELEASE", ("app", "check", "ColorVision", None)),
            ("legacy_plugin_files", "filepath", "Example/Example-2.1.cvxp", ("plugin", "package", "Example", "2.1")),
            ("pages.download_storage_file", "relative_path", "Update/ColorVision-Update-[1.2.3.4].cvx",
             ("app", "incremental", "ColorVision", "1.2.3.4")),
            ("pages.download_storage_file", "relative_path", "Plugins/Example/PackageIcon.png", None),
            ("pages.download_storage_file", "relative_path", "Tool/private.zip", None),
        ]
        for endpoint, arg, path, expected in probes:
            with self.subTest(path=path), self.app.test_request_context("/"):
                request.url_rule = Rule("/", endpoint=endpoint)
                request.view_args = {arg: path}
                self.assertEqual(_update_target(), expected)
