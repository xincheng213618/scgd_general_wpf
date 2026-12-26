"""Browser two-factor contracts against isolated application data."""
import base64
import io
import sqlite3
import time
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from threading import Barrier
from unittest.mock import patch
from urllib.parse import parse_qs, urlsplit

from cryptography.hazmat.primitives.hashes import SHA1
from cryptography.hazmat.primitives.twofactor.totp import TOTP

import app as portal
from services.auth_service import create_user
from services.account_security_cleanup import scrub_account_security_database
from test_contracts import ContractTestBase


class TwoFactorContracts(ContractTestBase):
    def setUp(self):
        super().setUp()
        self.name = "admin"
        self.password = "secret"
        self.now = int(time.time())
        clock = patch("services.two_factor_service.time", autospec=True)
        self.clock = clock.start()
        self.addCleanup(clock.stop)
        self.clock.time.side_effect = lambda: self.now

    def database_user(self):
        self.name = "test.account"
        self.password = "a-test-only-password"
        user, error = create_user(portal._cache, self.name, self.password, role="admin")
        self.assertIsNone(error)
        return user["id"]

    def login(self, path="/api/auth/login", *, form=False, remember=False):
        client = portal.app.test_client()
        fields = dict(username=self.name, password=self.password, next="/admin/devices?active=1", remember=remember)
        if form:
            fields["remember"] = "on" if remember else ""
            return client, client.post(path, data=fields)
        return client, client.post(path, json=fields)

    def session(self, client):
        return client.get("/api/auth/session").get_json()

    def post(self, client, path, **fields):
        return client.post(path, json=fields, headers={
            "Origin": "http://localhost", "X-CSRF-Token": self.session(client)["csrf_token"]})

    def manage(self, action, **fields):
        return self.post(self.client, "/api/account/2fa/" + action, **fields)

    def verify(self, client, code):
        return self.post(client, "/api/auth/2fa/verify", code=code, next="/other", remember=False)

    def setup_phone(self):
        response = self.manage("setup", password=self.password)
        self.assertEqual(response.status_code, 200)
        self.assertTrue(response.cache_control.no_store)
        uri = urlsplit(response.json["uri"])
        self.assertEqual((uri.scheme, uri.netloc), ("otpauth", "totp"))
        params = parse_qs(uri.query)
        self.assertEqual(params["issuer"], ["ColorVision"])
        seed = base64.b32decode(params["secret"][0])
        self.phone = TOTP(seed, 6, SHA1(), 30)
        with self.client.session_transaction() as cookie:
            self.assertNotIn(params["secret"][0], str(cookie))

    def code(self, offset=0):
        return self.phone.generate(self.now + offset).decode()

    def enroll(self):
        self.client, first = self.login(remember=True)
        self.assertEqual(first.status_code, 200)
        self.setup_phone()
        bound = self.manage("confirm", code=self.code())
        self.assertEqual(bound.status_code, 200)
        self.assertTrue(bound.cache_control.no_store)
        self.assertTrue(bound.json["enabled"])
        self.assertEqual(len(set(bound.json["recovery_codes"])), 8)
        self.assertTrue(self.session(self.client)["authenticated"])
        self.now += 30
        return bound.json["recovery_codes"]

    def test_setup_is_opt_in_requires_reauthentication_and_confirmation(self):
        self.client, resp = self.login()
        self.assertTrue(resp.json["authenticated"])
        self.assertFalse((self.root / "two-factor.key").exists())
        self.assertFalse(self.client.get("/api/account/2fa").json["enabled"])
        self.assertEqual(self.client.post("/api/account/2fa/setup", json={"password": self.password}).status_code, 403)
        self.assertEqual(self.manage("setup", password="bad").status_code, 400)
        self.setup_phone()
        self.assertEqual(self.manage("confirm", code="bad").status_code, 400)
        self.assertEqual(self.manage("cancel").status_code, 200)
        self.assertEqual(self.manage("confirm", code=self.code()).status_code, 410)
        self.setup_phone()
        self.now += 301
        self.assertEqual(self.manage("confirm", code=self.code()).status_code, 410)
        self.assertEqual(self.login()[1].status_code, 200)

    def test_legacy_login_and_json_defer_success_until_second_factor(self):
        self.database_user()
        old, _ = self.login()
        self.enroll()
        self.assertFalse(self.session(old)["authenticated"])

        def snapshot():
            with closing(portal._cache.get_read_db()) as db:
                return (db.execute("SELECT last_login_at FROM users WHERE username=?", (self.name,)).fetchone()[0],
                        db.execute("SELECT COUNT(*) FROM user_sessions").fetchone()[0],
                        db.execute("SELECT COUNT(*) FROM audit_log WHERE action='login_success'").fetchone()[0])

        before = snapshot()
        for path, form in (("/login", True), ("/login", False), ("/api/auth/login", False)):
            client, resp = self.login(path, form=form, remember=True)
            if form:
                self.assertEqual((resp.status_code, resp.location), (303, "/login?step=2fa"))
            else:
                self.assertEqual(resp.status_code, 202)
                self.assertTrue(resp.json["two_factor_required"])
                self.assertNotIn("next", resp.json)
            self.assertNotIn("Expires=", resp.headers["Set-Cookie"])
            pending = self.session(client)
            self.assertFalse(pending["authenticated"])
            self.assertTrue(pending["two_factor_required"])
            self.assertFalse(pending["permissions"])
            self.assertEqual(client.get("/api/admin/cache/status").status_code, 401)
            self.assertEqual(client.post("/api/auth/2fa/verify", json={"code": self.code()}).status_code, 403)
            self.assertEqual(self.verify(client, self.code(-30)).status_code, 400)
            self.assertEqual(snapshot(), before)
        result = self.verify(client, self.code())
        self.assertEqual(result.status_code, 200)
        self.assertEqual(result.json["next"], "/admin/devices?active=1")
        self.assertNotEqual(result.json["csrf_token"], pending["csrf_token"])
        self.assertIn("Expires=", result.headers["Set-Cookie"])
        self.assertEqual(snapshot()[1:], (before[1] + 1, before[2] + 1))

    def test_config_admin_old_cookies_revoked_and_machine_publish_still_works(self):
        old, _ = self.login()
        self.enroll()
        self.assertFalse(self.session(old)["authenticated"])
        pending, resp = self.login()
        self.assertEqual(resp.status_code, 202)
        success = self.verify(pending, self.code())
        self.assertTrue(success.json["is_config_admin"])
        self.assertNotIn("Expires=", success.headers["Set-Cookie"])
        self._refresh_plugin_catalog()
        key = self.create_admin_key(scopes="plugin:publish")
        for name, headers in (("BasicPlugin", self.basic_auth()),
                              ("BearerPlugin", {"Authorization": "Bearer " + key["key"]})):
            result = portal.app.test_client().post("/api/packages/publish", headers=headers, data={
                "PluginId": name, "Version": "1.0.0", "Name": name,
                "package": (io.BytesIO(b"test"), f"{name}-1.0.0.cvxp")})
            self.assertEqual(result.status_code, 201)
        pending, _ = self.login()
        portal.CONFIG["upload_auth"]["password"] = "rotated-test-secret"
        self.assertEqual(self.verify(pending, self.code(30)).status_code, 410)
        self.assertFalse(self.session(self.client)["authenticated"])

    def test_expiry_cancel_and_failure_limit_across_new_challenges(self):
        self.enroll()
        client, _ = self.login()
        self.now += 301
        self.assertEqual(self.verify(client, self.code()).status_code, 410)
        client, _ = self.login()
        self.assertEqual(self.post(client, "/api/auth/2fa/cancel").status_code, 200)
        self.assertEqual(self.verify(client, self.code()).status_code, 410)
        for i in range(5):
            client, _ = self.login()
            response = self.verify(client, "invalid")
            self.assertEqual(response.status_code, 429 if i == 4 else 400)
        self.assertEqual(self.login()[1].status_code, 429)
        self.now += 301
        self.assertEqual(self.verify(self.login()[0], self.code()).status_code, 200)

    def test_recovery_codes_single_use_replace_and_disable(self):
        self.database_user()
        codes = self.enroll()
        owner, pending = self.client, self.login()[0]
        self.assertEqual(self.verify(self.login()[0], codes[0]).status_code, 200)
        self.assertEqual(self.verify(self.login()[0], codes[0]).status_code, 400)
        self.assertEqual(owner.get("/api/account/2fa").json["remaining"], 7)
        self.assertEqual(self.manage("disable", password="wrong", code=codes[1]).status_code, 400)
        result = self.manage("recovery", password=self.password, code=codes[1])
        self.assertEqual(result.json["remaining"], 8)
        self.assertEqual(self.verify(pending, codes[2]).status_code, 410)
        self.assertEqual(self.verify(self.login()[0], codes[2]).status_code, 400)
        self.assertEqual(self.manage("disable", password=self.password, code="invalid").status_code, 400)
        disabled = self.manage("disable", password=self.password, code=result.json["recovery_codes"][0])
        self.assertFalse(disabled.json["enabled"])
        self.assertTrue(self.login()[1].json["authenticated"])

    def test_disabled_or_changed_user_cannot_complete_previous_challenge(self):
        uid = self.database_user()
        self.enroll()
        client, _ = self.login()
        with closing(portal._cache.get_db()) as db, db:
            db.execute("UPDATE users SET auth_version=auth_version+1, must_change_password=1 WHERE id=?", (uid,))
        self.assertEqual(self.verify(client, self.code()).status_code, 410)
        client, _ = self.login()
        self.assertEqual(self.verify(client, self.code()).json["next"], "/account?password_change=required")
        self.assertEqual(client.get("/api/account/2fa").status_code, 403)
        client, _ = self.login()
        with closing(portal._cache.get_db()) as db, db:
            db.execute("UPDATE users SET is_active=0 WHERE id=?", (uid,))
        self.assertEqual(self.verify(client, self.code(30)).status_code, 410)

    def test_same_step_cannot_open_two_sessions_in_parallel(self):
        self.database_user()
        self.enroll()
        clients = [self.login()[0], self.login()[0]]
        gate = Barrier(2)
        code = self.code()

        def attempt(client):
            gate.wait(timeout=10)
            return self.verify(client, code).status_code

        with ThreadPoolExecutor(max_workers=2) as pool:
            self.assertEqual(sorted(pool.map(attempt, clients)), [200, 400])
        self.assertEqual(sum(self.session(c)["authenticated"] for c in clients), 1)

    def test_unreadable_seed_never_downgrades_to_password_only(self):
        codes = self.enroll()
        (self.root / "two-factor.key").write_bytes(b"unavailable")
        client, resp = self.login()
        self.assertEqual(resp.status_code, 202)
        self.assertEqual(self.verify(client, self.code()).status_code, 503)
        self.assertFalse(self.session(client)["authenticated"])
        self.assertEqual(self.verify(client, codes[0]).status_code, 200)

    def test_backup_preserves_binding_but_drops_pending_login_and_invalidates_cookie(self):
        self.enroll()
        self.login()
        path = self.root / "snapshot.db"
        with closing(portal._cache.get_read_db()) as source, closing(sqlite3.connect(path)) as db:
            source.backup(db)
            self.assertEqual(db.execute("SELECT COUNT(*) FROM two_factor_challenges").fetchone()[0], 1)
            original_version = db.execute("SELECT version FROM two_factor_accounts").fetchone()[0]
        scrub_account_security_database(path)
        with closing(sqlite3.connect(path)) as db:
            self.assertEqual(db.execute("SELECT COUNT(*) FROM two_factor_challenges").fetchone()[0], 0)
            self.assertEqual(db.execute("SELECT COUNT(*) FROM two_factor_recovery").fetchone()[0], 8)
            version, enabled = db.execute("SELECT version,seed IS NOT NULL FROM two_factor_accounts").fetchone()
            self.assertNotEqual(version, original_version)
            self.assertTrue(enabled)

    def test_migration_of_unbound_account_keeps_existing_login(self):
        from db.schema_version import ensure_schema_version

        self.database_user()
        client, _ = self.login()
        with closing(portal._cache.get_db()) as db, db:
            for table in ("two_factor_challenges", "two_factor_recovery", "two_factor_accounts"):
                db.execute(f"DROP TABLE {table}")
            db.execute("UPDATE schema_version SET value=31 WHERE key='version'")
            ensure_schema_version(db)
            ensure_schema_version(db)
        self.assertTrue(self.session(client)["authenticated"])
        self.assertFalse(client.get("/api/account/2fa").json["enabled"])
        self.assertEqual(self.login()[1].status_code, 200)
