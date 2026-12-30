import json
import os
import tempfile
import unittest
from concurrent.futures import ThreadPoolExecutor
from contextlib import ExitStack, closing, contextmanager
from pathlib import Path
from threading import Event
from types import SimpleNamespace
from unittest.mock import patch

from flask import Flask

from db.schema_version import CURRENT_SCHEMA_VERSION
from db_cache import CacheManager
from routes import admin_api
from routes.request_context import current_request_context
from services import restore_drills
from services.api_key_service import create_api_key
from services.auth_policy import AuthPolicy
from services.csrf_protection import register_csrf_protection


class RestoreDrillTests(unittest.TestCase):
    inventory = "/api/admin/backup/db"
    drills = inventory + "/drills"

    def setUp(self):
        stack = ExitStack()
        self.addCleanup(stack.close)
        self.root = Path(stack.enter_context(tempfile.TemporaryDirectory()))
        self.cache = CacheManager(self.root / "marketplace.db")
        self.cache.init_db()
        self.app = Flask(__name__)
        self.app.config.update(TESTING=True, SECRET_KEY="test-restore-drill")
        stack.enter_context(patch.object(admin_api, "_ctx", admin_api._ctx))
        register_csrf_protection(self.app)
        admin_api.register_admin_api_routes(self.app, SimpleNamespace(
            cache=self.cache, auth_policy=AuthPolicy(self.cache, lambda: ("unused", "unused")),
            request_context_factory=current_request_context, config_getter=lambda: {},
        ))
        self.client = self.app.test_client()
        self.headers = self.key("backups:manage")
        with closing(self.cache.get_db()) as db, db:
            db.execute("INSERT INTO cache_entry(key,value,expires_at,updated_at) VALUES('canary','must stay private',9999999999,'now')")

    def key(self, scope):
        key = create_api_key(self.cache, name="test", scopes=scope)
        return {"Authorization": "Bearer " + key["key"]}

    def snapshots(self):
        return self.client.get(self.inventory, headers=self.headers).json

    def backup(self):
        response = self.client.post(self.inventory, headers=self.headers)
        self.assertEqual(response.status_code, 200, response.json)
        return self.root / response.json["backup_name"]

    def select(self, name=None):
        file = next(row for row in self.snapshots()["backups"] if name is None or row["name"] == name)
        return {"name": file["name"], "stamp": file["stamp"]}

    def run_drill(self, selection):
        return self.client.post(self.drills, headers=self.headers, json=selection)

    def test_rehearsal_migrates_only_disposable_copy_and_keeps_a_separate_report(self):
        source = self.backup()
        with closing(CacheManager(source).get_db()) as db, db:
            db.execute("UPDATE schema_version SET value=32 WHERE key='version'")
            db.execute("DROP TABLE regression_events")
            db.execute("DROP TABLE regression_samples")
        original = source.read_bytes()
        response = self.run_drill(self.select())
        self.assertEqual(response.status_code, 200, response.json)
        report = response.json
        self.assertEqual(report["status"], "passed", report)
        self.assertEqual(report["source_version"], 32)
        self.assertEqual(report["target_version"], CURRENT_SCHEMA_VERSION)
        self.assertEqual([item["status"] for item in report["checks"]], ["passed"] * 6)
        self.assertEqual(self.snapshots()["latest_drill"], report)
        history = self.client.get(self.drills, headers=self.headers)
        self.assertEqual(history.headers["Cache-Control"], "no-store")
        self.assertEqual(history.json["items"], [report])
        self.assertNotIn(str(self.root), json.dumps(report))
        self.assertNotIn("must stay private", json.dumps(report))
        self.assertEqual(source.read_bytes(), original)
        self.assertEqual(list(self.root.glob(".cv-restore-*")), [])
        with closing(self.cache.get_read_db()) as db:
            self.assertEqual(db.execute("SELECT value FROM cache_entry WHERE key='canary'").fetchone()[0], "must stay private")
            self.assertFalse(db.execute("SELECT 1 FROM sqlite_schema WHERE name='cv_restore_write_probe'").fetchone())
            self.assertEqual(db.execute("SELECT count(*) FROM audit_log WHERE action='db_restore_drill'").fetchone()[0], 1)

    def test_corrupt_future_and_unscrubbed_snapshots_have_distinct_failures(self):
        source = self.backup()

        def failed(stage):
            data = self.run_drill(self.select()).json
            self.assertEqual(data["status"], "failed", data)
            self.assertEqual([c["stage"] for c in data["checks"] if c["status"] == "failed"], [stage])
            self.assertEqual(data["checks"][-1]["status"], "passed")
            self.assertNotIn("must stay private", json.dumps(data))
            self.assertFalse(list(self.root.glob(".cv-restore-*")))

        with closing(CacheManager(source).get_db()) as db, db:
            db.execute("DELETE FROM schema_version WHERE key='backup_security_scrub'")
        failed("privacy")
        with closing(CacheManager(source).get_db()) as db, db:
            db.execute("UPDATE schema_version SET value=? WHERE key='version'", (CURRENT_SCHEMA_VERSION + 1,))
        failed("schema")
        source.write_bytes(b"broken sqlite must stay private" * 100)
        failed("integrity")
        source.write_bytes(b"")
        failed("integrity")
        self.assertEqual(len(self.client.get(self.drills, headers=self.headers).json["items"]), 4)

    def test_migration_may_supply_older_role_tables_but_current_schema_must_be_complete(self):
        source = self.backup()
        with closing(CacheManager(source).get_db()) as db, db:
            db.execute("DROP TABLE role_permissions")
            db.execute("DROP TABLE roles")
            db.execute("DROP TABLE permissions")
            db.execute("UPDATE schema_version SET value=16 WHERE key='version'")
        migrated = self.run_drill(self.select()).json
        self.assertEqual(migrated["status"], "passed", migrated)
        with closing(CacheManager(source).get_db()) as db, db:
            db.execute("UPDATE schema_version SET value=? WHERE key='version'", (CURRENT_SCHEMA_VERSION,))
        failed = self.run_drill(self.select()).json
        self.assertEqual(failed["checks"][2]["status"], "failed")

    def test_missing_business_column_and_residual_login_rows_do_not_pass(self):
        source = self.backup()
        with closing(CacheManager(source).get_db()) as db, db:
            db.execute("INSERT INTO login_attempts VALUES ('must stay private','192.0.2.1',2,'start','end',NULL)")
        report = self.run_drill(self.select()).json
        self.assertEqual(report["checks"][3]["status"], "failed", report)
        self.assertNotIn("must stay private", json.dumps(report))
        with closing(CacheManager(source).get_db()) as db, db:
            db.execute("DELETE FROM login_attempts")
            db.execute("ALTER TABLE db_restore_drills RENAME COLUMN checks_json TO old_checks")
        report = self.run_drill(self.select()).json
        self.assertEqual(report["checks"][2]["status"], "failed", report)
        self.assertIn("db_restore_drills.checks_json", report["checks"][2]["detail"])
        self.assertEqual(report["checks"][-1]["status"], "passed")

    def test_inventory_rechecks_side_files_even_after_verified_copy(self):
        source = self.backup()
        selection = self.select()
        self.assertEqual(self.run_drill(selection).json["status"], "passed")
        source.with_name(source.name + "-journal").write_bytes(b"pending")
        fresh = self.snapshots()
        self.assertEqual(fresh["latest_drill"]["status"], "passed")
        self.assertTrue(fresh["backups"][0]["drill_blocked"])
        self.assertEqual(self.run_drill(selection).status_code, 409)

    def test_cleanup_failure_is_visible_even_if_copy_failed_first(self):
        self.backup()
        real_directory = tempfile.TemporaryDirectory

        @contextmanager
        def cleanup_error(**options):
            with real_directory(**options) as directory:
                yield directory
            raise PermissionError("must stay private")

        with patch.object(restore_drills.tempfile, "TemporaryDirectory", cleanup_error), \
                patch.object(restore_drills.shutil, "disk_usage", return_value=SimpleNamespace(free=0)):
            result = self.run_drill(self.select()).json
        self.assertEqual(result["status"], "failed")
        self.assertEqual([c["stage"] for c in result["checks"] if c["status"] == "failed"], ["copy", "cleanup"])
        self.assertIn("空间", result["checks"][0]["detail"])
        self.assertNotIn("must stay private", json.dumps(result))

    def test_selection_is_bound_to_name_and_listing_revision_and_rejects_links(self):
        source = self.backup()
        selection = self.select()
        for name in (source.name + "/../secret", "marketplace.db", str(source), "marketplace_backup_20261301_251250.db"):
            self.assertEqual(self.run_drill({**selection, "name": name}).status_code, 400)
        self.assertEqual(self.run_drill({**selection, "directory": str(self.root)}).status_code, 400)
        source.write_bytes(b"changed")
        self.assertEqual(self.run_drill(selection).status_code, 409)
        source.with_name(source.name+"-wal").write_bytes(b"pending")
        self.assertEqual(self.run_drill(self.select()).status_code, 409)
        link = self.root / "marketplace_backup_20261229_124501.db"
        os.link(self.cache.db_path, link)
        self.assertEqual(self.run_drill(self.select(link.name)).status_code, 409)
        self.assertIsNone(self.snapshots()["latest_drill"])

    def test_role_and_csrf_required_for_sensitive_operation(self):
        selection = self.select(self.backup().name)
        self.assertEqual(self.client.post(self.drills, json=selection).status_code, 401)
        reader = self.key("cache:read")
        self.assertEqual(self.client.get(self.drills, headers=reader).status_code, 403)
        self.assertEqual(self.client.post(self.drills, headers=reader, json=selection).status_code, 403)
        with self.client.session_transaction() as session:
            session.update(username="demo", role="admin", authenticated=True)
        self.assertEqual(self.client.post(self.drills, json=selection, headers={"Origin": "http://localhost"}).status_code, 403)
        self.assertIsNone(self.snapshots()["latest_drill"])

    def test_concurrent_request_cannot_start_second_drill(self):
        selection = self.select(self.backup().name)
        entered, release = Event(), Event()
        original = restore_drills._validate_database

        def block(*args):
            entered.set()
            release.wait(8)
            return original(*args)

        with patch.object(restore_drills, "_validate_database", block), ThreadPoolExecutor(1) as pool:
            first = pool.submit(self.app.test_client().post, self.drills, headers=self.headers, json=selection)
            try:
                self.assertTrue(entered.wait(5))
                self.assertEqual(self.run_drill(selection).status_code, 409)
            finally:
                release.set()
            self.assertEqual(first.result().json["status"], "passed")
        self.assertEqual(len(self.client.get(self.drills, headers=self.headers).json["items"]), 1)
