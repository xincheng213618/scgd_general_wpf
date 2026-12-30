"""Isolated end-to-end contracts for operator profiles and version impact previews."""

import json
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
from services.app_latest_version_cache import read_plugin_latest_versions
from services.app_publication import set_published_app_version
from services.auth_policy import AuthPolicy
from services.csrf_protection import register_csrf_protection
from services.feedback_admin import FeedbackInventoryIndex
from services.marketplace_api import MarketplacePackageService
from services.permission_service import replace_role_permissions
from services.plugin_index import refresh_all_plugin_index, refresh_plugin_index
from services.plugin_publication_recovery import PluginPublicationJournal


ROOT = "/api/admin/workstations"
DEVICE = "a" * 64
OTHER = "b" * 64
PROFILE = {"customer": "北区", "project": "光学", "name": "A01", "deviceId": None, "notes": "工位内部备注"}
BASE = {
    "revision": 1, "acceptedOn": "2026-12-12", "appVersion": "1.4.18.9",
    "components": [{"kind": "project", "id": "SampleBundle", "version": "1.0.7"}],
    "templates": ["White-A"], "notes": "现场验收备注",
}


class WorkstationTests(unittest.TestCase):
    def setUp(self):
        stack = ExitStack()
        self.addCleanup(stack.close)
        self.storage = Path(stack.enter_context(tempfile.TemporaryDirectory())).resolve()
        self.cache = CacheManager(self.storage / "test.db")
        self.cache.init_db()
        self.inventory = FeedbackInventoryIndex()
        app = Flask(__name__)
        app.config.update(TESTING=True, SECRET_KEY="isolated-workstations")
        ctx = SimpleNamespace(
            cache=self.cache, request_context_factory=current_request_context,
            auth_policy=AuthPolicy(self.cache, lambda: ("", "")),
            storage_getter=lambda: self.storage, feedback_inventory=self.inventory,
        )
        stack.enter_context(patch.object(admin_api, "_ctx", admin_api._ctx))
        register_csrf_protection(app)
        admin_api.register_admin_api_routes(app, ctx)
        self.client = app.test_client()
        with self.client.session_transaction() as session:
            session.update(username="operator", role="admin", authenticated=True)
        self.other = app.test_client()

    def get(self, path="", **params):
        response = self.client.get(ROOT + path, query_string=params)
        self.assertEqual(200, response.status_code, response.json)
        self.assertEqual("no-store", response.headers["Cache-Control"])
        return response.json

    def create(self, **changes):
        response = self.client.post(ROOT, json={**PROFILE, **changes})
        self.assertEqual(201, response.status_code, response.json)
        return "/" + response.json["id"]

    def accept(self, path, **changes):
        response = self.client.post(ROOT + path + "/baselines", json={**BASE, **changes})
        self.assertEqual(201, response.status_code, response.json)
        return response.json

    def seed_devices(self):
        with closing(self.cache.get_db()) as db, db:
            db.executemany("""
                INSERT INTO update_request_log (device_id, requested_at, day, machine_name, component_type,
                    request_kind, client_version, status, report_ip)
                VALUES (?, ?, '2026-12-15', 'SAME-PC', 'app', 'check', ?, ?, '192.0.2.1')
            """, [
                (DEVICE, "2026-12-15T00:00:00Z", "1.4.18.8", 304),
                (OTHER, "2026-12-15T00:01:00Z", "1.4.18.9", 200),
                (DEVICE, "2026-12-15T00:02:00Z", "1.4.18.11", 500),
            ])
            db.execute("""
                INSERT INTO update_history VALUES (?, 'download', 'SAME-PC', 'app', 'ColorVision',
                    '1.4.18.8', '1.4.18.12', '2026-12-15T00:03:00Z')
            """, (DEVICE,))
            components = [{"componentType": "plugin", "componentId": "SampleBundle", "toVersion": "1.0.8"}]
            db.execute("""
                INSERT INTO update_install_history (device_id, operation_id, machine_name, completed_at, components_json)
                VALUES (?, 'installed', 'SAME-PC', '2026-12-15T00:01:00Z', ?)
            """, (DEVICE, json.dumps(components)))

    def catalog(self):
        set_published_app_version(self.cache, self.storage, "1.4.18.99")
        folder = self.storage / "Plugins" / "SampleBundle"
        old = self.storage / "History" / "Plugins" / "SampleBundle"
        for path in (folder, old):
            path.mkdir(parents=True)
        (folder / "LATEST_RELEASE").write_text("1.0.12", encoding="utf-8")
        (folder / "manifest.json").write_text('{"id":"SampleBundle", "requires":"1.4.18.10"}', encoding="utf-8")
        for parent, version, requirement in (
            (folder, "1.0.12", "1.4.18.99"), (old, "1.0.9", "1.4.18.8"), (old, "1.0.7", ""),
        ):
            with zipfile.ZipFile(parent / f"SampleBundle-{version}.cvxp", "w") as archive:
                archive.writestr("SampleBundle/manifest.json", json.dumps({"requires": requirement}))
        self.assertEqual([], refresh_all_plugin_index(self.cache, self.storage)["errors"])

    def test_permission_intersection_account_boundary_and_browser_csrf(self):
        for path in ("", "/impact", "/catalog"):
            self.assertEqual(401, self.other.get(ROOT + path).status_code)
        with self.other.session_transaction() as session:
            session.update(username="reader", user_id=9, role="developer", user_authenticated=True)
        for grants in (["feedback:manage"], ["updates:history:read"]):
            replace_role_permissions(self.cache, "developer", grants)
            for path in ("", "/impact", "/catalog"):
                self.assertEqual(403, self.other.get(ROOT + path).status_code)
        replace_role_permissions(self.cache, "developer", ["updates:history:read", "feedback:read"])
        self.assertEqual(200, self.other.get(ROOT).status_code)
        self.assertEqual(403, self.other.post(ROOT, json=PROFILE).status_code)
        replace_role_permissions(self.cache, "user", ["updates:history:read", "feedback:manage"])
        with self.other.session_transaction() as session:
            session["role"] = "user"
        self.assertEqual(403, self.other.get(ROOT).status_code)
        self.assertEqual(403, self.other.post(ROOT, json=PROFILE).status_code)
        browser = self.client.post(ROOT, json=PROFILE, headers={"Origin": "http://localhost"})
        self.assertEqual(403, browser.status_code)
        self.assertEqual(0, self.get()["total"])

    def test_unambiguous_device_bindings_observations_and_reassignment_keep_old_history(self):
        self.seed_devices()
        path = self.create(deviceId=DEVICE)
        self.assertEqual(409, self.client.post(ROOT, json={**PROFILE, "name": "B02", "deviceId": DEVICE}).status_code)
        self.assertEqual(409, self.client.post(ROOT, json={**PROFILE, "name": "a01"}).status_code)
        self.accept(path)
        detail = self.get(path)
        self.assertEqual("1.4.18.8", detail["reportedVersion"])
        self.assertEqual("1.4.18.9", detail["baseline"]["appVersion"])
        self.assertEqual("1.0.8", detail["installs"][0]["version"])
        self.assertEqual("1.0.7", detail["baseline"]["components"][0]["version"])
        self.assertEqual(DEVICE, self.get(deviceId=DEVICE)["items"][0]["deviceId"])
        self.assertEqual(0, self.get(deviceId=OTHER)["total"])
        payload = {**PROFILE, "archived": False, "revision": 2, "deviceId": OTHER}
        response = self.client.put(ROOT + path, json=payload)
        self.assertEqual(200, response.status_code)
        current = self.get(path)
        self.assertIsNone(current["baseline"])
        self.assertEqual("1.4.18.9", current["reportedVersion"])
        self.assertEqual(DEVICE, current["history"][1]["profile"]["deviceId"])
        self.assertEqual("1.4.18.9", current["history"][1]["baseline"]["appVersion"])
        self.assertEqual(409, self.client.put(ROOT + path, json=payload).status_code)

    def test_last_device_observation_keeps_its_binding_and_baseline_period_across_moves(self):
        self.seed_devices()
        with closing(self.cache.get_db()) as db, db:
            db.execute("UPDATE update_request_log SET requested_at='2020-02-02T12:00:00Z' WHERE device_id=?", (DEVICE,))
            db.execute("UPDATE update_install_history SET completed_at='2020-02-02T12:00:00Z' WHERE device_id=?", (DEVICE,))

        def at(day):
            return patch("db.repositories.workstations.now_iso", return_value=f"2020-02-{day:02}T00:00:00+00:00")

        with at(1):
            old = self.create(deviceId=DEVICE)
        self.assertEqual(self.get(old)["reportedPeriod"], "after")
        with at(3):
            self.accept(old, acceptedOn="2020-02-03")
        self.assertEqual(self.get(old)["reportedPeriod"], "before_baseline")
        self.assertEqual(self.get(old)["installs"][0]["period"], "before_baseline")
        previous = {**PROFILE, "revision": 2, "deviceId": DEVICE, "archived": True}
        with at(4):
            self.assertEqual(self.client.put(ROOT + old, json=previous).status_code, 200)
        with at(5):
            new = self.create(deviceId=DEVICE, name="B02")
        with at(6):
            self.accept(new, acceptedOn="2020-02-06")
        for item in (self.get(new), self.get()["items"][0], self.get("/impact")["items"][0]):
            self.assertEqual(item["reportedPeriod"], "before_binding")
            self.assertEqual(item["reportedVersion"], "1.4.18.8")
        self.assertEqual(self.get(new)["installs"][0]["period"], "before_binding")
        with closing(self.cache.get_db()) as db, db:
            db.execute("UPDATE update_request_log SET requested_at='2020-02-07T08:00:00+08:00' WHERE device_id=?", (DEVICE,))
            db.execute("UPDATE update_install_history SET completed_at='2020-02-07T00:00:00Z', "
                       "received_at='2020-02-06T01:00:00Z' WHERE device_id=?", (DEVICE,))
        with at(8):
            edit = {**previous, "name": "B02", "notes": "备注已更新", "archived": False}
            self.assertEqual(self.client.put(ROOT + new, json=edit).status_code, 200)
        item = self.get(new)
        self.assertEqual(item["boundAt"], "2020-02-05T00:00:00+00:00")
        self.assertEqual(item["reportedPeriod"], "after")
        self.assertEqual(item["installs"][0]["period"], "uncertain")

    def test_install_period_respects_the_seventh_fractional_digit_across_offsets(self):
        self.seed_devices()
        with patch("db.repositories.workstations.now_iso", return_value="2020-02-05T00:00:00+00:00"):
            path = self.create(deviceId=DEVICE)
        with closing(self.cache.get_db()) as db, db:
            db.execute("UPDATE update_install_history SET completed_at='2020-02-07T00:00:00.1234567Z', "
                       "received_at='2020-02-07T08:00:00.1234566+08:00' WHERE device_id=?", (DEVICE,))
        self.assertEqual("uncertain", self.get(path)["installs"][0]["period"])
        with closing(self.cache.get_db()) as db, db:
            db.execute("UPDATE update_install_history SET received_at='2020-02-07T08:00:00.1234568+08:00' "
                       "WHERE device_id=?", (DEVICE,))
        self.assertEqual("after", self.get(path)["installs"][0]["period"])

    def test_feedback_manager_can_manage_and_read_but_project_reassignment_requires_a_new_baseline(self):
        replace_role_permissions(self.cache, "developer", ["updates:history:read", "feedback:manage"])
        with self.other.session_transaction() as session:
            session.update(username="manager", user_id=4, role="developer", user_authenticated=True)
        created = self.other.post(ROOT, json=PROFILE)
        self.assertEqual(201, created.status_code)
        url = ROOT + "/" + created.json["id"]
        self.assertEqual(201, self.other.post(url + "/baselines", json=BASE).status_code)
        for path in (ROOT, url, ROOT + "/impact", ROOT + "/catalog"):
            self.assertEqual(200, self.other.get(path).status_code)
        reassigned = {**PROFILE, "revision": 2, "archived": False, "project": "项目二"}
        self.assertEqual(200, self.other.put(url, json=reassigned).status_code)
        row = self.other.get(url).json
        self.assertIsNone(row["baseline"])
        self.assertEqual("光学", row["history"][1]["profile"]["project"])
        self.assertEqual("1.4.18.9", row["history"][1]["baseline"]["appVersion"])
        self.assertEqual(0, self.other.get(ROOT + "/impact?componentId=SampleBundle").json["total"])

    def test_feedback_only_binding_and_unknown_device(self):
        folder = self.storage / "Feedback" / "machine" / "example"
        folder.mkdir(parents=True)
        (folder / "feedback.json").write_text(json.dumps({
            "feedbackId": "example", "machineName": "SAME-PC", "updateDeviceId": DEVICE,
            "createdAt": "2026-12-10T00:00:00Z", "appVersion": "1.4.18.9",
        }), encoding="utf-8")
        path = self.create(deviceId=DEVICE)
        self.assertIsNone(self.get(path)["reportedVersion"])
        self.assertEqual(400, self.client.post(ROOT, json={**PROFILE, "deviceId": OTHER}).status_code)

    def test_validated_immutable_snapshots_optimistic_writes_archive_and_audit_minimization(self):
        path = self.create()
        for payload in (
            {**BASE, "actor": "not-me"}, {**BASE, "revision": True}, {**BASE, "acceptedOn": "2026-02-30"},
            {**BASE, "appVersion": "1.2.9999999999"}, {**BASE, "components": BASE["components"] * 2},
            {**BASE, "templates": ["abc\0"]},
        ):
            self.assertEqual(400, self.client.post(ROOT + path + "/baselines", json=payload).status_code)
        self.accept(path)
        self.assertEqual(409, self.client.post(ROOT + path + "/baselines", json=BASE).status_code)
        self.accept(path, revision=2, appVersion="1.4.18.11")
        updates = {**PROFILE, "revision": 3, "archived": False, "name": "A02"}
        self.assertEqual(200, self.client.put(ROOT + path, json=updates).status_code)
        self.assertEqual(3, self.get(path)["baseline"]["revision"])
        self.assertEqual("1.4.18.9", self.get(path, page=2, pageSize=2)["history"][0]["baseline"]["appVersion"])
        self.assertEqual(200, self.client.put(ROOT + path, json={**updates, "revision": 4, "archived": True}).status_code)
        self.assertEqual(0, self.get()["total"])
        self.assertEqual(0, self.get("/impact")["total"])
        self.assertEqual(1, self.get(archived="true")["total"])
        self.assertEqual(409, self.client.post(ROOT + path + "/baselines", json={**BASE, "revision": 5}).status_code)
        self.assertEqual(200, self.client.put(ROOT + path, json={**updates, "revision": 5}).status_code)
        self.assertIsNone(self.get(path)["baseline"])
        self.assertEqual(6, self.get(path)["revision"])
        with closing(self.cache.get_read_db()) as db:
            rows = db.execute("SELECT * FROM audit_log WHERE target_type = 'workstation'").fetchall()
            self.assertEqual(6, len(rows))
            for row in rows:
                self.assertNotIn("备注", row["detail"])
                self.assertEqual("operator", row["actor_id"])

    def test_known_requirements_select_archived_fallback_and_fixed_target_without_touching_profiles(self):
        self.catalog()
        path = self.create()
        self.accept(path)
        meta = self.get("/catalog", componentId="sampleBundle")
        self.assertEqual("1.4.18.99", meta["appVersion"])
        self.assertEqual(["1.0.12", "1.0.9", "1.0.7"], [p["version"] for p in meta["component"]["packages"]])
        report = self.get("/impact", componentId="samplebundle")
        row = report["items"][0]["components"][0]
        self.assertEqual("blocked", row["status"])
        self.assertEqual("1.4.18.10", row["candidate"]["requiresVersion"])
        self.assertEqual("1.0.9", row["alternative"]["version"])
        self.assertEqual("archive", row["alternative"]["source"])
        self.assertEqual("compatible", row["recordedStatus"])
        self.assertEqual(["blocked", "upgrade", "same"], [choice["status"] for choice in row["choices"]])
        manual = self.get("/impact", hostVersion="1.4.18.10", currentVersion="1.0.7",
                          componentId="SampleBundle", targetVersion="1.0.12")
        self.assertEqual("upgrade", manual["manual"]["status"])
        self.assertEqual("upgrade", manual["items"][0]["components"][0]["status"])
        archived = self.get("/impact", hostVersion="1.4.18.8", componentId="SampleBundle", targetVersion="1.0.9")
        self.assertEqual("upgrade", archived["items"][0]["components"][0]["status"])
        self.assertEqual(2, self.get(path)["revision"])

    def test_preview_detects_divergent_copies_and_never_recommends_them_as_a_fallback(self):
        self.catalog()
        folder = self.storage / "Plugins" / "SampleBundle"
        archive = self.storage / "History" / "Plugins" / "SampleBundle"
        # The download URL resolves in Plugins first, even for a logical archive version.
        primary = folder / "SampleBundle-1.0.9.cvxp"
        with zipfile.ZipFile(primary, "w") as package:
            package.writestr("SampleBundle/manifest.json", '{"requires":"1.4.18.20"}')
        # Identical copies can serve a single URL. A different byte stream
        # for the same version cannot, even with identical effective requirements.
        (folder / "SampleBundle-1.0.7.cvxp").write_bytes((archive / "SampleBundle-1.0.7.cvxp").read_bytes())
        with zipfile.ZipFile(archive / "SampleBundle-1.0.12.cvxp", "w") as package:
            package.writestr("SampleBundle/manifest.json", json.dumps({"requires": "1.4.18.98"}))
        refresh_plugin_index(self.cache, self.storage, "SampleBundle")
        service = MarketplacePackageService(SimpleNamespace(), self.cache, SimpleNamespace(root=self.storage),
                                            max_upload_size_bytes=1024, config_getter=dict)
        self.assertEqual(primary, service.resolve_download("SampleBundle", "1.0.9"))
        options = {"componentId": "SampleBundle", "hostVersion": "2.0", "currentVersion": "1.0.7"}
        result = self.get("/impact", **options)["manual"]
        self.assertEqual("copyConflict", result["status"])
        self.assertEqual("compatible", result["recordedStatus"])
        self.assertIsNone(result["alternative"])
        self.assertEqual(["copyConflict", "copyConflict", "same"], [p["status"] for p in result["choices"]])
        explicit = self.get("/impact", **options, targetVersion="1.0.9")["manual"]
        self.assertEqual("copyConflict", explicit["candidate"]["problem"])
        self.assertEqual("1.4.18.20", explicit["candidate"]["requiresVersion"])
        with closing(self.cache.get_db()) as db, db:
            db.execute("UPDATE package_index SET file_hash='' WHERE version='1.0.7' AND relative_path LIKE 'History/%'")
        self.assertEqual("copiesPending", self.get("/impact", **options)["manual"]["recordedStatus"])

    def test_noncanonical_or_empty_packages_do_not_qualify_as_downloadable_candidates(self):
        self.catalog()
        folder = self.storage / "Plugins" / "SampleBundle"
        (folder / "2.0.cvxp").write_bytes((folder / "SampleBundle-1.0.12.cvxp").read_bytes())
        (folder / "SampleBundle-1.0.9.cvxp").write_bytes(b"")
        refresh_plugin_index(self.cache, self.storage, "SampleBundle")
        service = MarketplacePackageService(SimpleNamespace(), self.cache, SimpleNamespace(root=self.storage),
                                            max_upload_size_bytes=1024, config_getter=dict)
        self.assertIsNone(service.resolve_download("SampleBundle", "2.0"))
        self.assertEqual(0, service.resolve_download("SampleBundle", "1.0.9").stat().st_size)
        options = {"componentId": "SampleBundle", "hostVersion": "2.0", "currentVersion": "1.0.7"}
        for version in ("2.0", "1.0.9"):
            result = self.get("/impact", **options, targetVersion=version)["manual"]
            self.assertEqual("unavailable", result["status"])
            self.assertEqual("1.0.12", result["alternative"]["version"])
        self.assertEqual("unavailable", self.get("/impact", **options)["manual"]["status"])

    def test_desktop_batch_check_uses_the_exact_id_and_requires_a_newer_published_pointer(self):
        self.catalog()
        path = self.create()
        self.accept(path)
        self.assertEqual({}, read_plugin_latest_versions(self.storage, ["samplebundle"], self.cache))
        wrong_case = self.get("/impact", componentId="samplebundle", currentVersion="1.0.7", hostVersion="2.0")
        self.assertEqual("idCase", wrong_case["manual"]["batchBlock"]["reason"])
        self.assertEqual("upgrade", wrong_case["items"][0]["components"][0]["status"])
        pointer = self.storage / "Plugins" / "SampleBundle" / "LATEST_RELEASE"
        pointer.write_text("1.0.7", encoding="utf-8")
        refresh_plugin_index(self.cache, self.storage, "SampleBundle")
        self.assertEqual({"SampleBundle": "1.0.7"}, read_plugin_latest_versions(self.storage, ["SampleBundle"], self.cache))
        options = {"componentId": "SampleBundle", "hostVersion": "2.0", "currentVersion": "1.0.9"}
        result = self.get("/impact", **options)
        for row in (result["manual"], result["items"][0]["components"][0]):
            self.assertEqual("1.0.12", row["candidate"]["version"])
            self.assertEqual("manualOnly", row["status"])
            self.assertEqual("manualOnly", row["choices"][0]["status"])
            self.assertEqual({"reason": "notNewer", "latestVersion": "1.0.7"}, row["batchBlock"])
        planned = self.get("/impact", **options, planned="true", targetVersion="2.0")["manual"]
        self.assertEqual("upgrade", planned["status"])
        self.assertNotIn("batchBlock", planned)
        with closing(self.cache.get_db()) as db, db:
            db.execute("UPDATE plugin_index SET latest_version='beta' WHERE plugin_id='SampleBundle'")
        self.assertEqual("invalidPointer", self.get("/impact", **options)["manual"]["batchBlock"]["reason"])

    def test_unverified_latest_pointer_is_labelled_separately_from_real_packages(self):
        self.catalog()
        with closing(self.cache.get_db()) as db, db:
            db.execute("UPDATE package_index SET is_deleted = 1 WHERE plugin_id = 'SampleBundle' AND version = '1.0.12'")
        options = {"componentId": "SampleBundle", "hostVersion": "2.0", "currentVersion": "1.0.9"}
        row = self.get("/impact", **options)["manual"]
        self.assertEqual("1.0.12", row["marker"]["version"])
        self.assertEqual("same", row["status"])
        self.assertEqual("1.0.9", row["candidate"]["version"])
        self.assertEqual(["1.0.9", "1.0.7"], [choice["version"] for choice in row["choices"]])
        self.assertNotIn("marker", self.get("/impact", **{**options, "hostVersion": "1.4.18.8"})["manual"])

    def test_missing_metadata_is_not_an_unrestricted_host_and_missing_packages_are_not_recommended(self):
        self.catalog()
        options = {"componentId": "SampleBundle", "hostVersion": "2.0", "currentVersion": "1.0.7"}
        self.assertEqual("missing", self.get("/impact", **options, targetVersion="2.0")["manual"]["status"])
        with closing(self.cache.get_db()) as db, db:
            db.execute("UPDATE plugin_package_requirements SET file_signature = 'stale'")
        self.assertEqual("pending", self.get("/impact", **options)["manual"]["status"])
        with closing(self.cache.get_db()) as db, db:
            db.execute("UPDATE plugin_catalog_state SET storage_key='other'")
        self.assertFalse(self.get("/catalog")["catalogReady"])
        self.assertEqual("pending", self.get("/impact", **options)["manual"]["status"])

    def test_publication_in_progress_makes_committed_index_rows_ineligible(self):
        self.catalog()
        journal = PluginPublicationJournal.begin(self.cache, self.storage, "SampleBundle")
        journal.claim()
        options = {"componentId": "SampleBundle", "hostVersion": "2.0", "currentVersion": "1.0.7"}
        self.assertEqual([], self.get("/catalog", componentId="SampleBundle")["component"]["packages"])
        row = self.get("/impact", **options)["manual"]
        self.assertEqual("pending", row["status"])
        self.assertIsNone(row["candidate"])

    def test_impact_filters_before_pagination_counts_unknowns_and_allows_hypothetical_package(self):
        for name, customer, project, components in (
            ("A01", "北区", "光学", BASE["components"]),
            ("A02", "北区", "光学", []),
            ("A03", "北区", "光学", None),
            ("B01", "南区", "光学", BASE["components"]),
            ("B02", "南区", "电学", BASE["components"]),
        ):
            path = self.create(name=name, customer=customer, project=project)
            if components is not None:
                self.accept(path, components=components)
        self.assertEqual(3, len(self.get()["groups"]))
        self.assertEqual(self.get()["groups"], self.get("/catalog")["groups"])
        self.assertEqual(1, self.get(query="a01")["total"])
        options = dict(componentId="SampleBundle", targetVersion="2.1", planned="true", minimumHost="1.4.18.30")
        report = self.get("/impact", project="光学", customer="北区", **options)
        self.assertEqual((3, 2, 1), (report["scopeTotal"], report["accepted"], report["total"]))
        self.assertEqual("blocked", report["items"][0]["components"][0]["status"])
        page = self.get("/impact", page=2, pageSize=1, hostVersion="1.4.18.30", **options)
        self.assertEqual(3, page["total"])
        self.assertEqual(1, len(page["items"]))
        self.assertEqual("upgrade", page["items"][0]["components"][0]["status"])
        self.assertEqual("planned", page["items"][0]["components"][0]["candidate"]["source"])
        self.assertFalse(self.get("/catalog")["catalogReady"])
        for path in ("?deviceId=partial", "?page=1&page=2", "/impact?planned=true", "/impact?targetVersion=1.2",
                     "/impact?componentId=SampleBundle&minimumHost=1.2", "/impact?id=1", "/catalog?componentId=a/b"):
            self.assertEqual(400, self.client.get(ROOT + path).status_code)
