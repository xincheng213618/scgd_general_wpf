import base64
import copy
import hashlib
import io
import os
import re
import sqlite3
import tempfile
import unittest
import zipfile
from contextlib import closing
from pathlib import Path
from urllib.parse import urlsplit
from unittest.mock import patch

import app as marketplace_app
from test_frontend_spa import use_spa_fixture
from services.artifact_index import refresh_release_index
from update_retention import prune_update_packages, repair_update_storage_layout


class MarketplaceAppTests(unittest.TestCase):
    def setUp(self):
        self.temp_dir = tempfile.TemporaryDirectory()
        self.root = Path(self.temp_dir.name)
        self.storage = self.root / "storage"
        (self.storage / "Plugins").mkdir(parents=True, exist_ok=True)

        self.original_storage = marketplace_app.STORAGE
        self.original_db_path = marketplace_app.DB_PATH
        self.original_config = copy.deepcopy(marketplace_app.CONFIG)
        self.original_testing = marketplace_app.app.config.get("TESTING", False)
        self.original_secret_key = marketplace_app.app.secret_key

        marketplace_app.STORAGE = self.storage
        marketplace_app.DB_PATH = self.root / "marketplace.db"
        marketplace_app.CONFIG = copy.deepcopy(marketplace_app.CONFIG)
        marketplace_app.CONFIG["storage_path"] = str(self.storage)
        marketplace_app.CONFIG["upload_auth"] = {
            "username": "tester",
            "password": "secret",
        }
        marketplace_app.CONFIG["secret_key"] = "test-secret-key"
        marketplace_app.CONFIG["debug"] = False
        marketplace_app.CONFIG["access_analytics_enabled"] = False
        marketplace_app.app.secret_key = marketplace_app.CONFIG["secret_key"]
        marketplace_app.app.config["TESTING"] = True
        marketplace_app.app.config["MAX_CONTENT_LENGTH"] = marketplace_app.MAX_UPLOAD_SIZE_BYTES
        marketplace_app.init_db()

        self.client = marketplace_app.app.test_client()

    def tearDown(self):
        marketplace_app.STORAGE = self.original_storage
        marketplace_app.DB_PATH = self.original_db_path
        marketplace_app.CONFIG = self.original_config
        marketplace_app.app.secret_key = self.original_secret_key
        marketplace_app.app.config["TESTING"] = self.original_testing
        self.temp_dir.cleanup()

    def _auth_headers(self, username: str = "tester", password: str = "secret"):
        token = base64.b64encode(f"{username}:{password}".encode("utf-8")).decode("ascii")
        return {"Authorization": f"Basic {token}"}

    def _publish_plugin_form(self, plugin_id: str, version: str, package: bytes, *, title: str):
        return self.client.post(
            "/api/packages/publish",
            headers=self._auth_headers(),
            data={
                "PluginId": plugin_id,
                "Version": version,
                "Name": title,
                "Description": f"{title} description",
                "RequiresVersion": "1.4.10.0",
                "ChangeLog": f"# {title} notes",
                "package": (io.BytesIO(package), "incoming.cvxp"),
                "icon": (io.BytesIO(title.encode("utf-8")), "PackageIcon.png"),
            },
            content_type="multipart/form-data",
        )

    def _refresh_plugin_catalog(self):
        from services.plugin_index import refresh_all_plugin_index
        result = refresh_all_plugin_index(marketplace_app._cache, self.storage)
        self.assertEqual(result["status"], "ready", result)
        self.assertEqual(result["errors"], [])

    def test_missing_frontend_asset_returns_404_instead_of_spa_html(self):
        response = self.client.get("/assets/removed-build-chunk.js")

        self.assertEqual(response.status_code, 404)
        self.assertNotIn(b'<div id="root">', response.data)

    def _create_plugin(self, plugin_id: str = "DemoPlugin", version: str = "1.0.0"):
        plugin_dir = self.storage / "Plugins" / plugin_id
        plugin_dir.mkdir(parents=True, exist_ok=True)
        (plugin_dir / "LATEST_RELEASE").write_text(version, encoding="utf-8")
        (plugin_dir / f"{plugin_id}-{version}.cvxp").write_bytes(b"demo-package")
        return plugin_dir

    def _create_plugin_archive_with_metadata(
        self,
        plugin_id: str,
        version: str,
        *,
        manifest_text: str,
        readme_text: str = "",
        changelog_text: str = "",
        icon_bytes: bytes | None = None,
    ) -> Path:
        plugin_dir = self.storage / "Plugins" / plugin_id
        plugin_dir.mkdir(parents=True, exist_ok=True)
        (plugin_dir / "LATEST_RELEASE").write_text(version, encoding="utf-8")
        archive_path = plugin_dir / f"{plugin_id}-{version}.cvxp"
        with zipfile.ZipFile(archive_path, "w", zipfile.ZIP_DEFLATED) as archive:
            root = f"{plugin_id}/"
            archive.writestr(root + "manifest.json", manifest_text)
            if readme_text:
                archive.writestr(root + "README.md", readme_text)
            if changelog_text:
                archive.writestr(root + "CHANGELOG.md", changelog_text)
            if icon_bytes is not None:
                archive.writestr(root + "PackageIcon.png", icon_bytes)
        return archive_path

    def _create_update_package(self, version: str, payload: bytes = b"update") -> Path:
        update_dir = self.storage / "Update"
        update_dir.mkdir(parents=True, exist_ok=True)
        path = update_dir / f"ColorVision-Update-[{version}].cvx"
        path.write_bytes(payload)
        return path

    def _create_changelog(self, text: str) -> Path:
        from services.changelog_publication import refresh_changelog_catalog

        path = self.storage / "CHANGELOG.md"
        path.write_text(text, encoding="utf-8", newline="")
        refresh_changelog_catalog(marketplace_app._cache, self.storage)
        return path

    def _create_app_release(
        self,
        version: str,
        *,
        in_history: bool = False,
        suffix: str = ".zip",
        payload: bytes = b"release",
        mtime: float | None = None,
    ) -> Path:
        if in_history:
            release_dir = self.storage / "History" / ".".join(version.split(".")[:2]) / ".".join(version.split(".")[:3])
            release_dir.mkdir(parents=True, exist_ok=True)
        else:
            release_dir = self.storage
        path = release_dir / f"ColorVision-{version}{suffix}"
        path.write_bytes(payload)
        if mtime is not None:
            os.utime(path, (mtime, mtime))
        return path

    def _create_android_release(self, version: str, payload: bytes = b"android-release") -> Path:
        path = self.storage / f"ColorVision-Android-{version}.apk"
        path.write_bytes(payload)
        return path

    def _upload_android_release(self, version: str, payload: bytes):
        return self.client.put(
            f"/upload/ColorVision/ColorVision-Android-{version}.apk",
            headers=self._auth_headers(), data=payload, content_type="application/octet-stream",
        )

    def _assert_android_update_unavailable(self, response):
        self.assertEqual(response.status_code, 503)
        self.assertEqual(response.headers["Cache-Control"], "no-store")
        self.assertEqual(response.headers["Retry-After"], "5")

    def test_old_upload_page_is_removed(self):
        response = self.client.get("/upload", follow_redirects=False)
        self.assertEqual(response.status_code, 404)

    def test_api_app_changelog_returns_plain_text(self):
        text = "## [1.2.3.4]\n- 更新记录"
        self._create_changelog("\r\n" + text.replace("\n", "\r\n") + "\r\n\r\n")

        with (
            patch.object(Path, "stat", side_effect=AssertionError("metadata inspected artifact storage")),
            patch.object(Path, "open", side_effect=AssertionError("metadata opened changelog file")),
            patch.object(marketplace_app._cache, "get_db", side_effect=AssertionError("metadata opened SQLite for writing")),
        ):
            response = self.client.get("/api/app/changelog")

        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.get_data(as_text=True), text)
        self.assertEqual(response.content_type, "text/plain; charset=utf-8")

    def test_changelog_routes_distinguish_uninitialized_known_absence_and_database_failure(self):
        from services.changelog_publication import refresh_changelog_catalog

        urls = ("/api/app/changelog", "/api/site/changelog?view=compact&page=1&page_size=20")
        path = self.storage / "CHANGELOG.md"
        path.write_text("## [1.2.3.4]\n- Unregistered notes", encoding="utf-8")

        def assert_unavailable():
            for url in urls:
                with self.subTest(url=url):
                    response = self.client.get(url)
                    self.assertEqual(response.status_code, 503)
                    self.assertEqual(response.headers["Cache-Control"], "no-store")
                    self.assertEqual(response.headers["Retry-After"], "5")

        with patch.object(Path, "open", side_effect=AssertionError("uninitialized metadata read the file")):
            assert_unavailable()
        path.unlink()
        refresh_changelog_catalog(marketplace_app._cache, self.storage)

        self.assertEqual(self.client.get(urls[0]).status_code, 404)
        empty = self.client.get(urls[1])
        self.assertEqual(empty.status_code, 200)
        payload = empty.get_json()
        self.assertEqual(payload["app_info"]["changelog_html"], "")
        self.assertEqual(payload["changelog_total_entries"], 0)
        self.assertEqual(payload["changelog_total_pages"], 0)
        self.assertFalse(payload["changelog_has_next"])

        with patch.object(marketplace_app._cache, "get_read_db", side_effect=sqlite3.OperationalError("fixture unavailable")):
            assert_unavailable()

    def test_changelog_upload_preserves_previous_file_and_snapshot_on_invalid_input_or_commit_failure(self):
        cache = marketplace_app._cache
        old_text = "## [1.2.3.4]\n- Existing notes"
        new_text = "## [1.2.3.5]\n- Replacement notes"
        uploaded_text = new_text.replace("\n", "\r\n").encode() + b"\r\n"
        target = self._create_changelog(old_text)
        upload_url = "/upload/ColorVision/CHANGELOG.md"

        def scoped_headers(scope):
            response = self.client.post("/api/admin/api-keys", headers=self._auth_headers(), json={
                "name": f"Changelog {scope} fixture", "scopes": scope,
            })
            return {"Authorization": f"Bearer {response.get_json()['key']}"}

        def assert_previous_snapshot():
            self.assertEqual(target.read_text(encoding="utf-8"), old_text)
            self.assertEqual(self.client.get("/api/app/changelog").get_data(as_text=True), old_text)
            html = self.client.get("/api/site/changelog?view=compact&page=1&page_size=20").get_json()
            self.assertIn("Existing notes", html["app_info"]["changelog_html"])
            self.assertNotIn("Replacement notes", html["app_info"]["changelog_html"])

        self.assertEqual(self.client.put(upload_url, data=new_text).status_code, 401)
        denied = self.client.put(upload_url, data=new_text, headers=scoped_headers("plugin:publish"))
        self.assertEqual(denied.status_code, 403)
        self.assertEqual(denied.get_json()["required"], ["release:publish"])
        release_headers = scoped_headers("release:publish")
        self.assertEqual(self.client.put(upload_url, data=b"\xff", headers=release_headers).status_code, 400)
        assert_previous_snapshot()

        with closing(cache.get_db()) as db, db:
            db.execute("""
                CREATE TRIGGER reject_changelog_section BEFORE INSERT ON app_changelog_section
                WHEN NEW.markdown LIKE '%Replacement notes%'
                BEGIN SELECT RAISE(ABORT, 'test fixture changelog commit failure'); END
            """)
        try:
            self.assertEqual(self.client.put(upload_url, data=uploaded_text, headers=release_headers).status_code, 503)
            assert_previous_snapshot()
        finally:
            with closing(cache.get_db()) as db, db:
                db.execute("DROP TRIGGER reject_changelog_section")

        self.assertEqual(self.client.put(upload_url, data=uploaded_text, headers=release_headers).status_code, 201)
        self.assertEqual(target.read_bytes(), uploaded_text)
        self.assertEqual(self.client.get("/api/app/changelog").get_data(as_text=True), new_text)
        html = self.client.get("/api/site/changelog?view=compact&page=1&page_size=20").get_json()
        self.assertIn("Replacement notes", html["app_info"]["changelog_html"])

    def test_api_app_release_download_returns_matching_installer(self):
        from services.artifact_index import refresh_release_index

        self._create_app_release("1.2.3.4", suffix=".exe", payload=b"installer", mtime=1_700_000_000)
        self._create_app_release("1.2.3.4", in_history=True, suffix=".exe", payload=b"archive", mtime=1_800_000_000)
        self._create_app_release("1.2.3.4", suffix=".zip", payload=b"zip", mtime=1_800_000_000)
        refresh_release_index(marketplace_app._cache, self.storage)

        response = self.client.get("/api/app/releases/1.2.3.4/download")

        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.get_data(), b"installer")
        self.assertEqual(response.headers["Accept-Ranges"], "bytes")
        self.assertEqual(response.headers["X-Content-Type-Options"], "nosniff")
        response.close()

    def test_api_app_incremental_download_does_not_repair_legacy_update_layout(self):
        from services.artifact_index import refresh_update_index

        legacy_dir = self.storage / "ColorVision" / "Update"
        legacy_dir.mkdir(parents=True, exist_ok=True)
        misplaced = legacy_dir / "ColorVision-Update-[2.3.4.5].cvx"
        misplaced.write_bytes(b"incremental-update")
        endpoint = "/api/app/updates/2.3.4.5/download"

        with self.client.get(endpoint) as response:
            self.assertEqual(response.status_code, 503)
        self.assertTrue(misplaced.is_file())
        self.assertFalse((self.storage / "Update" / misplaced.name).exists())

        repair_update_storage_layout(self.storage)
        refresh_update_index(marketplace_app._cache, self.storage)
        response = self.client.get(endpoint)

        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.get_data(), b"incremental-update")
        self.assertEqual(response.headers["Accept-Ranges"], "bytes")
        self.assertEqual(response.headers["X-Content-Type-Options"], "nosniff")
        self.assertTrue((self.storage / "Update" / misplaced.name).exists())
        response.close()

    def test_api_app_package_download_distinguishes_unbuilt_and_empty_scopes(self):
        from services.artifact_index import refresh_release_index, refresh_update_index

        cache = marketplace_app._cache
        for scope in ("releases", "updates"):
            cache.index_states.update(scope, status="error", finished_at="initial-attempt")
            with patch("pathlib.Path.iterdir", side_effect=AssertionError("request scanned storage")):
                with self.client.get(f"/api/app/{scope}/1.2.3.4/download") as response:
                    self.assertEqual(response.status_code, 503)
                with self.client.get(f"/api/app/{scope}/invalid/download") as response:
                    self.assertEqual(response.status_code, 400)

        refresh_release_index(cache, self.storage)
        refresh_update_index(cache, self.storage)
        # Files written outside the indexing workflow are hidden until verification.
        self._create_app_release("1.2.3.4", suffix=".exe")
        self._create_update_package("1.2.3.4")
        for scope in ("releases", "updates"):
            with patch("pathlib.Path.iterdir", side_effect=AssertionError("request scanned storage")):
                with self.client.get(f"/api/app/{scope}/1.2.3.4/download") as response:
                    self.assertEqual(response.status_code, 404)

    def test_api_app_package_range_download_is_available_before_version_promotion(self):
        cache = marketplace_app._cache
        version = "1.2.3.4"
        uploads = (
            ("releases", f"ColorVision-{version}.exe", b"installer"),
            ("updates", f"Update/ColorVision-Update-[{version}].cvx", b"update"),
        )
        for scope, relative_path, payload in uploads:
            with self.subTest(scope=scope):
                upload = self.client.put(f"/upload/ColorVision/{relative_path}", headers=self._auth_headers(), data=payload)
                self.assertEqual(upload.status_code, 201)
                self.assertFalse((self.storage / "LATEST_RELEASE").exists())
                self.assertEqual(cache.index_states.get(scope)["status"], "ready")
                endpoint = f"/api/app/{scope}/{version}/download"
                with self.client.head(endpoint) as response:
                    self.assertEqual(response.status_code, 200)
                    self.assertEqual(response.headers["Content-Length"], str(len(payload)))
                    self.assertEqual(response.get_data(), b"")
                for status in ("ready", "refreshing", "error"):
                    cache.index_states.update(scope, status=status)
                    with patch("pathlib.Path.iterdir", side_effect=AssertionError("request scanned storage")):
                        with self.client.get(endpoint, headers={"Range": "bytes=0-0"}) as response:
                            self.assertEqual(response.status_code, 206)
                            self.assertEqual(response.headers["Content-Range"], f"bytes 0-0/{len(payload)}")
                            self.assertEqual(response.get_data(), payload[:1])

    def test_api_plugins_invalid_page_returns_json_error(self):
        response = self.client.get("/api/plugins?Page=abc")
        self.assertEqual(response.status_code, 400)
        payload = response.get_json()
        self.assertIsNotNone(payload)
        self.assertEqual(payload["status"], 400)
        self.assertIn("Invalid integer parameter", payload["error"])

    def test_api_health_reports_service_liveness(self):
        response = self.client.get("/api/health")
        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertEqual(payload["status"], "ok")
        self.assertEqual(payload["service"], "ColorVision Marketplace")

    def test_site_updates_api_lists_incremental_packages(self):
        from services.artifact_index import refresh_update_index

        self._create_update_package("1.0.0.1")
        self._create_update_package("1.0.0.3")
        (self.storage / "Update" / "notes.txt").write_text("misc", encoding="utf-8")
        refresh_update_index(marketplace_app._cache, self.storage)

        response = self.client.get("/api/site/updates")
        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        versions = {item["version"] for item in payload["update_packages"]}
        other_names = {item["name"] for item in payload["other_update_items"]}
        self.assertIn("1.0.0.1", versions)
        self.assertIn("1.0.0.3", versions)
        self.assertIn("notes.txt", other_names)

    def test_site_home_api_emphasizes_filesystem_spotlight_and_archive_timeline(self):
        from services.home_overview import refresh_home_overview

        (self.storage / "History").mkdir(parents=True, exist_ok=True)
        (self.storage / "Tool").mkdir(parents=True, exist_ok=True)
        (self.storage / "Update").mkdir(parents=True, exist_ok=True)
        (self.storage / "Feedback").mkdir(parents=True, exist_ok=True)
        (self.storage / "Logs").mkdir(parents=True, exist_ok=True)
        self._create_app_release("1.2.0.1", suffix=".exe")
        self._create_app_release("1.0.0.1", in_history=True, suffix=".zip")
        refresh_release_index(marketplace_app._cache, self.storage)
        refresh_home_overview(marketplace_app._cache, self.storage)

        response = self.client.get("/api/site/home")

        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        spotlight_labels = {item["label"] for item in payload["filesystem_spotlight"]}
        self.assertIn("History 归档", spotlight_labels)
        self.assertNotIn("Feedback", spotlight_labels)
        overview_names = {item["name"] for item in payload["overview"]}
        self.assertNotIn("Feedback", overview_names)
        self.assertNotIn("Logs", overview_names)
        archive_kinds = {
            item.get("kind")
            for group in payload["app_info"]["archive_timeline_groups"]
            for item in group.get("items", [])
        }
        self.assertIn("ZIP", archive_kinds)

    def test_site_releases_api_returns_grouped_archive_timeline_with_timestamps(self):
        self._create_app_release("1.2.0.1", suffix=".exe", mtime=1_775_000_000)
        self._create_app_release("1.0.0.1", in_history=True, suffix=".zip", mtime=1_774_000_000)
        self._create_app_release("1.0.0.0", in_history=True, suffix=".rar", mtime=1_773_000_000)
        refresh_release_index(marketplace_app._cache, self.storage)

        response = self.client.get("/api/site/releases")

        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        groups = payload["archive_visible_groups"]
        self.assertTrue(any(group["branch"] == "1.0.0" for group in groups))
        kinds = {
            item["kind"]
            for group in groups
            for item in group["visible_items"]
        }
        self.assertIn("ZIP", kinds)
        self.assertIn("RAR", kinds)
        modified_values = [
            item["modified_display"]
            for group in groups
            for item in group["visible_items"]
        ]
        self.assertTrue(any(re.match(r"2026-0[34]-\d{2} \d{2}:\d{2}", value) for value in modified_values))

    def test_android_update_manifest_selects_latest_release_and_publishes_integrity(self):
        payload_bytes = b"synthetic APK fixture"
        self.assertEqual(self._upload_android_release("2.9", b"older").status_code, 201)
        self.assertEqual(self._upload_android_release("2.10", payload_bytes).status_code, 201)
        self._create_android_release("9.0", b"unregistered")

        with (
            patch.object(Path, "stat", side_effect=AssertionError("metadata stat inspected release storage")),
            patch.object(Path, "open", side_effect=AssertionError("metadata opened a release file")),
            patch.object(os, "scandir", side_effect=AssertionError("metadata scanned release storage")),
            patch.object(marketplace_app._cache, "get_db", side_effect=AssertionError("metadata wrote SQLite")),
        ):
            response = self.client.get("/api/android/update")

        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.mimetype, "application/json")
        self.assertEqual(response.headers["Cache-Control"], "public, max-age=60")
        payload = response.get_json()
        self.assertEqual(payload["schemaVersion"], 1)
        self.assertTrue(payload["available"])
        self.assertEqual(
            payload["release"],
            {
                "version": "2.10",
                "filename": "ColorVision-Android-2.10.apk",
                "size": len(payload_bytes),
                "sha256": hashlib.sha256(payload_bytes).hexdigest(),
                "downloadUrl": "/api/android/update/2.10/download",
            },
        )
        self.assertEqual(self.client.get("/api/android/update/9.0/download").status_code, 404)

    def test_android_update_manifest_is_empty_without_current_apk(self):
        self._assert_android_update_unavailable(self.client.get("/api/android/update"))
        self._assert_android_update_unavailable(self.client.get("/api/android/update/2.10/download"))
        archive = self.storage / "History" / "2.10" / "ColorVision-Android-2.10.apk"
        archive.parent.mkdir(parents=True)
        archive.write_bytes(b"archived APK")
        self.assertEqual(refresh_release_index(marketplace_app._cache, self.storage)["indexed_count"], 1)
        response = self.client.get("/api/android/update")

        self.assertEqual(response.status_code, 200)
        self.assertEqual(
            response.get_json(),
            {"schemaVersion": 1, "available": False, "release": None},
        )
        self.assertEqual(self.client.get("/api/android/update/2.10/download").status_code, 404)

    def test_android_update_legacy_catalog_requires_explicit_hash_backfill(self):
        from runtime_health import prepare_public_catalogs

        expected = b"preexisting APK fixture"
        self._create_android_release("2.10", expected)
        cache = marketplace_app._cache
        self.assertEqual(refresh_release_index(cache, self.storage)["indexed_count"], 1)
        with closing(cache.get_db()) as db, db:
            db.execute("DROP TABLE android_release_integrity")
        cache.init_db()

        with (
            patch.object(Path, "stat", side_effect=AssertionError("legacy metadata probed APK")),
            patch.object(Path, "open", side_effect=AssertionError("legacy metadata hashed APK")),
            patch.object(marketplace_app._cache, "get_db", side_effect=AssertionError("legacy metadata wrote SQLite")),
        ):
            self._assert_android_update_unavailable(self.client.get("/api/android/update"))

        with self.client.get("/api/android/update/2.10/download") as download:
            self.assertEqual(download.status_code, 200)
            self.assertEqual(download.data, expected)

        self.assertTrue(prepare_public_catalogs(cache, self.storage)["ready"])
        manifest = self.client.get("/api/android/update")
        self.assertEqual(manifest.status_code, 200)
        self.assertEqual(manifest.get_json()["release"]["version"], "2.10")
        self.assertEqual(manifest.get_json()["release"]["sha256"], hashlib.sha256(expected).hexdigest())

    def test_android_update_manifest_rejects_the_selected_noncanonical_current_row(self):
        self.assertEqual(self._upload_android_release("2.9", b"older").status_code, 201)
        self.assertEqual(self._upload_android_release("2.10", b"newer").status_code, 201)
        with closing(marketplace_app._cache.get_db()) as db, db:
            db.execute("""
                UPDATE release_index SET relative_path = 'Tool/ColorVision-Android-2.10.apk'
                WHERE relative_path = 'ColorVision-Android-2.10.apk'
            """)

        response = self.client.get("/api/android/update")
        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.get_json(), {"schemaVersion": 1, "available": False, "release": None})
        self.assertEqual(self.client.get("/api/android/update/2.10/download").status_code, 404)

    def test_android_update_download_serves_only_named_current_apk(self):
        expected = b"synthetic APK payload"
        self.assertEqual(self._upload_android_release("2.10", expected).status_code, 201)
        apk = self.storage / "ColorVision-Android-2.10.apk"
        url = "/api/android/update/2.10/download"

        with self.client.get(url) as response:
            self.assertEqual(response.status_code, 200)
            self.assertEqual(response.data, expected)
            self.assertEqual(response.mimetype, "application/vnd.android.package-archive")
            self.assertEqual(response.headers["X-Content-Type-Options"], "nosniff")
            self.assertEqual(response.headers["Accept-Ranges"], "bytes")
            self.assertEqual(response.headers["Cache-Control"], "public, max-age=300")
        with self.client.head(url) as response:
            self.assertEqual(response.status_code, 200)
            self.assertEqual(response.data, b"")
            self.assertEqual(int(response.headers["Content-Length"]), len(expected))
        with self.client.get(url, headers={"Range": "bytes=2-6"}) as response:
            self.assertEqual(response.status_code, 206)
            self.assertEqual(response.headers["Content-Range"], f"bytes 2-6/{len(expected)}")
            self.assertEqual(response.data, expected[2:7])
        apk.write_bytes(b"different generation")
        self._assert_android_update_unavailable(self.client.get(url))
        manifest = self.client.get("/api/android/update").get_json()
        self.assertEqual(manifest["release"]["sha256"], hashlib.sha256(expected).hexdigest())
        apk.unlink()
        self.assertEqual(self.client.get(url).status_code, 404)
        self.assertEqual(self.client.get("/api/android/update/2.11/download").status_code, 404)
        self.assertEqual(self.client.get("/api/android/update/not-a-version/download").status_code, 400)

    def test_android_upload_uses_release_scope_and_only_acknowledges_committed_hash(self):
        url = "/upload/ColorVision/ColorVision-Android-2.11.apk"
        old = b"published APK"
        new = b"next APK"
        self.assertEqual(self._upload_android_release("2.10", old).status_code, 201)
        self.assertEqual(self.client.put(url, data=new).status_code, 401)

        def key_headers(scope):
            response = self.client.post("/api/admin/api-keys", headers=self._auth_headers(), json={
                "name": f"Android {scope} fixture", "scopes": scope,
            })
            return {"Authorization": f"Bearer {response.get_json()['key']}"}

        denied = self.client.put(url, data=new, headers=key_headers("plugin:publish"))
        self.assertEqual(denied.status_code, 403)
        self.assertEqual(denied.get_json()["required"], ["release:publish"])
        self.assertFalse((self.storage / "ColorVision-Android-2.11.apk").exists())

        release_headers = key_headers("release:publish")
        cache = marketplace_app._cache
        with closing(cache.get_db()) as db, db:
            db.execute("""
                CREATE TRIGGER reject_next_android_integrity BEFORE INSERT ON android_release_integrity
                WHEN NEW.relative_path = 'ColorVision-Android-2.11.apk'
                BEGIN SELECT RAISE(ABORT, 'test fixture Android commit failure'); END
            """)
        try:
            failed = self.client.put(url, data=new, headers=release_headers)
            self.assertEqual(failed.status_code, 503)
            manifest = self.client.get("/api/android/update").get_json()
            self.assertEqual(manifest["release"]["version"], "2.10")
            self.assertEqual(manifest["release"]["sha256"], hashlib.sha256(old).hexdigest())
            self.assertEqual(self.client.get("/api/android/update/2.11/download").status_code, 404)
        finally:
            with closing(cache.get_db()) as db, db:
                db.execute("DROP TRIGGER reject_next_android_integrity")

        self.assertEqual(self.client.put(url, data=new, headers=release_headers).status_code, 201)
        manifest = self.client.get("/api/android/update").get_json()
        self.assertEqual(manifest["release"]["version"], "2.11")
        self.assertEqual(manifest["release"]["sha256"], hashlib.sha256(new).hexdigest())

    def test_site_releases_api_supports_archive_filters(self):
        self._create_app_release("1.2.0.1", suffix=".exe", mtime=1_775_000_000)
        self._create_app_release("1.1.0.1", in_history=True, suffix=".zip", mtime=1_774_000_000)
        self._create_app_release("1.0.0.1", in_history=True, suffix=".exe", mtime=1_773_000_000)
        refresh_release_index(marketplace_app._cache, self.storage)

        response = self.client.get("/api/site/releases?major_minor=1.1&branch=1.1.0&kind=ZIP&era=archive")

        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertEqual(payload["archive_visible_item_count"], 1)
        self.assertEqual(payload["archive_visible_groups"][0]["branch"], "1.1.0")
        self.assertEqual(payload["archive_visible_groups"][0]["visible_items"][0]["kind"], "ZIP")
        self.assertTrue(payload["archive_visible_groups"][0]["is_expanded"])
        self.assertTrue(payload["release_filters"]["has_filters"])

    def test_site_releases_api_defaults_to_first_stage_expanded(self):
        self._create_app_release("1.2.0.1", suffix=".exe", mtime=1_775_000_000)
        self._create_app_release("1.1.0.1", in_history=True, suffix=".zip", mtime=1_774_000_000)
        self._create_app_release("1.0.0.1", in_history=True, suffix=".exe", mtime=1_773_000_000)
        refresh_release_index(marketplace_app._cache, self.storage)

        response = self.client.get("/api/site/releases")

        self.assertEqual(response.status_code, 200)
        groups = response.get_json()["archive_visible_groups"]
        self.assertEqual(sum(1 for group in groups if group["is_expanded"]), 1)

    def test_site_home_api_returns_recent_change_dashboard(self):
        from services.home_overview import refresh_home_overview

        (self.storage / "History").mkdir(parents=True, exist_ok=True)
        self._create_app_release("1.2.0.1", suffix=".exe", mtime=1_775_000_000)
        self._create_app_release("1.1.0.1", in_history=True, suffix=".zip", mtime=1_774_000_000)
        refresh_release_index(marketplace_app._cache, self.storage)
        refresh_home_overview(marketplace_app._cache, self.storage)

        response = self.client.get("/api/site/home")

        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        titles = {item["title"] for item in payload["recent_change_dashboard"]}
        categories = {item["category"] for item in payload["recent_change_dashboard"]}
        self.assertIn("ColorVision 1.2.0.1", titles)
        self.assertIn("当前版本", categories)
        self.assertIn("目录", categories)

    def test_site_home_compact_api_returns_bounded_contract(self):
        self._create_app_release("1.2.0.1", suffix=".exe", mtime=1_775_000_000)
        self._create_app_release("1.1.0.1", in_history=True, suffix=".zip", mtime=1_774_000_000)
        refresh_release_index(marketplace_app._cache, self.storage)

        response = self.client.get("/api/site/home?view=compact")

        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertEqual(
            set(payload),
            {"app_info", "update_summary", "tool_summary", "recent_change_dashboard", "docs", "download_assistant"},
        )
        self.assertNotIn("archive_recent", payload["app_info"])
        self.assertNotIn("archive_timeline_groups", payload["app_info"])

    def test_legacy_home_reads_committed_metadata_on_first_visit_with_storage_detached(self):
        from services.artifact_index import refresh_tool_index
        from services.home_overview import refresh_home_overview
        from services.setup_download import SETUP_RELATIVE_PATH, record_download_assistant

        cache = marketplace_app._cache
        self._create_app_release("1.2.0.1", suffix=".exe")
        self._create_app_release("1.1.0.1", in_history=True, suffix=".zip")
        assistant = self.storage / SETUP_RELATIVE_PATH
        assistant.parent.mkdir(parents=True)
        assistant.write_bytes(b"fixture assistant")
        (self.storage / "Tool" / "fixture.exe").write_bytes(b"fixture tool")
        refresh_release_index(cache, self.storage)
        refresh_tool_index(cache, self.storage)
        refresh_home_overview(cache, self.storage)
        record_download_assistant(cache, self.storage, assistant.stat().st_size)
        self.storage.rename(self.root / "detached-storage")

        with (
            patch.object(Path, "iterdir", side_effect=AssertionError("Home enumerated artifacts")),
            patch.object(cache, "get_db", side_effect=AssertionError("Home opened a database writer")),
        ):
            full = self.client.get("/api/site/home")
            compact = self.client.get("/api/site/home?view=compact")
        self.assertEqual((full.status_code, compact.status_code), (200, 200))
        for response in (full, compact):
            payload = response.get_json()
            self.assertEqual(payload["app_info"]["latest_release"]["version"], "1.2.0.1")
            self.assertEqual(payload["tool_summary"]["total_items"], 2)
            self.assertEqual(payload["download_assistant"]["relative_path"], SETUP_RELATIVE_PATH)
        self.assertTrue(full.get_json()["overview_meta"]["cache_hit"])
        self.assertIn("Tool", {item["name"] for item in full.get_json()["overview"]})

    def test_unbuilt_legacy_home_returns_retryable_response_without_disk_fallback(self):
        with patch.object(Path, "iterdir", side_effect=AssertionError("Home tried to build the catalog")):
            for endpoint in ("/api/site/home", "/api/site/home?view=compact"):
                response = self.client.get(endpoint)
                self.assertEqual(response.status_code, 503)
                self.assertEqual(response.headers["Retry-After"], "5")

    def test_site_releases_compact_api_paginates_filtered_archive_items(self):
        for fix in range(21):
            self._create_app_release(f"1.1.0.{fix}", in_history=True, suffix=".zip", mtime=1_774_000_000 + fix)
        refresh_release_index(marketplace_app._cache, self.storage)

        response = self.client.get("/api/site/releases?view=compact&page=2&page_size=20&kind=ZIP")

        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertEqual(payload["archive_visible_item_count"], 21)
        self.assertEqual(payload["archive_page"], 2)
        self.assertEqual(payload["archive_page_size"], 20)
        self.assertEqual(payload["archive_total_pages"], 2)
        self.assertEqual(payload["archive_page_item_count"], 1)
        self.assertTrue(payload["archive_has_previous"])
        self.assertFalse(payload["archive_has_next"])
        self.assertTrue(payload["archive_visible_groups"])
        self.assertTrue(all("items" not in group for group in payload["archive_visible_groups"]))
        self.assertNotIn("archived_releases", payload["app_info"])

    def test_site_releases_compact_api_clamps_page_parameters(self):
        refresh_release_index(marketplace_app._cache, self.storage)
        minimum = self.client.get(
            "/api/site/releases?view=compact&page=0&page_size=1&android_page=0&android_page_size=1"
        ).get_json()
        maximum = self.client.get(
            "/api/site/releases?view=compact&page_size=999&android_page_size=999"
        ).get_json()

        self.assertEqual(minimum["archive_page"], 1)
        self.assertEqual(minimum["archive_page_size"], 20)
        self.assertEqual(minimum["android_page"], 1)
        self.assertEqual(minimum["android_page_size"], 20)
        self.assertEqual(maximum["archive_page_size"], 200)
        self.assertEqual(maximum["android_page_size"], 200)

    def test_site_releases_compact_api_rejects_invalid_android_pagination(self):
        response = self.client.get(
            "/api/site/releases?view=compact&android_page=bad&android_page_size=20"
        )

        self.assertEqual(response.status_code, 400)

    def test_site_changelog_compact_api_omits_raw_changelog_and_timeline(self):
        self._create_changelog("# CHANGELOG\n\n## [1.2.0.1] 2026.03.24\n\n1.新增插件市场\n")

        response = self.client.get("/api/site/changelog?view=compact")

        self.assertEqual(response.status_code, 200)
        app_info = response.get_json()["app_info"]
        self.assertEqual(set(app_info), {"latest_version", "changelog_html"})
        self.assertIn("新增插件市场", app_info["changelog_html"])

    def test_site_changelog_compact_api_paginates_rendered_release_sections(self):
        changelog = "# CHANGELOG\n\n" + "\n".join(
            f"## [1.2.0.{fix}] 2026.03.{fix:02d}\n\n1. 版本 {fix} " + ("优化" * 200) + "\n"
            for fix in range(1, 26)
        )
        self._create_changelog(changelog)

        open_read_db = marketplace_app._cache.get_read_db
        section_row_count = 0

        def page_connection():
            db = open_read_db()

            def authorize(action, table, column, _database, _trigger):
                if action == sqlite3.SQLITE_READ and table == "app_changelog_snapshot":
                    if column in {"markdown", "full_html", "analysis_json"}:
                        return sqlite3.SQLITE_DENY
                return sqlite3.SQLITE_OK

            def observe_row(cursor, row):
                nonlocal section_row_count
                if any(column[0] == "markdown" for column in cursor.description):
                    section_row_count += 1
                return sqlite3.Row(cursor, row)

            db.set_authorizer(authorize)
            db.row_factory = observe_row
            return db

        with (
            patch.object(Path, "stat", side_effect=AssertionError("page inspected storage")),
            patch.object(Path, "open", side_effect=AssertionError("page opened storage")),
            patch.object(marketplace_app._cache, "get_db", side_effect=AssertionError("page opened SQLite for writing")),
            patch.object(marketplace_app._cache, "get_read_db", side_effect=page_connection),
        ):
            response = self.client.get("/api/site/changelog?view=compact&page=2&page_size=10")

        self.assertEqual(response.status_code, 200)
        self.assertEqual(section_row_count, 10)
        payload = response.get_json()
        html = payload["app_info"]["changelog_html"]
        self.assertNotIn("# CHANGELOG", html)
        self.assertIn("1.2.0.11", html)
        self.assertIn("1.2.0.20", html)
        self.assertNotIn("1.2.0.10", html)
        self.assertNotIn("1.2.0.21", html)
        self.assertEqual(payload["changelog_page"], 2)
        self.assertEqual(payload["changelog_page_size"], 10)
        self.assertEqual(payload["changelog_total_entries"], 25)
        self.assertEqual(payload["changelog_total_pages"], 3)
        self.assertEqual(payload["changelog_page_entry_count"], 10)
        self.assertTrue(payload["changelog_has_previous"])
        self.assertTrue(payload["changelog_has_next"])
        self.assertLess(len(response.data), 32 * 1024)

    def test_site_changelog_pagination_clamps_values_and_rejects_invalid_page(self):
        self._create_changelog("# CHANGELOG\n\n## [1.0.0.1] 2026.03.01\n\n1. 初始版本\n")

        clamped = self.client.get(
            "/api/site/changelog?view=compact&page=999&page_size=1"
        ).get_json()
        invalid = self.client.get(
            "/api/site/changelog?view=compact&page=invalid&page_size=20"
        )

        self.assertEqual(clamped["changelog_page"], 1)
        self.assertEqual(clamped["changelog_page_size"], 5)
        self.assertEqual(invalid.status_code, 400)

    def test_public_routes_serve_react_shell_without_template_content(self):
        use_spa_fixture(self, self.root)
        self._create_changelog(
            """# CHANGELOG\n\n## [1.2.0.1] 2026.03.24\n\n1.新增插件市场\n2.优化下载中心\n3.重构更新逻辑\n\n## [1.1.0.1] 2026.03.01\n\n1.修复更新逻辑\n"""
        )

        with self.client.get("/") as response:
            self.assertEqual(response.status_code, 200)
            html = response.get_data(as_text=True)
            self.assertIn('<div id="root">', html)
            self.assertNotIn("迭代过程图表", html)
            self.assertNotIn("管理登录", html)

    def test_site_changelog_api_returns_release_history_payload(self):
        self._create_changelog(
            """# CHANGELOG\n\n## [1.2.0.1] 2026.03.24\n\n1.新增插件市场\n2.优化下载中心\n3.重构更新逻辑\n\n## [1.1.0.1] 2026.03.01\n\n1.修复更新逻辑\n"""
        )
        self._create_app_release("1.2.0.1", suffix=".exe")
        self._create_app_release("1.1.0.1", in_history=True, suffix=".zip")
        self.assertFalse(refresh_release_index(marketplace_app._cache, self.storage)["errors"])

        with (
            patch.object(Path, "stat", side_effect=AssertionError("full changelog inspected storage")),
            patch.object(Path, "open", side_effect=AssertionError("full changelog opened storage")),
            patch.object(os, "scandir", side_effect=AssertionError("full changelog scanned storage")),
            patch.object(marketplace_app._cache, "get_db", side_effect=AssertionError("full changelog opened SQLite for writing")),
        ):
            response = self.client.get("/api/site/changelog")

        self.assertEqual(response.status_code, 200)
        app_info = response.get_json()["app_info"]
        self.assertIn("新增插件市场", app_info["changelog"])
        self.assertIn("新增插件市场", app_info["changelog_html"])
        self.assertEqual(app_info["release_timeline"]["current_file_count"], 1)
        self.assertEqual(app_info["release_timeline"]["history_file_count"], 1)

    def test_site_tools_api_lists_tool_directory_contents(self):
        from services.artifact_index import refresh_tool_index

        tool_dir = self.storage / "Tool"
        tool_dir.mkdir(parents=True, exist_ok=True)
        (tool_dir / "SomeInstaller.exe").write_bytes(b"tool")
        refresh_tool_index(marketplace_app._cache, self.storage)

        response = self.client.get("/api/site/tools")
        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertTrue(any(item["name"] == "SomeInstaller.exe" for item in payload["items"]))

    def test_prune_update_packages_keeps_latest_and_each_dot_one_package(self):
        keep_latest = self._create_update_package("1.1.0.4")
        keep_dot_one_a = self._create_update_package("1.0.0.1")
        self._create_update_package("1.0.0.3")
        keep_dot_one_b = self._create_update_package("1.0.1.1")
        dropped = self._create_update_package("1.0.1.5")

        result = prune_update_packages(self.storage)

        retained_names = {item["filename"] for item in result["retained"]}
        self.assertIn(keep_latest.name, retained_names)
        self.assertIn(keep_dot_one_a.name, retained_names)
        self.assertIn(keep_dot_one_b.name, retained_names)
        self.assertIn(dropped.name, result["deleted"])
        self.assertTrue(keep_latest.exists())
        self.assertFalse(dropped.exists())

    def test_staging_increment_preserves_published_and_previous_update_packages(self):
        from services.app_publication import initialize_app_publication

        latest = self.storage / "LATEST_RELEASE"
        latest.write_text("1.4.18.16", encoding="utf-8")
        initialize_app_publication(marketplace_app._cache, self.storage)
        bridge = self._create_update_package("1.4.18.1")
        self._create_update_package("1.4.18.15", b"previous update")
        self._create_update_package("1.4.18.16", b"published update")
        obsolete = self._create_update_package("1.4.18.14")
        self.assertEqual(self.client.get("/api/app/latest-version").get_json()["version"], "1.4.18.16")

        response = self.client.put(
            "/upload/ColorVision/Update/ColorVision-Update-[1.4.18.17].cvx",
            headers=self._auth_headers(),
            data=b"staged update",
        )
        self.assertEqual(response.status_code, 201)
        self.assertEqual(self.client.get("/api/app/latest-version").get_json()["version"], "1.4.18.16")
        for version, package in (
            ("1.4.18.15", b"previous update"),
            ("1.4.18.16", b"published update"),
            ("1.4.18.17", b"staged update"),
        ):
            with self.subTest(version=version), self.client.get(f"/api/app/updates/{version}/download") as download:
                self.assertEqual(download.status_code, 200)
                self.assertEqual(download.get_data(), package)
        self.assertTrue(bridge.is_file())
        self.assertFalse(obsolete.exists())

        installer = self.client.put(
            "/upload/ColorVision/ColorVision-1.4.18.17.exe",
            headers=self._auth_headers(),
            data=b"staged installer",
        )
        self.assertEqual(installer.status_code, 201)

        response = self.client.put(
            "/upload/ColorVision/LATEST_RELEASE",
            headers=self._auth_headers(),
            data=b"1.4.18.17",
        )
        self.assertEqual(response.status_code, 201)
        self.assertEqual(self.client.get("/api/app/latest-version").get_json()["version"], "1.4.18.17")

        response = self.client.put(
            "/upload/ColorVision/Update/ColorVision-Update-[1.4.18.18].cvx",
            headers=self._auth_headers(),
            data=b"next staged update",
        )
        self.assertEqual(response.status_code, 201)
        with self.client.get("/api/app/updates/1.4.18.16/download") as download:
            self.assertEqual(download.status_code, 200)
            self.assertEqual(download.get_data(), b"published update")
        self.assertFalse((self.storage / "Update" / "ColorVision-Update-[1.4.18.15].cvx").exists())

    def test_repair_update_storage_layout_moves_misplaced_files(self):
        legacy_dir = self.storage / "ColorVision" / "Update"
        legacy_dir.mkdir(parents=True, exist_ok=True)
        misplaced = legacy_dir / "ColorVision-Update-[1.2.3.4].cvx"
        misplaced.write_bytes(b"update")

        result = repair_update_storage_layout(self.storage)

        repaired = self.storage / "Update" / misplaced.name
        self.assertTrue(repaired.exists())
        self.assertFalse(misplaced.exists())
        self.assertEqual(result[0]["to"], f"Update/{misplaced.name}")

    def test_legacy_update_download_reads_old_update_layout_without_repair(self):
        legacy_dir = self.storage / "ColorVision" / "Update"
        legacy_dir.mkdir(parents=True, exist_ok=True)
        misplaced = legacy_dir / "ColorVision-Update-[1.2.3.4].cvx"
        misplaced.write_bytes(b"update")

        with patch("pathlib.Path.iterdir", side_effect=AssertionError("download scanned storage")):
            response = self.client.get(f"/D:/ColorVision/Update/{misplaced.name}")

        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.get_data(), b"update")
        response.close()
        self.assertFalse((self.storage / "Update" / misplaced.name).exists())
        self.assertTrue(misplaced.exists())

    def test_download_route_reads_old_update_layout_without_repair(self):
        legacy_dir = self.storage / "ColorVision" / "Update"
        legacy_dir.mkdir(parents=True, exist_ok=True)
        misplaced = legacy_dir / "ColorVision-Update-[2.3.4.5].cvx"
        misplaced.write_bytes(b"update-download")

        with patch("pathlib.Path.iterdir", side_effect=AssertionError("download scanned storage")):
            response = self.client.get(f"/download/Update/{misplaced.name}")

        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.get_data(), b"update-download")
        response.close()
        self.assertFalse((self.storage / "Update" / misplaced.name).exists())
        self.assertTrue(misplaced.exists())

    def test_legacy_update_download_rejects_aliases_inside_old_layout(self):
        legacy_dir = self.storage / "ColorVision" / "Update"
        legacy_dir.mkdir(parents=True, exist_ok=True)
        private = self.storage / "private.bin"
        private.write_bytes(b"private")
        misplaced = legacy_dir / "ColorVision-Update-[1.2.3.4].cvx"
        misplaced.hardlink_to(private)

        for prefix in ("/download/Update/", "/D:/ColorVision/Update/"):
            with self.subTest(prefix=prefix), self.client.get(prefix + misplaced.name) as response:
                self.assertEqual(response.status_code, 404)
        self.assertTrue(misplaced.exists())

    def test_plugin_list_endpoint_does_not_compute_package_hashes(self):
        self._create_plugin("FastPlugin", "1.0.0")
        plugin_dir = self.storage / "Plugins" / "FastPlugin"
        (plugin_dir / "manifest.json").write_text(
            '{"id":"FastPlugin","name":"Fast Plugin","description":"quick list"}',
            encoding="utf-8",
        )

        self._refresh_plugin_catalog()
        with patch("plugin_marketplace._compute_file_hash", side_effect=AssertionError("hash should not be computed")):
            api_response = self.client.get("/api/plugins")

        self.assertEqual(api_response.status_code, 200)

    def test_plugin_detail_endpoint_still_returns_file_hash(self):
        self._create_plugin("HashPlugin", "1.0.0")
        plugin_dir = self.storage / "Plugins" / "HashPlugin"
        (plugin_dir / "manifest.json").write_text(
            '{"id":"HashPlugin","name":"Hash Plugin","description":"detail"}',
            encoding="utf-8",
        )

        self._refresh_plugin_catalog()
        response = self.client.get("/api/plugins/HashPlugin")

        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertTrue(payload["versions"])
        self.assertTrue(payload["versions"][0]["fileHash"])

    def test_plugin_summary_can_fallback_to_archive_manifest(self):
        self._create_plugin_archive_with_metadata(
            "ZipManifestPlugin",
            "1.0.0",
            manifest_text='{"Id":"ZipManifestPlugin","Name":"Zip Manifest Plugin","Description":"from archive","Category":"Tools"}',
        )

        self._refresh_plugin_catalog()
        response = self.client.get("/api/plugins")

        self.assertEqual(response.status_code, 200)
        items = response.get_json()["items"]
        plugin = next(item for item in items if item["pluginId"] == "ZipManifestPlugin")
        self.assertEqual(plugin["name"], "Zip Manifest Plugin")
        self.assertEqual(plugin["description"], "from archive")
        self.assertEqual(plugin["category"], "Tools")

    def test_plugin_catalog_uses_indexed_archive_summary(self):
        self._create_plugin_archive_with_metadata(
            "CachedListPlugin",
            "1.0.0",
            manifest_text='{"Id":"CachedListPlugin","Name":"Cached List Plugin","Description":"fast list"}',
        )

        self._refresh_plugin_catalog()
        first_response = self.client.get("/api/plugins")
        self.assertEqual(first_response.status_code, 200)

        with patch("services.plugin_index.build_plugin_summary_from_disk", side_effect=AssertionError("catalog should come from cache")):
            second_response = self.client.get("/api/plugins")

        self.assertEqual(second_response.status_code, 200)
        items = second_response.get_json()["items"]
        self.assertTrue(any(item["pluginId"] == "CachedListPlugin" for item in items))

    def test_plugin_catalog_skips_filesystem_signature_scan(self):
        self._create_plugin_archive_with_metadata(
            "NoSignatureScanPlugin",
            "1.0.0",
            manifest_text='{"Id":"NoSignatureScanPlugin","Name":"No Signature Scan Plugin"}',
        )

        self._refresh_plugin_catalog()
        first_response = self.client.get("/api/plugins")
        self.assertEqual(first_response.status_code, 200)

        with patch("services.plugin_index.scan_plugin_catalog", side_effect=AssertionError("catalog hit should not scan")), \
             patch("services.plugin_index.build_plugin_summary_from_disk", side_effect=AssertionError("catalog hit should not rebuild summaries")):
            second_response = self.client.get("/api/plugins")

        self.assertEqual(second_response.status_code, 200)
        items = second_response.get_json()["items"]
        self.assertTrue(any(item["pluginId"] == "NoSignatureScanPlugin" for item in items))

    def test_publish_updates_indexed_catalog_without_rebuild(self):
        self._create_plugin("SeedPlugin", "1.0.0")
        self._refresh_plugin_catalog()
        seed_response = self.client.get("/api/plugins")
        self.assertEqual(seed_response.status_code, 200)

        publish_response = self.client.post(
            "/api/packages/publish",
            headers=self._auth_headers(),
            data={
                "PluginId": "PublishedFastPlugin",
                "Version": "1.0.0",
                "Name": "Published Fast Plugin",
                "Description": "updates the cached catalog",
                "package": (io.BytesIO(b"pkg"), "PublishedFastPlugin-1.0.0.cvxp"),
            },
            content_type="multipart/form-data",
        )
        self.assertEqual(publish_response.status_code, 201)

        with patch("services.plugin_index.scan_plugin_catalog", side_effect=AssertionError("publish should update catalog cache")), \
             patch("services.plugin_index.build_plugin_summary_from_disk", side_effect=AssertionError("publish should not force catalog rebuild")):
            catalog_response = self.client.get("/api/plugins?pageSize=20")

        self.assertEqual(catalog_response.status_code, 200)
        items = catalog_response.get_json()["items"]
        self.assertTrue(any(item["pluginId"] == "PublishedFastPlugin" for item in items))

    def test_plugin_detail_can_fallback_to_archive_readme_and_changelog(self):
        archive = self._create_plugin_archive_with_metadata(
            "ZipDocPlugin",
            "1.0.0",
            manifest_text='{"id":"ZipDocPlugin","name":"Zip Doc Plugin","description":"archive detail"}',
            readme_text="# Hello from archive",
            changelog_text="## 1.0.0\n- archive changelog",
        )
        (archive.parent / "manifest.json").write_text(
            '{"id":"ZipDocPlugin","name":"Loose manifest name"}', encoding="utf-8"
        )

        self._refresh_plugin_catalog()
        response = self.client.get("/api/plugins/ZipDocPlugin")

        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertEqual(payload["name"], "Loose manifest name")
        self.assertIn("Hello from archive", payload["readme"])
        self.assertIn("archive changelog", payload["changelog"])

    def test_plugin_icon_url_can_serve_archive_icon_when_directory_icon_missing(self):
        icon_payload = b"archive-icon-bytes"
        archive_path = self._create_plugin_archive_with_metadata(
            "ArchiveIconPlugin",
            "1.0.0",
            manifest_text='{"id":"ArchiveIconPlugin","name":"Archive Icon Plugin","description":"archive icon"}',
            icon_bytes=icon_payload,
        )
        with zipfile.ZipFile(archive_path, "a") as archive:
            archive.writestr("PackageIcon.png", b"later icon")

        icon_url = "/plugins/ArchiveIconPlugin/icon"
        self.assertEqual(self.client.get(f"{icon_url}?indexed=1").status_code, 404)
        with self.client.get(icon_url) as response:
            self.assertEqual(response.status_code, 200)
            self.assertEqual(response.get_data(), icon_payload)

        self._refresh_plugin_catalog()
        list_response = self.client.get("/api/plugins")
        self.assertEqual(list_response.status_code, 200)
        list_payload = list_response.get_json()
        summary = next(item for item in list_payload["items"] if item["pluginId"] == "ArchiveIconPlugin")
        self.assertTrue(summary["iconUrl"])

        detail_response = self.client.get("/api/plugins/ArchiveIconPlugin")
        self.assertEqual(detail_response.status_code, 200)
        detail_payload = detail_response.get_json()
        self.assertTrue(detail_payload["iconUrl"])

        icon_path = urlsplit(detail_payload["iconUrl"]).path
        icon_response = self.client.get(icon_path)
        self.assertEqual(icon_response.status_code, 200)
        self.assertEqual(icon_response.get_data(), icon_payload)
        icon_response.close()

    def test_plugin_detail_returns_richer_remote_metadata(self):
        self._create_plugin_archive_with_metadata(
            "RichPlugin",
            "1.2.3",
            manifest_text=(
                '{"id":"RichPlugin","name":"Rich Plugin","description":"full detail",'
                '"author":"Copilot","category":"Tools","url":"https://example.com/rich",'
                '"requires":"2026.03"}'
            ),
            readme_text="# Rich readme",
            changelog_text="## 1.2.3\n- richer detail",
        )

        plugin_dir = self.storage / "Plugins" / "RichPlugin"
        historical = plugin_dir / "RichPlugin-1.0.0.cvxp"
        historical.write_bytes(b"old-package")

        self._refresh_plugin_catalog()
        response = self.client.get("/api/plugins/RichPlugin")

        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertEqual(payload["latestVersion"], "1.2.3")
        self.assertEqual(payload["requiresVersion"], "2026.03")
        self.assertEqual(payload["currentPackageCount"], 1)
        self.assertEqual(payload["historicalPackageCount"], 1)
        self.assertEqual(payload["url"], "https://example.com/rich")
        self.assertIn("richer detail", payload["changelog"])
        self.assertEqual(payload["versions"][0]["source"], "current")
        self.assertEqual(payload["archivedVersions"][0]["source"], "archive")
        self.assertIsNone(payload["versions"][0]["changeLog"])
        self.assertIsNone(payload["archivedVersions"][0]["changeLogHtml"])

    def test_plugin_update_view_omits_repeated_documents_but_keeps_package_metadata(self):
        self._create_plugin_archive_with_metadata(
            "CompactUpdatePlugin",
            "1.2.3",
            manifest_text=(
                '{"id":"CompactUpdatePlugin","name":"Compact Update Plugin",'
                '"requires":"1.4.12.0"}'
            ),
            readme_text="# Large readme that update checks do not need",
            changelog_text="## 1.2.3\n- compact release notes",
        )

        self._refresh_plugin_catalog()
        response = self.client.get("/api/plugins/CompactUpdatePlugin?view=update")

        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertEqual(
            set(payload),
            {
                "pluginId",
                "latestVersion",
                "requiresVersion",
                "changelog",
                "versions",
                "archivedVersions",
            },
        )
        self.assertEqual(payload["requiresVersion"], "1.4.12.0")
        self.assertIn("compact release notes", payload["changelog"])
        self.assertTrue(payload["versions"][0]["fileHash"])
        self.assertNotIn("changeLog", payload["versions"][0])
        self.assertNotIn("readme", payload)

    def test_plugin_web_detail_view_paginates_history_and_preserves_order(self):
        plugin_id = "PagedDetailPlugin"
        self._create_plugin_archive_with_metadata(
            plugin_id,
            "2.0.0",
            manifest_text=(
                '{"id":"PagedDetailPlugin","name":"Paged Detail Plugin",'
                '"description":"compact web detail","requires":"1.4.12.0"}'
            ),
            readme_text="# Paged detail readme",
            changelog_text="## 2.0.0\n- paged detail changelog",
        )
        plugin_dir = self.storage / "Plugins" / plugin_id
        for index in range(25):
            (plugin_dir / f"{plugin_id}-1.0.{index}.cvxp").write_bytes(
                f"history-{index}".encode("utf-8")
            )

        self._refresh_plugin_catalog()
        full_response = self.client.get(f"/api/plugins/{plugin_id}")
        compact_response = self.client.get(
            f"/api/plugins/{plugin_id}?view=compact&archive_page=2&archive_page_size=10"
        )
        clamped_response = self.client.get(
            f"/api/plugins/{plugin_id}?view=compact&archive_page=999&archive_page_size=10"
        )

        self.assertEqual(full_response.status_code, 200)
        self.assertEqual(compact_response.status_code, 200)
        self.assertEqual(clamped_response.status_code, 200)
        full = full_response.get_json()
        compact = compact_response.get_json()
        clamped = clamped_response.get_json()
        self.assertEqual(compact["versions"], full["versions"])
        self.assertEqual(compact["archivedVersions"], full["archivedVersions"][10:20])
        self.assertEqual(compact["historicalPackageCount"], 25)
        self.assertEqual(compact["archivedPage"], 2)
        self.assertEqual(compact["archivedPageSize"], 10)
        self.assertEqual(compact["archivedTotalPages"], 3)
        self.assertTrue(compact["archivedHasPrevious"])
        self.assertTrue(compact["archivedHasNext"])
        self.assertEqual(compact["readmeHtml"], full["readmeHtml"])
        self.assertEqual(compact["changelogHtml"], full["changelogHtml"])
        self.assertNotIn("readme", compact)
        self.assertNotIn("changelog", compact)
        self.assertLess(len(compact_response.data), len(full_response.data))
        self.assertEqual(clamped["archivedPage"], 3)
        self.assertEqual(clamped["archivedVersions"], full["archivedVersions"][20:])
        self.assertTrue(clamped["archivedHasPrevious"])
        self.assertFalse(clamped["archivedHasNext"])

    def test_plugin_detail_compact_paging_validation_does_not_change_full_contract(self):
        self._create_plugin("PagingCompatibilityPlugin", "1.0.0")

        self._refresh_plugin_catalog()
        full_response = self.client.get(
            "/api/plugins/PagingCompatibilityPlugin?archive_page_size=invalid"
        )
        compact_response = self.client.get(
            "/api/plugins/PagingCompatibilityPlugin?view=compact&archive_page_size=invalid"
        )

        self.assertEqual(full_response.status_code, 200)
        self.assertEqual(compact_response.status_code, 400)
        self.assertIn("readme", full_response.get_json())

    def test_plugin_compact_detail_requires_verification_only_for_displayed_packages(self):
        from services.plugin_package_requirements import backfill_package_requirements

        plugin_id = "PagedRequirementsPlugin"
        for index in range(7):
            self._create_plugin_archive_with_metadata(
                plugin_id, f"1.0.{index}", manifest_text='{"requires":"1.4.10.0"}',
            )
        self._create_plugin_archive_with_metadata(plugin_id, "2.0.0", manifest_text="{}")
        self._refresh_plugin_catalog()

        detail_path = f"/api/plugins/{plugin_id}"
        compact_path = f"{detail_path}?view=compact&archive_page_size=5"
        with closing(marketplace_app.get_db()) as db, db:
            deleted = db.execute(
                "DELETE FROM plugin_package_requirements WHERE relative_path = ?",
                (f"Plugins/{plugin_id}/{plugin_id}-1.0.0.cvxp",),
            )
            self.assertEqual(deleted.rowcount, 1)

        response = self.client.get(compact_path)

        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertEqual(payload["historicalPackageCount"], 7)
        self.assertEqual(payload["archivedTotalPages"], 2)
        self.assertTrue(payload["archivedHasNext"])
        self.assertEqual([item["version"] for item in payload["versions"]], ["2.0.0"])
        self.assertEqual([item["version"] for item in payload["archivedVersions"]], [f"1.0.{n}" for n in range(6, 1, -1)])
        self.assertEqual({item["requiresVersion"] for item in payload["archivedVersions"]}, {"1.4.10.0"})
        for url in (f"{compact_path}&archive_page=2", f"{compact_path}&archive_page=999", detail_path, f"{detail_path}?view=update"):
            with self.subTest(url=url):
                unavailable = self.client.get(url)
                self.assertEqual(unavailable.status_code, 503)
                self.assertEqual(unavailable.headers["Retry-After"], "5")

        self.assertEqual(backfill_package_requirements(marketplace_app._cache, self.storage), 1)
        self.assertEqual(self.client.get(f"{compact_path}&archive_page=2").status_code, 200)
        with closing(marketplace_app.get_db()) as db, db:
            deleted = db.execute(
                "DELETE FROM plugin_package_requirements WHERE relative_path = ?",
                (f"Plugins/{plugin_id}/{plugin_id}-2.0.0.cvxp",),
            )
            self.assertEqual(deleted.rowcount, 1)
        self.assertEqual(self.client.get(compact_path).status_code, 503)

    def test_plugin_detail_frontend_uses_compact_history_pagination(self):
        frontend_root = Path(__file__).resolve().parents[1] / "Frontend" / "src"
        page_source = (frontend_root / "pages" / "PluginDetailPage.tsx").read_text(
            encoding="utf-8"
        )
        service_source = (frontend_root / "services" / "site.ts").read_text(
            encoding="utf-8"
        )

        self.assertIn("archive_page", page_source)
        self.assertIn("plugin.archivedTotalPages", page_source)
        self.assertIn("view: 'compact'", service_source)
        self.assertIn("archive_page_size", service_source)

    def test_plugin_detail_uses_indexed_package_hashes(self):
        self._create_plugin_archive_with_metadata(
            "CachedHashPlugin",
            "1.2.3",
            manifest_text='{"id":"CachedHashPlugin","name":"Cached Hash Plugin","description":"hash cache"}',
        )

        history_dir = self.storage / "History" / "Plugins" / "CachedHashPlugin"
        history_dir.mkdir(parents=True, exist_ok=True)
        (history_dir / "CachedHashPlugin-1.0.0.cvxp").write_bytes(b"old-package")

        self._refresh_plugin_catalog()
        first_response = self.client.get("/api/plugins/CachedHashPlugin")
        self.assertEqual(first_response.status_code, 200)
        first_payload = first_response.get_json()
        self.assertTrue(first_payload["versions"][0]["fileHash"])

        with patch("plugin_marketplace._compute_file_hash", side_effect=AssertionError("hash should come from cache")):
            second_response = self.client.get("/api/plugins/CachedHashPlugin")

        self.assertEqual(second_response.status_code, 200)
        second_payload = second_response.get_json()
        self.assertEqual(first_payload["versions"][0]["fileHash"], second_payload["versions"][0]["fileHash"])

    def test_plugin_query_filter_and_sort_contract(self):
        alpha_dir = self._create_plugin("AlphaPlugin", "1.0.0")
        (alpha_dir / "manifest.json").write_text(
            '{"id":"AlphaPlugin","name":"Alpha Plugin","description":"alpha tools","category":"Tools"}',
            encoding="utf-8",
        )

        beta_dir = self._create_plugin("BetaPlugin", "1.0.0")
        (beta_dir / "manifest.json").write_text(
            '{"id":"BetaPlugin","name":"Beta Plugin","description":"beta tools","category":"Tools"}',
            encoding="utf-8",
        )

        gamma_dir = self._create_plugin("GammaExtension", "1.0.0")
        (gamma_dir / "manifest.json").write_text(
            '{"id":"GammaExtension","name":"Gamma Extension","description":"gamma other","category":"Other"}',
            encoding="utf-8",
        )

        self._refresh_plugin_catalog()
        api_response = self.client.get(
            "/api/plugins?Keyword=plugin&Category=Tools&SortBy=name&SortOrder=asc"
        )

        self.assertEqual(api_response.status_code, 200)
        payload = api_response.get_json()
        self.assertEqual([item["pluginId"] for item in payload["items"]], ["AlphaPlugin", "BetaPlugin"])
        self.assertEqual(payload["categories"], ["Other", "Tools"])

    def test_plugins_frontend_uses_catalog_categories_without_second_request(self):
        frontend_page = (
            Path(__file__).resolve().parents[1]
            / "Frontend"
            / "src"
            / "pages"
            / "PluginsPage.tsx"
        ).read_text(encoding="utf-8")

        self.assertRegex(frontend_page, r"\bdata\??\.categories\b")
        self.assertNotIn("getPluginCategories", frontend_page)
        self.assertRegex(frontend_page, r"sortOrder:\s*\w+\.sort === 'name' \? 'asc' : 'desc'")
        self.assertIn("pageSizeParam", frontend_page)

    def test_plugin_query_author_filter_and_paging_contract(self):
        alpha_dir = self._create_plugin("AuthorAlpha", "1.0.0")
        (alpha_dir / "manifest.json").write_text(
            '{"id":"AuthorAlpha","name":"Alice Plugin","description":"alpha tools","category":"Tools","author":"Alice"}',
            encoding="utf-8",
        )

        beta_dir = self._create_plugin("AuthorBeta", "1.0.0")
        (beta_dir / "manifest.json").write_text(
            '{"id":"AuthorBeta","name":"Bob Plugin A","description":"beta tools","category":"Tools","author":"Bob"}',
            encoding="utf-8",
        )

        gamma_dir = self._create_plugin("AuthorGamma", "1.0.0")
        (gamma_dir / "manifest.json").write_text(
            '{"id":"AuthorGamma","name":"Bob Plugin B","description":"gamma tools","category":"Tools","author":"Bob"}',
            encoding="utf-8",
        )

        self._refresh_plugin_catalog()
        api_response = self.client.get(
            "/api/plugins?Keyword=plugin&Category=Tools&Author=Bob&SortBy=name&SortOrder=asc&Page=2&PageSize=1"
        )

        self.assertEqual(api_response.status_code, 200)
        payload = api_response.get_json()
        self.assertEqual([item["pluginId"] for item in payload["items"]], ["AuthorGamma"])

    def test_api_plugins_supports_pagination(self):
        for index in range(1, 6):
            plugin_id = f"PagePlugin{index:02d}"
            plugin_dir = self._create_plugin(plugin_id, "1.0.0")
            (plugin_dir / "manifest.json").write_text(
                (
                    "{"
                    f'"id":"{plugin_id}",'
                    f'"name":"Page Plugin {index:02d}",'
                    '"description":"paged catalog"'
                    "}"
                ),
                encoding="utf-8",
            )

        self._refresh_plugin_catalog()
        response = self.client.get("/api/plugins?SortBy=name&SortOrder=asc&Page=2&PageSize=2")

        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertEqual(payload["page"], 2)
        self.assertEqual(payload["totalPages"], 3)
        self.assertEqual([item["pluginId"] for item in payload["items"]], ["PagePlugin03", "PagePlugin04"])

    def test_api_plugins_accepts_legacy_sort_aliases(self):
        plugin_dir = self._create_plugin("AliasPlugin", "1.0.0")
        (plugin_dir / "manifest.json").write_text(
            '{"id":"AliasPlugin","name":"Alias Plugin","description":"legacy sort alias"}',
            encoding="utf-8",
        )

        self._refresh_plugin_catalog()
        response = self.client.get("/api/plugins?SortBy=modifiedAt&SortOrder=desc")

        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertEqual(payload["sortBy"], "updated")
        self.assertEqual(payload["sortOrder"], "desc")
        self.assertTrue(any(item["pluginId"] == "AliasPlugin" for item in payload["items"]))

    def test_api_plugins_clamps_out_of_range_page_to_last_page(self):
        for index in range(1, 4):
            plugin_id = f"ClampPlugin{index:02d}"
            plugin_dir = self._create_plugin(plugin_id, "1.0.0")
            (plugin_dir / "manifest.json").write_text(
                (
                    "{"
                    f'"id":"{plugin_id}",'
                    f'"name":"Clamp Plugin {index:02d}",'
                    '"description":"clamp pagination"'
                    "}"
                ),
                encoding="utf-8",
            )

        self._refresh_plugin_catalog()
        response = self.client.get("/api/plugins?SortBy=name&SortOrder=asc&Page=9&PageSize=2")

        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertEqual(payload["page"], 2)
        self.assertEqual(payload["totalPages"], 2)
        self.assertEqual([item["pluginId"] for item in payload["items"]], ["ClampPlugin03"])

    def test_api_categories_returns_sorted_unique_values(self):
        first_dir = self._create_plugin("ToolsPlugin", "1.0.0")
        (first_dir / "manifest.json").write_text(
            '{"id":"ToolsPlugin","name":"Tools Plugin","category":"Tools"}',
            encoding="utf-8",
        )

        second_dir = self._create_plugin("ZooPlugin", "1.0.0")
        (second_dir / "manifest.json").write_text(
            '{"id":"ZooPlugin","name":"Zoo Plugin","category":"Zoo"}',
            encoding="utf-8",
        )

        duplicate_dir = self._create_plugin("MoreToolsPlugin", "1.0.0")
        (duplicate_dir / "manifest.json").write_text(
            '{"id":"MoreToolsPlugin","name":"More Tools Plugin","category":"Tools"}',
            encoding="utf-8",
        )

        self._refresh_plugin_catalog()
        response = self.client.get("/api/plugins/categories")

        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.get_json(), ["Tools", "Zoo"])

    def test_api_download_package_updates_stats_and_plugin_totals(self):
        plugin_dir = self._create_plugin("StatPlugin", "1.0.0")
        (plugin_dir / "manifest.json").write_text(
            '{"id":"StatPlugin","name":"Stat Plugin","description":"track downloads"}',
            encoding="utf-8",
        )

        self._refresh_plugin_catalog()
        head_response = self.client.head("/api/packages/StatPlugin/1.0.0")
        self.assertEqual(head_response.status_code, 200)
        head_response.close()
        self.assertEqual(self.client.get("/api/stats").get_json()["totalDownloads"], 0)

        partial_response = self.client.get(
            "/api/packages/StatPlugin/1.0.0",
            headers={"Range": "bytes=1-2"},
            buffered=True,
        )
        self.assertEqual(partial_response.status_code, 206)
        self.assertEqual(partial_response.get_data(), b"em")
        partial_response.close()
        self.assertEqual(self.client.get("/api/stats").get_json()["totalDownloads"], 0)

        download_response = self.client.get(
            "/api/packages/StatPlugin/1.0.0",
            buffered=True,
        )
        self.assertEqual(download_response.status_code, 200)
        self.assertEqual(download_response.get_data(), b"demo-package")
        self.assertEqual(download_response.headers["Accept-Ranges"], "bytes")
        self.assertEqual(download_response.headers["X-Content-Type-Options"], "nosniff")
        download_response.close()

        stats_response = self.client.get("/api/stats")
        self.assertEqual(stats_response.status_code, 200)
        stats_payload = stats_response.get_json()
        self.assertEqual(stats_payload["totalDownloads"], 1)
        self.assertEqual(stats_payload["perPlugin"][0], {"pluginId": "StatPlugin", "count": 1})
        self.assertEqual(stats_payload["recent"][0]["pluginId"], "StatPlugin")

        list_response = self.client.get("/api/plugins")
        self.assertEqual(list_response.status_code, 200)
        items = list_response.get_json()["items"]
        plugin = next(item for item in items if item["pluginId"] == "StatPlugin")
        self.assertEqual(plugin["totalDownloads"], 1)

    def test_archive_metadata_is_persisted_for_detail_requests(self):
        self._create_plugin_archive_with_metadata(
            "CachedArchivePlugin",
            "1.0.0",
            manifest_text='{"id":"CachedArchivePlugin","name":"Cached Archive Plugin"}',
            readme_text="# Cached Readme",
        )

        self._refresh_plugin_catalog()
        first_response = self.client.get("/api/plugins/CachedArchivePlugin")
        self.assertEqual(first_response.status_code, 200)

        with patch("services.plugin_index.build_plugin_summary_from_disk", side_effect=AssertionError("archive should be served from cache")):
            second_response = self.client.get("/api/plugins/CachedArchivePlugin")

        self.assertEqual(second_response.status_code, 200)
        self.assertIn("Cached Readme", second_response.get_json()["readme"])

    def test_publish_package_indexes_metadata_once_without_writing_legacy_cache(self):
        from services.plugin_index import build_plugin_summary_from_disk, refresh_all_plugin_index

        refresh_all_plugin_index(marketplace_app._cache, self.storage)
        with (
            patch("services.plugin_index.build_plugin_summary_from_disk", wraps=build_plugin_summary_from_disk) as build_summary,
        ):
            response = self.client.post(
                "/api/packages/publish",
                headers=self._auth_headers(),
                data={
                    "PluginId": "IndexedPublishPlugin",
                    "Version": "1.2.3",
                    "Name": "Indexed Publish Plugin",
                    "Description": "publish metadata to SQLite",
                    "package": (io.BytesIO(b"pkg"), "IndexedPublishPlugin-1.2.3.cvxp"),
                },
                content_type="multipart/form-data",
            )

        self.assertEqual(response.status_code, 201)
        build_summary.assert_called_once()
        list_result = self.client.get("/api/plugins").get_json()
        self.assertEqual([item["pluginId"] for item in list_result["items"]], ["IndexedPublishPlugin"])
        detail = self.client.get("/api/plugins/IndexedPublishPlugin").get_json()
        self.assertEqual(detail["description"], "publish metadata to SQLite")
        self.assertEqual(detail["versions"][0]["version"], "1.2.3")
        for key in ("plugin_catalog:v1", "plugin_summary:v1:IndexedPublishPlugin", "plugin_detail:v1:IndexedPublishPlugin"):
            self.assertIsNone(marketplace_app._get_cache_entry(key))
        audit = marketplace_app._cache.get_audit_log_page(action="index_refresh_plugin")["entries"]
        self.assertEqual([entry["target_id"] for entry in audit], ["IndexedPublishPlugin"])

        status = self.client.get("/api/admin/cache/status", headers=self._auth_headers()).get_json()
        self.assertTrue(status["plugin_catalog_cached"])
        self.assertEqual(status["plugin_catalog_item_count"], 1)

    def test_api_ready_reports_ready_when_dependencies_are_available(self):
        response = self.client.get("/api/ready")
        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertTrue(payload["ready"])
        self.assertEqual(payload["status"], "ready")
        self.assertTrue(payload["checks"]["database"]["ok"])
        self.assertTrue(payload["checks"]["uploadAuth"]["ok"])

    def test_api_ready_reports_degraded_without_upload_auth(self):
        marketplace_app.CONFIG["upload_auth"] = {"username": "", "password": ""}
        response = self.client.get("/api/ready")
        self.assertEqual(response.status_code, 503)
        payload = response.get_json()
        self.assertFalse(payload["ready"])
        self.assertIn("upload authentication", " ".join(payload["issues"]))

    def test_public_readiness_uses_committed_catalogs_when_uploads_are_unavailable(self):
        from runtime_health import prepare_public_catalogs

        prepare_public_catalogs(marketplace_app._cache, self.storage)
        self.storage.rename(self.root / "detached")
        self.storage.write_text("The former storage mount is unavailable", encoding="utf-8")
        with (
            patch.object(Path, "stat", side_effect=AssertionError("readiness inspected artifact storage")),
            patch.object(marketplace_app._cache, "get_db", side_effect=AssertionError("readiness opened a writer")),
        ):
            response = self.client.get("/api/ready?scope=public")

        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.headers["Cache-Control"], "no-store")
        self.assertIs(response.json["ready"], True)
        self.assertEqual(response.json["scope"], "public")
        self.assertTrue(all(check["ready"] for check in response.json["checks"].values()))
        self.assertEqual(response.json["checks"]["published_version"]["version"], "")

        legacy = self.client.get("/api/ready")
        upload = self.client.get("/api/ready?scope=upload")
        self.assertEqual(legacy.status_code, 503)
        self.assertEqual(upload.status_code, 503)
        self.assertNotIn("scope", legacy.json)
        self.assertEqual(upload.json["scope"], "upload")
        self.assertEqual(upload.json["checks"], legacy.json["checks"])

    def test_public_readiness_reports_missing_catalogs_without_initializing_them(self):
        response = self.client.get("/api/ready?scope=public")
        self.assertEqual(response.status_code, 503)
        self.assertEqual(response.headers["Retry-After"], "5")
        self.assertIs(response.json["ready"], False)
        self.assertEqual(response.json["checks"]["plugins"]["status"], "not_initialized")
        self.assertFalse((self.storage / "Tool").exists())
        self.assertEqual(self.client.get("/api/ready?scope=unknown").status_code, 400)

    def test_public_readiness_reports_database_failure_without_internal_details(self):
        with patch.object(marketplace_app._cache, "get_read_db", side_effect=sqlite3.OperationalError("private database path")):
            response = self.client.get("/api/ready?scope=public")
        self.assertEqual(response.status_code, 503)
        self.assertIs(response.json["ready"], False)
        self.assertEqual(response.json["checks"]["plugins"]["status"], "unavailable")
        self.assertNotIn(b"private database path", response.data)

    def test_api_plugin_detail_rejects_invalid_plugin_id(self):
        response = self.client.get("/api/plugins/bad!")
        self.assertEqual(response.status_code, 400)
        self.assertEqual(response.get_json()["error"], "Invalid plugin_id")

    def test_api_publish_package_requires_auth(self):
        response = self.client.post(
            "/api/packages/publish",
            data={
                "PluginId": "DemoPlugin",
                "Version": "1.2.3",
                "package": (io.BytesIO(b"pkg"), "DemoPlugin-1.2.3.cvxp"),
            },
            content_type="multipart/form-data",
        )
        self.assertEqual(response.status_code, 401)
        self.assertEqual(response.get_json()["error"], "Authentication required")

    def test_browser_publish_auth_does_not_trigger_basic_dialog(self):
        response = self.client.post(
            "/api/packages/publish",
            headers={
                "X-ColorVision-Web": "1",
            },
            data={
                "PluginId": "DemoPlugin",
                "Version": "1.2.3",
                "package": (io.BytesIO(b"pkg"), "DemoPlugin-1.2.3.cvxp"),
            },
            content_type="multipart/form-data",
        )

        self.assertEqual(response.status_code, 401)
        self.assertNotIn("WWW-Authenticate", response.headers)

    def test_legacy_upload_requires_auth(self):
        response = self.client.put(
            "/upload/ColorVision/Plugins/DemoPlugin/DemoPlugin-1.0.0.cvxp",
            data=b"pkg",
            content_type="application/octet-stream",
        )
        self.assertEqual(response.status_code, 401)
        self.assertIn("Basic", response.headers.get("WWW-Authenticate", ""))

    def test_legacy_plugin_publication_commits_queryable_update_metadata(self):
        plugin_id = "LegacyRelease"
        plugin_dir = self._create_plugin(plugin_id, "1.0.0")
        self._refresh_plugin_catalog()
        marketplace_app.CONFIG["plugin_package_keep_count"] = 1
        upload = f"/upload/ColorVision/Plugins/{plugin_id}"
        latest_url = f"/api/plugins/{plugin_id}/latest-version"
        artifact = b"new package contents"
        with self.client.put(f"{upload}/{plugin_id}-2.0.0.cvxp", data=artifact, headers=self._auth_headers()) as staged:
            self.assertEqual(staged.status_code, 201)
        self.assertEqual((plugin_dir / f"{plugin_id}-1.0.0.cvxp").read_bytes(), b"demo-package")
        self.assertEqual(self.client.get(latest_url).data, b"1.0.0")
        with self.client.get(f"/api/packages/{plugin_id}/2.0.0") as staged_download:
            self.assertEqual(staged_download.data, artifact)

        audit_count = marketplace_app._cache.get_audit_log_page(action="index_refresh_plugin")["total"]
        with patch("services.plugin_package_requirements.write_package_requirements", side_effect=sqlite3.OperationalError("write failed")):
            failed = self.client.put(f"{upload}/LATEST_RELEASE", data=b"2.0.0", headers=self._auth_headers())
        self.assertEqual(failed.status_code, 503)
        self.assertEqual((plugin_dir / "LATEST_RELEASE").read_text(encoding="utf-8"), "1.0.0")
        self.assertEqual(self.client.get(latest_url).data, b"1.0.0")
        self.assertEqual(marketplace_app._cache.get_audit_log_page(action="index_refresh_plugin")["total"], audit_count)

        committed = self.client.put(f"{upload}/LATEST_RELEASE", data=b"2.0.0", headers=self._auth_headers())
        self.assertEqual(committed.status_code, 201, committed.data)
        self.assertEqual((plugin_dir / "LATEST_RELEASE").read_text(encoding="utf-8"), "2.0.0")
        with patch("plugin_marketplace._compute_file_hash", side_effect=AssertionError("artifact read during GET")):
            self.assertEqual(self.client.get(latest_url).data, b"2.0.0")
            detail = self.client.get(f"/api/plugins/{plugin_id}?view=update").get_json()
            summary = self.client.get(f"/api/plugins?Keyword={plugin_id}").get_json()["items"][0]
        self.assertEqual(summary["latestVersion"], "2.0.0")
        self.assertEqual(detail["latestVersion"], "2.0.0")
        self.assertEqual(detail["versions"][0]["fileHash"], hashlib.sha256(artifact).hexdigest())
        self.assertEqual(marketplace_app._cache.get_audit_log_page(action="index_refresh_plugin")["total"], audit_count + 1)

    def test_official_plugin_finalization_rechecks_the_replaced_package_with_the_same_signature(self):
        from plugin_marketplace import _compute_file_hash
        from services.plugin_package_requirements import _capture_package_requirement

        def cvxp(host_version):
            data = io.BytesIO()
            with zipfile.ZipFile(data, "w") as archive:
                archive.writestr("manifest.json", f'{{"requires":"{host_version}"}}')
            return data.getvalue()

        def indexed_package(path):
            with closing(marketplace_app._cache.get_read_db()) as db:
                return tuple(db.execute(
                    """SELECT p.file_hash, p.file_signature, r.requires_text
                       FROM package_index AS p JOIN plugin_package_requirements AS r ON r.relative_path = p.relative_path
                       WHERE p.relative_path = ? AND NOT p.is_deleted""",
                    (path.relative_to(self.storage).as_posix(),),
                ).fetchone())

        previous, replacement = cvxp("1.4.18.1"), cvxp("1.4.18.2")
        self.assertEqual(len(previous), len(replacement))
        for method in ("Multipart", "LegacyMarker"):
            with self.subTest(method=method):
                plugin_id = f"SameSignature{method}"
                directory = self._create_plugin(plugin_id)
                package = directory / f"{plugin_id}-1.0.0.cvxp"
                package.write_bytes(previous)
                history = self.storage / "History" / "Plugins" / plugin_id
                history.mkdir(parents=True)
                old_release = history / f"{plugin_id}-0.9.0.cvxp"
                old_release.write_bytes(cvxp("1.4.17.9"))
                self._refresh_plugin_catalog()
                before = package.stat()
                original_row, historical_row = indexed_package(package), indexed_package(old_release)
                replace = os.replace

                def replace_with_same_timestamp(source, target):
                    if Path(target) == package:
                        os.utime(source, ns=(before.st_atime_ns, before.st_mtime_ns))
                    return replace(source, target)

                upload = f"/upload/Plugins/{plugin_id}"
                with patch("storage_uploads.os.replace", side_effect=replace_with_same_timestamp):
                    if method == "LegacyMarker":
                        staged = self.client.put(f"{upload}/{package.name}", data=replacement, headers=self._auth_headers())
                        self.assertEqual(staged.status_code, 201)
                        self.assertEqual(indexed_package(package), original_row)

                    with (
                        patch("plugin_marketplace._compute_file_hash", wraps=_compute_file_hash) as compute_hash,
                        patch("services.plugin_package_requirements._capture_package_requirement",
                              wraps=_capture_package_requirement) as capture_requirement,
                    ):
                        if method == "LegacyMarker":
                            response = self.client.put(f"{upload}/LATEST_RELEASE", data=b"1.0.0", headers=self._auth_headers())
                        else:
                            response = self._publish_plugin_form(plugin_id, "1.0.0", replacement, title="Replacement")

                self.assertEqual(response.status_code, 201, response.get_data(as_text=True))
                self.assertEqual(package.read_bytes(), replacement)
                self.assertEqual(indexed_package(package), (hashlib.sha256(replacement).hexdigest(), original_row[1], "1.4.18.2"))
                self.assertEqual(indexed_package(old_release), historical_row)
                compute_hash.assert_called_once_with(package)
                self.assertEqual([call.args[1] for call in capture_requirement.call_args_list],
                                 [package.relative_to(self.storage).as_posix()])

    def test_failed_current_requirement_refresh_does_not_reuse_cached_generation_to_finalize(self):
        plugin_id = "CachedRequirements"
        plugin_dir = self._create_plugin(plugin_id)
        marker = plugin_dir / "LATEST_RELEASE"
        marker.write_bytes(b"1.0.0\n")
        (plugin_dir / "manifest.json").write_text('{"requires":"1.4.18.1"}', encoding="utf-8")
        self._refresh_plugin_catalog()

        with patch("services.plugin_package_requirements._capture_package_requirement", return_value=None):
            failed = self.client.put(
                f"/upload/Plugins/{plugin_id}/LATEST_RELEASE", data=b"1.0.0", headers=self._auth_headers(),
            )

        self.assertEqual(failed.status_code, 503)
        self.assertEqual(marker.read_bytes(), b"1.0.0\n")
        self.assertEqual(self.client.get(f"/api/plugins/{plugin_id}/latest-version").data, b"1.0.0")

    def test_plugin_finalization_rejects_replaced_source_between_hash_and_requirement(self):
        from services.plugin_package_requirements import _capture_package_requirement

        plugin_id = "RacedPublication"
        directory = self._create_plugin(plugin_id)
        marker = directory / "LATEST_RELEASE"
        marker.write_bytes(b"1.0.0\n")
        original = directory / f"{plugin_id}-1.0.0.cvxp"
        replacement = self.root / "replacement.cvxp"
        replacement.write_bytes(b"new-contents")
        self._refresh_plugin_catalog()
        before = original.stat()
        self.assertEqual(before.st_size, replacement.stat().st_size)
        os.utime(replacement, ns=(before.st_atime_ns, before.st_mtime_ns))

        def replace_before_read(root, relative_path, signature, **kwargs):
            os.replace(replacement, original)
            return _capture_package_requirement(root, relative_path, signature, **kwargs)

        with patch("services.plugin_package_requirements._capture_package_requirement", side_effect=replace_before_read):
            failed = self.client.put(
                f"/upload/Plugins/{plugin_id}/LATEST_RELEASE", data=b"1.0.0", headers=self._auth_headers(),
            )

        self.assertEqual(failed.status_code, 503)
        self.assertEqual(marker.read_bytes(), b"1.0.0\n")
        detail = self.client.get(f"/api/plugins/{plugin_id}?view=update").get_json()
        self.assertEqual(detail["versions"][0]["fileHash"], hashlib.sha256(b"demo-package").hexdigest())

    def test_first_plugin_is_downloadable_by_exact_version_but_hidden_until_marker_commits(self):
        from storage_uploads import is_plugin_first_release_pending

        self._refresh_plugin_catalog()
        plugin_id = "FirstLegacyRelease"
        upload = f"/upload/Plugins/{plugin_id}"
        marker = self.storage / "Plugins" / plugin_id / "LATEST_RELEASE"
        latest_url = f"/api/plugins/{plugin_id}/latest-version"
        artifact = b"first staged package"
        headers = self._auth_headers()

        response = self.client.put(f"{upload}/{plugin_id}-1.0.0.cvxp", data=artifact, headers=headers)
        self.assertEqual(response.status_code, 201, response.data)
        self.assertTrue(is_plugin_first_release_pending(self.storage, plugin_id))
        with self.client.get(f"/api/packages/{plugin_id}/1.0.0") as staged_download:
            self.assertEqual(staged_download.data, artifact)
        self.assertEqual(self.client.get(latest_url).status_code, 404)

        with patch("services.plugin_package_requirements.write_package_requirements", side_effect=sqlite3.OperationalError("write failed")):
            self.assertEqual(self.client.put(f"{upload}/LATEST_RELEASE", data=b"1.0.0", headers=headers).status_code, 503)
        self.assertFalse(marker.exists())
        self.assertTrue(is_plugin_first_release_pending(self.storage, plugin_id))

        # A periodic rebuild must not infer the pending file as a release after a failed marker commit.
        self._refresh_plugin_catalog()
        self.assertEqual(self.client.get(f"/api/plugins/{plugin_id}").status_code, 404)
        self.assertEqual(self.client.get(latest_url).status_code, 404)
        self.assertEqual(self.client.get(f"/api/plugins?Keyword={plugin_id}").get_json()["items"], [])

        committed = self.client.put(f"{upload}/LATEST_RELEASE", data=b"1.0.0", headers=headers)
        self.assertEqual(committed.status_code, 201, committed.data)
        self.assertEqual(self.client.get(latest_url).data, b"1.0.0")
        self.assertEqual(self.client.get(f"/api/plugins/{plugin_id}").get_json()["latestVersion"], "1.0.0")
        self.assertFalse(is_plugin_first_release_pending(self.storage, plugin_id))

    def test_legacy_plugin_marker_cannot_publish_missing_or_unverified_bytes(self):
        plugin_id = "LegacyRelease"
        plugin_dir = self._create_plugin(plugin_id, "1.0.0")
        self._refresh_plugin_catalog()
        url = f"/upload/Plugins/{plugin_id}/LATEST_RELEASE"
        headers = self._auth_headers()
        self.assertEqual(self.client.put(url, data=b"bad!", headers=headers).status_code, 400)
        self.assertEqual(self.client.put(url, data=b"2.0.0", headers=headers).status_code, 409)

        unverified = plugin_dir / f"{plugin_id}-2.0.0.cvxp"
        unverified.write_bytes(b"")
        self.assertEqual(self.client.put(url, data=b"2.0.0", headers=headers).status_code, 409)
        unverified.write_bytes(b"new version")
        with patch("plugin_marketplace._compute_file_hash", return_value=None):
            self.assertEqual(self.client.put(url, data=b"2.0.0", headers=headers).status_code, 503)
        with patch("services.plugin_package_requirements.prepare_package_requirements", return_value={}):
            self.assertEqual(self.client.put(url, data=b"2.0.0", headers=headers).status_code, 503)

        self.assertEqual((plugin_dir / "LATEST_RELEASE").read_text(encoding="utf-8"), "1.0.0")
        detail = self.client.get(f"/api/plugins/{plugin_id}?view=update").get_json()
        self.assertEqual(detail["latestVersion"], "1.0.0")
        self.assertEqual(detail["archivedVersions"], [])

    def test_legacy_plugin_marker_can_select_an_exact_archived_package(self):
        plugin_id = "ArchiveRollback"
        self._create_plugin(plugin_id, "2.0.0")
        history = self.storage / "History" / "Plugins" / plugin_id
        history.mkdir(parents=True)
        archive_bytes = b"archived plugin package"
        (history / f"{plugin_id}-1.0.0.cvxp").write_bytes(archive_bytes)
        self._refresh_plugin_catalog()

        rollback = self.client.put(
            f"/upload/Plugins/{plugin_id}/LATEST_RELEASE", data=b"1.0.0", headers=self._auth_headers(),
        )
        self.assertEqual(rollback.status_code, 201, rollback.data)
        detail = self.client.get(f"/api/plugins/{plugin_id}?view=update").get_json()
        self.assertEqual(detail["latestVersion"], "1.0.0")
        rows = [row for row in detail["archivedVersions"] if row["version"] == "1.0.0"]
        self.assertEqual([row["fileHash"] for row in rows], [hashlib.sha256(archive_bytes).hexdigest()])
        with self.client.get(f"/api/packages/{plugin_id}/1.0.0") as download:
            self.assertEqual(download.data, archive_bytes)

    def test_api_publish_package_saves_canonical_package_and_manifest(self):
        self._refresh_plugin_catalog()
        response = self.client.post(
            "/api/packages/publish",
            headers=self._auth_headers(),
            data={
                "PluginId": "DemoPlugin",
                "Version": "1.2.3",
                "Name": "Demo Plugin",
                "Description": "Test package",
                "package": (io.BytesIO(b"pkg"), "custom-name.cvxp"),
            },
            content_type="multipart/form-data",
        )
        self.assertEqual(response.status_code, 201)
        self.assertEqual(response.get_json(), {"pluginId": "DemoPlugin", "version": "1.2.3"})

        plugin_dir = self.storage / "Plugins" / "DemoPlugin"
        self.assertTrue((plugin_dir / "DemoPlugin-1.2.3.cvxp").exists())
        self.assertEqual((plugin_dir / "LATEST_RELEASE").read_text(encoding="utf-8"), "1.2.3")
        manifest = marketplace_app._load_manifest(plugin_dir / "manifest.json")
        self.assertEqual(manifest["id"], "DemoPlugin")
        self.assertEqual(manifest["name"], "Demo Plugin")
        self.assertEqual(manifest["version"], "1.2.3")

    def test_multipart_publish_requires_initialized_catalog_before_file_changes(self):
        response = self._publish_plugin_form("UninitializedMultipart", "1.0.0", b"payload", title="first")

        self.assertEqual(response.status_code, 503)
        self.assertTrue(response.json["retryable"])
        self.assertEqual(response.headers["Retry-After"], "5")
        self.assertEqual(response.headers["Cache-Control"], "no-store")
        self.assertEqual(list((self.storage / "Plugins").iterdir()), [])

    def test_first_multipart_publish_can_retry_without_exposing_failed_release(self):
        self._refresh_plugin_catalog()
        plugin_id = "MultipartFirst"
        payload = b"first plugin package"
        with patch("services.plugin_package_requirements.write_package_requirements", side_effect=sqlite3.OperationalError("commit failed")):
            failure = self._publish_plugin_form(plugin_id, "1.0.0", payload, title="first")

        self.assertEqual(failure.status_code, 503)
        self.assertTrue(failure.json["retryable"])
        self.assertFalse((self.storage / "Plugins" / plugin_id).exists())
        self.assertEqual(self.client.get("/api/plugins").json["items"], [])
        self.assertEqual(self.client.get(f"/api/packages/{plugin_id}/1.0.0").status_code, 404)
        self.assertEqual(marketplace_app._cache.get_audit_log_page(action="index_refresh_plugin")["entries"], [])

        response = self._publish_plugin_form(plugin_id, "1.0.0", payload, title="first")
        self.assertEqual(response.status_code, 201, response.data)
        self.assertEqual(response.json, {"pluginId": plugin_id, "version": "1.0.0"})
        detail = self.client.get(f"/api/plugins/{plugin_id}?view=update").json
        self.assertEqual(detail["versions"][0]["fileHash"], hashlib.sha256(payload).hexdigest())

    def test_multipart_publish_rolls_back_current_files_and_retention_on_index_failure(self):
        self._refresh_plugin_catalog()
        marketplace_app.CONFIG["plugin_package_keep_count"] = 1
        plugin_id = "MultipartRollback"
        initial = self._publish_plugin_form(plugin_id, "1.0.0", b"initial package", title="old")
        self.assertEqual(initial.status_code, 201, initial.data)
        plugin_dir = self.storage / "Plugins" / plugin_id
        archive = self.storage / "History" / "Plugins" / plugin_id / f"{plugin_id}-1.0.0.cvxp"
        snapshot = {item.name: item.read_bytes() for item in plugin_dir.iterdir()}

        def reject_sql_write(*_args):
            self.assertTrue(archive.is_file(), "retention must participate in rollback")
            raise sqlite3.OperationalError("commit failed after retention")

        with patch("services.plugin_package_requirements.write_package_requirements", side_effect=reject_sql_write):
            failure = self._publish_plugin_form(plugin_id, "2.0.0", b"new package", title="new")
        self.assertEqual(failure.status_code, 503)
        self.assertTrue(failure.json["retryable"])
        self.assertEqual({item.name: item.read_bytes() for item in plugin_dir.iterdir()}, snapshot)
        self.assertFalse(archive.exists())
        detail = self.client.get(f"/api/plugins/{plugin_id}").json
        self.assertEqual((detail["latestVersion"], detail["name"]), ("1.0.0", "old"))
        self.assertEqual(self.client.get(f"/plugins/{plugin_id}/icon?indexed=1").data, b"old")

        response = self._publish_plugin_form(plugin_id, "2.0.0", b"new package", title="new")
        self.assertEqual(response.status_code, 201, response.data)
        self.assertEqual(archive.read_bytes(), b"initial package")
        new_detail = self.client.get(f"/api/plugins/{plugin_id}").json
        self.assertEqual((new_detail["latestVersion"], new_detail["name"]), ("2.0.0", "new"))
        self.assertEqual(new_detail["archivedVersions"][0]["version"], "1.0.0")

    def test_multipart_earlier_version_keeps_current_metadata_and_rejects_archive_conflict(self):
        self._refresh_plugin_catalog()
        marketplace_app.CONFIG["plugin_package_keep_count"] = 1
        plugin_id = "MultipartHistory"
        latest = self._publish_plugin_form(plugin_id, "2.0.0", b"current", title="active")
        self.assertEqual(latest.status_code, 201, latest.data)
        version = "1.0.0"
        older = self._publish_plugin_form(plugin_id, version, b"old", title="archived")
        self.assertEqual(older.status_code, 201, older.data)
        self.assertEqual(older.json["version"], version)

        conflict = self._publish_plugin_form(plugin_id, version, b"new", title="conflict")
        self.assertEqual(conflict.status_code, 409)
        self.assertFalse(conflict.json["retryable"])
        detail = self.client.get(f"/api/plugins/{plugin_id}").json
        self.assertEqual((detail["latestVersion"], detail["name"]), ("2.0.0", "active"))
        self.assertIn("active notes", detail["changelog"])
        self.assertEqual(detail["archivedVersions"][0]["fileHash"], hashlib.sha256(b"old").hexdigest())
        self.assertEqual(self.client.get(f"/plugins/{plugin_id}/icon?indexed=1").data, b"active")

    def test_multipart_rejects_bad_existing_manifest_without_replacing_current_package(self):
        plugin_id = "MultipartInvalid"
        plugin_dir = self._create_plugin(plugin_id, "1.0.0")
        self._refresh_plugin_catalog()
        manifest_path = plugin_dir / "manifest.json"
        manifest_path.write_text("[]", encoding="utf-8")
        response = self._publish_plugin_form(plugin_id, "1.0.0", b"replacement", title="invalid")

        self.assertEqual(response.status_code, 409)
        self.assertFalse(response.json["retryable"])
        self.assertEqual(manifest_path.read_text(encoding="utf-8"), "[]")
        self.assertEqual((plugin_dir / f"{plugin_id}-1.0.0.cvxp").read_bytes(), b"demo-package")

    def test_pending_publication_fences_artifacts_and_writes_but_keeps_catalog_online(self):
        from runtime_health import prepare_public_catalogs
        from services.plugin_publication_recovery import PluginPublicationJournal, recover_plugin_publications

        affected = "PendingRecovery"
        self._create_plugin(affected, "1.0.0")
        self._create_plugin("Unaffected", "1.0.0")
        self._refresh_plugin_catalog()
        prepare_public_catalogs(marketplace_app._cache, self.storage)
        journal = PluginPublicationJournal.begin(marketplace_app._cache, self.storage, affected)
        (self.storage / ".plugin-upload-staging" / f"publish-{journal.transaction_id}").mkdir(parents=True)
        journal.claim()
        journal.release_owner()

        health = self.client.get("/api/health")
        ready = self.client.get("/api/ready")
        self.assertEqual(health.status_code, 200)
        self.assertEqual(ready.status_code, 503)
        self.assertIn("plugin publication recovery is pending", ready.json["issues"])
        self.assertEqual(self.client.get("/api/ready?scope=public").status_code, 200)
        self.assertEqual(self.client.get(f"/api/plugins/{affected}/latest-version").data, b"1.0.0")
        for url in (
            f"/api/packages/{affected}/1.0.0",
            f"/D:/ColorVision/Plugins/{affected}/{affected}-1.0.0.cvxp",
            f"/download/Plugins/{affected}/{affected}-1.0.0.cvxp",
        ):
            response = self.client.get(url)
            self.assertEqual(response.status_code, 503, response.data)
            self.assertEqual(response.headers["Retry-After"], "5")
        with self.client.get("/api/packages/Unaffected/1.0.0") as response:
            self.assertEqual(response.data, b"demo-package")
        self.assertEqual(self._publish_plugin_form(affected, "2.0.0", b"new", title="busy").status_code, 503)
        self.assertEqual(
            self.client.put(
                f"/upload/Plugins/{affected}/manifest.json", data=b"{}", headers=self._auth_headers(),
            ).status_code,
            503,
        )
        self.assertEqual(recover_plugin_publications(marketplace_app._cache, self.storage), (1, 0))
        self.assertEqual(self.client.get("/api/ready").status_code, 200)
        with self.client.get(f"/api/packages/{affected}/1.0.0") as response:
            self.assertEqual(response.data, b"demo-package")

    def test_api_batch_version_check_rejects_non_list_payload(self):
        response = self.client.post(
            "/api/plugins/batch-version-check",
            json={"PluginIds": "not-a-list"},
        )
        self.assertEqual(response.status_code, 400)
        self.assertEqual(response.get_json()["error"], "PluginIds must be an array")

    def test_api_batch_version_check_reports_missing_and_invalid_plugin_ids(self):
        from services.plugin_index import refresh_all_plugin_index

        self._create_plugin("BatchPlugin", "2.1.0")
        refresh_all_plugin_index(marketplace_app._cache, self.storage)

        response = self.client.post(
            "/api/plugins/batch-version-check",
            json={"PluginIds": ["BatchPlugin", "MissingPlugin", "bad!", "BatchPlugin"]},
        )

        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertEqual([item["pluginId"] for item in payload], ["BatchPlugin", "MissingPlugin", "bad!", "BatchPlugin"])
        lookup = {item["pluginId"]: item for item in payload}

        self.assertEqual(lookup["BatchPlugin"]["latestVersion"], "2.1.0")
        self.assertEqual(lookup["BatchPlugin"].get("status", "ok"), "ok")
        self.assertIsNone(lookup["MissingPlugin"]["latestVersion"])
        self.assertEqual(lookup["MissingPlugin"]["status"], "missing")
        self.assertIsNone(lookup["bad!"]["latestVersion"])
        self.assertEqual(lookup["bad!"]["status"], "invalid")

    def test_api_batch_version_check_uses_plugin_index_when_available(self):
        plugin_dir = self._create_plugin("IndexedBatchPlugin", "3.2.1")
        from services.plugin_index import refresh_all_plugin_index
        refresh_all_plugin_index(marketplace_app._cache, self.storage)
        (plugin_dir / "LATEST_RELEASE").unlink()

        response = self.client.post(
            "/api/plugins/batch-version-check",
            json={"PluginIds": ["IndexedBatchPlugin"]},
        )

        self.assertEqual(response.status_code, 200)
        payload = response.get_json()
        self.assertEqual(payload[0]["latestVersion"], "3.2.1")
        self.assertEqual(payload[0]["status"], "ok")

    def test_api_batch_version_check_observes_committed_changes_without_using_version_file(self):
        from contextlib import closing
        from services.plugin_index import refresh_all_plugin_index

        self._create_plugin("CommittedBatchPlugin", "5.6.7")
        refresh_all_plugin_index(marketplace_app._cache, self.storage)

        first = self.client.post(
            "/api/plugins/batch-version-check",
            json={"PluginIds": ["CommittedBatchPlugin"]},
        )
        self.assertEqual(first.status_code, 200)
        self.assertEqual(first.get_json()[0]["latestVersion"], "5.6.7")

        with closing(marketplace_app._cache.get_db()) as db, db:
            db.execute("UPDATE plugin_index SET latest_version = ? WHERE plugin_id = ?", ("5.6.8", "CommittedBatchPlugin"))

        second = self.client.post(
            "/api/plugins/batch-version-check",
            json={"PluginIds": ["CommittedBatchPlugin"]},
        )

        self.assertEqual(second.status_code, 200)
        self.assertEqual(second.get_json()[0]["latestVersion"], "5.6.8")

    def test_api_latest_version_and_batch_retry_when_plugin_catalog_has_not_been_initialized(self):
        self._create_plugin("UnindexedVersionPlugin", "3.1.4")
        with (
            patch.object(Path, "iterdir", side_effect=AssertionError("must not scan storage")),
            patch.object(Path, "read_text", side_effect=AssertionError("must not read version markers")),
        ):
            single = self.client.get("/api/plugins/UnindexedVersionPlugin/latest-version")
            batch = self.client.post(
                "/api/plugins/batch-version-check", json={"PluginIds": ["UnindexedVersionPlugin"]},
            )
            invalid = self.client.post("/api/plugins/batch-version-check", json={"PluginIds": ["bad!"]})

        for response in (single, batch):
            self.assertEqual(response.status_code, 503)
            self.assertEqual(response.headers["Retry-After"], "5")
            self.assertEqual(response.headers["Cache-Control"], "no-store")
        self.assertEqual(invalid.status_code, 200)
        self.assertEqual(invalid.get_json(), [{"pluginId": "bad!", "latestVersion": None, "status": "invalid"}])

    def test_api_plugin_latest_version_uses_plugin_index_when_available(self):
        plugin_dir = self._create_plugin("IndexedLatestPlugin", "4.5.6")
        from services.plugin_index import refresh_all_plugin_index
        refresh_all_plugin_index(marketplace_app._cache, self.storage)
        (plugin_dir / "LATEST_RELEASE").unlink()

        response = self.client.get("/api/plugins/IndexedLatestPlugin/latest-version")

        self.assertEqual(response.status_code, 200)
        self.assertEqual(response.get_data(as_text=True), "4.5.6")

    def test_api_feedback_rejects_too_many_files(self):
        attachments = []
        for index in range(marketplace_app.MAX_FEEDBACK_FILES + 1):
            attachments.append((io.BytesIO(b"x"), f"file-{index}.txt"))

        data = {
            "message": "hello",
            "attachments": attachments,
        }

        response = self.client.post(
            "/api/feedback",
            data=data,
            content_type="multipart/form-data",
        )
        self.assertEqual(response.status_code, 400)
        self.assertIn("maximum", response.get_json()["error"])

    def test_api_feedback_persists_metadata_and_deduplicates_attachment_names(self):
        response = self.client.post(
            "/api/feedback",
            data={
                "message": "app crashed on startup",
                "userName": "tester",
                "appVersion": "2026.03",
                "machineInfo": "x64",
                "attachments": [
                    (io.BytesIO(b"first"), "report.txt"),
                    (io.BytesIO(b"second"), "report.txt"),
                ],
            },
            content_type="multipart/form-data",
        )

        self.assertEqual(response.status_code, 201)
        payload = response.get_json()
        self.assertEqual(payload["message"], "Feedback received")

        feedback_dir = self.storage / "Feedback" / "UNKNOWN" / payload["feedbackId"]
        self.assertTrue(feedback_dir.is_dir())

        metadata = marketplace_app.json.loads((feedback_dir / "feedback.json").read_text(encoding="utf-8"))
        self.assertEqual(metadata["message"], "app crashed on startup")
        self.assertEqual(metadata["userName"], "tester")
        self.assertEqual(len(metadata["files"]), 2)
        self.assertEqual(metadata["files"][0], "report.txt")
        self.assertEqual(metadata["files"][1], "report-1.txt")
        self.assertEqual((feedback_dir / "report.txt").read_bytes(), b"first")
        self.assertEqual((feedback_dir / "report-1.txt").read_bytes(), b"second")

    def test_validate_runtime_config_rejects_default_credentials(self):
        insecure_config = {
            "secret_key": marketplace_app.DEFAULT_SECRET_KEY,
            "upload_auth": copy.deepcopy(marketplace_app.DEFAULT_UPLOAD_AUTH),
        }
        issues = marketplace_app._validate_runtime_config(insecure_config)
        self.assertGreaterEqual(len(issues), 2)
        self.assertTrue(any("secret_key" in issue for issue in issues))
        self.assertTrue(any("upload_auth" in issue for issue in issues))


if __name__ == "__main__":
    unittest.main()



