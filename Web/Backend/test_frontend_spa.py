import gzip
import os
import tempfile
import unittest
from dataclasses import replace
from pathlib import Path
from unittest.mock import patch
from urllib.parse import parse_qs, urlsplit

from flask import Flask

from routes import frontend_spa as frontend_spa_module
from routes import public_pages
from routes.frontend_spa import FrontendSpaContext, register_frontend_spa


def use_spa_fixture(test, root):
    dist = root / "dist"
    dist.mkdir()
    (dist / "index.html").write_text('<!doctype html><div id="root"></div>', encoding="utf-8")
    for module in (frontend_spa_module, public_pages):
        test.enterContext(patch.object(module, "_ctx", replace(module._ctx, dist_dir=dist)))


class FrontendSpaTests(unittest.TestCase):
    def setUp(self):
        self.temp_dir = tempfile.TemporaryDirectory()
        self.dist = Path(self.temp_dir.name)
        (self.dist / "assets").mkdir()
        self.index_bytes = (
            b'<!doctype html><div id="root"></div>'
            + b"<!-- compressed SPA fallback fixture -->" * 50
        )
        self.index = self.dist / "index.html"
        self.index.write_bytes(self.index_bytes)
        self.index_gzip_bytes = gzip.compress(
            self.index_bytes, compresslevel=9, mtime=0,
        )
        self.index.with_name("index.html.gz").write_bytes(self.index_gzip_bytes)
        self.asset = self.dist / "assets" / "app-deadbeef.js"
        self.asset_bytes = b"export default true;" * 200
        self.asset.write_bytes(self.asset_bytes)
        self.gzip_bytes = gzip.compress(self.asset_bytes, compresslevel=9, mtime=0)
        self.brotli_bytes = bytes.fromhex(
            "1b9f0ff8c55396aad2b52c33f3ed55cb6d95c108eae30e323a00c07a62"
        )
        self.asset.with_name(f"{self.asset.name}.gz").write_bytes(self.gzip_bytes)
        self.asset.with_name(f"{self.asset.name}.br").write_bytes(self.brotli_bytes)
        source_stat = self.asset.stat()
        for variant in (
            self.asset.with_name(f"{self.asset.name}.gz"),
            self.asset.with_name(f"{self.asset.name}.br"),
        ):
            os.utime(variant, ns=(source_stat.st_atime_ns, source_stat.st_mtime_ns))
        self.original_context = frontend_spa_module._ctx
        self.responses = []
        app = Flask(__name__)
        app.config["TESTING"] = True
        register_frontend_spa(app, FrontendSpaContext(
            check_auth=lambda: True,
            dist_dir=self.dist,
        ))
        self.client = app.test_client()

    def tearDown(self):
        for response in self.responses:
            response.close()
        frontend_spa_module._ctx = self.original_context
        self.temp_dir.cleanup()

    def test_hashed_assets_are_immutable_and_missing_assets_stay_404(self):
        existing = self.client.get("/assets/app-deadbeef.js")
        missing = self.client.get("/assets/removed-build.js")
        self.responses.extend((existing, missing))

        self.assertEqual(existing.status_code, 200)
        self.assertEqual(
            existing.headers["Cache-Control"],
            "public, max-age=31536000, immutable",
        )
        self.assertEqual(missing.status_code, 404)
        self.assertNotIn(b'<div id="root">', missing.data)

    def test_known_spa_entry_points_support_direct_navigation_and_refresh(self):
        paths = (
            "/",
            "/plugins",
            "/releases",
            "/tools",
            "/updates",
            "/account",
            "/account?password_change=required",
            "/feedback",
            "/feedback/",
            "/admin/feedback",
            "/transfer",
            "/transfer/share/example-token",
            "/browse/Tool",
            "/plugins/example-plugin",
            "/admin/users",
        )

        for path in paths:
            with self.subTest(path=path):
                response = self.client.get(path)
                self.responses.append(response)
                self.assertEqual(response.status_code, 200)
                self.assertIn(b'<div id="root">', response.data)
                self.assertEqual(
                    response.headers["Cache-Control"],
                    "no-cache, must-revalidate",
                )
                self.assertNotIn("Link", response.headers)

    def test_public_routes_select_only_their_own_generated_html(self):
        entries = (
            ("/", "home", "/api/site/home/downloads"),
            ("/plugins", "plugins", "/api/plugins?SortBy=updated&SortOrder=desc&Page=1&PageSize=12"),
            (
                "/releases", "releases",
                "/api/site/releases?view=compact&page=1&page_size=25&android_page=1&android_page_size=25",
            ),
            ("/tools", "tools", "/api/site/tools"),
            ("/updates", "updates", "/api/site/updates"),
        )
        entry_directory = self.dist / "route-entries"
        entry_directory.mkdir()
        for path, name, data_url in entries:
            body = f'<link rel="modulepreload" href="/assets/{name}.js">'.encode()
            (entry_directory / f"{name}.html").write_bytes(body)
            with self.subTest(path=path):
                response = self.client.get(path)
                self.responses.append(response)
                self.assertEqual(response.status_code, 200)
                self.assertEqual(response.data, body)
                self.assertEqual(response.mimetype, "text/html")
                self.assertEqual(response.headers.getlist("Link"), [
                    f"<{data_url}>; rel=preload; as=fetch; crossorigin=anonymous",
                ])

        for path, name in (("/plugins?page=2", "plugins"), ("/releases?kind=STABLE", "releases")):
            with self.subTest(path=path):
                response = self.client.get(path)
                self.responses.append(response)
                self.assertEqual(response.status_code, 200)
                self.assertEqual(response.data, (entry_directory / f"{name}.html").read_bytes())
                self.assertNotIn("Link", response.headers)

        for path in ("/plugins/DemoPlugin", "/admin/settings", "/account"):
            with self.subTest(path=path):
                response = self.client.get(path)
                self.responses.append(response)
                self.assertEqual(response.status_code, 200)
                self.assertEqual(response.data, self.index_bytes)
                self.assertNotIn("Link", response.headers)
        private_entry = self.client.get("/route-entries/home.html")
        self.responses.append(private_entry)
        self.assertEqual(private_entry.status_code, 404)
        self.assertNotIn("Link", private_entry.headers)

    def test_generated_html_keeps_compression_conditional_get_and_range(self):
        entry_directory = self.dist / "route-entries"
        entry_directory.mkdir()
        body = b'<link rel="modulepreload" href="/assets/home.js">'
        compressed = gzip.compress(body, compresslevel=9, mtime=0)
        (entry_directory / "home.html").write_bytes(body)
        (entry_directory / "home.html.gz").write_bytes(compressed)

        gzip_response = self.client.get("/", headers={"Accept-Encoding": "gzip"})
        self.responses.append(gzip_response)
        self.assertEqual(gzip_response.status_code, 200)
        self.assertEqual(gzip_response.data, compressed)
        self.assertEqual(gzip_response.headers["Content-Encoding"], "gzip")
        self.assertIn("Accept-Encoding", gzip_response.headers.get("Vary", ""))
        self.assertEqual(gzip_response.headers["Cache-Control"], "no-cache, must-revalidate")
        etag = gzip_response.headers["ETag"]

        unchanged = self.client.get("/", headers={"Accept-Encoding": "gzip", "If-None-Match": etag})
        partial = self.client.get("/", headers={"Accept-Encoding": "gzip", "Range": "bytes=0-9"})
        head = self.client.head("/", headers={"Accept-Encoding": "gzip"})
        self.responses.extend((unchanged, partial, head))
        self.assertEqual(unchanged.status_code, 304)
        self.assertEqual(unchanged.headers["Cache-Control"], "no-cache, must-revalidate")
        self.assertEqual(unchanged.headers["Link"], gzip_response.headers["Link"])
        self.assertEqual(partial.status_code, 206)
        self.assertEqual(partial.data, body[:10])
        self.assertEqual(partial.headers["Content-Range"], f"bytes 0-9/{len(body)}")
        self.assertIsNone(partial.headers.get("Content-Encoding"))
        self.assertNotIn("Link", partial.headers)
        self.assertEqual(head.status_code, 200)
        self.assertEqual(head.headers["ETag"], etag)
        self.assertEqual(head.data, b"")
        self.assertNotIn("Link", head.headers)

    def test_benchmark_comparison_page_is_public(self):
        frontend_spa_module._ctx = FrontendSpaContext(check_auth=lambda: False, dist_dir=self.dist)
        public = self.client.get("/benchmarks")
        public_trailing_slash = self.client.get("/benchmarks/")
        admin = self.client.get("/admin/benchmarks")
        self.responses.extend((public, public_trailing_slash, admin))

        for response in (public, public_trailing_slash):
            self.assertEqual(response.status_code, 200)
            self.assertIn(b'<div id="root">', response.data)
        self.assertEqual(admin.status_code, 302)
        self.assertTrue(admin.location.startswith("/login?"))

    def test_update_history_preloads_only_the_selected_table_with_the_same_filters(self):
        frontend_spa_module._ctx = FrontendSpaContext(
            check_auth=lambda: True, dist_dir=self.dist, check_update_history_access=lambda: True,
        )
        for path, target in (
            ("/admin/update-history", "/api/admin/stats/update-history?page=1&pageSize=50"),
            (
                "/admin/update-history?view=requests&componentType=plugin&machine=+PC~*+",
                "/api/admin/stats/update-requests?page=1&pageSize=50&machine=PC%7E*&componentType=plugin",
            ),
            ("/admin/update-history?view=devices", None),
        ):
            with self.subTest(path=path):
                response = self.client.get(path)
                self.responses.append(response)
                self.assertEqual(response.status_code, 200)
                self.assertEqual(response.headers.getlist("Link"), [
                    f"<{target}>; rel=preload; as=fetch; crossorigin=anonymous",
                ] if target else [])
                if target:
                    self.assertEqual(response.headers["Cache-Control"], "private, no-store")

    def test_update_history_preload_respects_login_and_history_access(self):
        for authenticated, has_history_access, status in ((False, True, 302), (True, False, 200)):
            with self.subTest(authenticated=authenticated, has_history_access=has_history_access):
                frontend_spa_module._ctx = FrontendSpaContext(
                    check_auth=lambda: authenticated, dist_dir=self.dist,
                    check_update_history_access=lambda: has_history_access,
                )
                response = self.client.get("/admin/update-history?view=requests")
                self.responses.append(response)
                self.assertEqual(response.status_code, status)
                self.assertNotIn("Link", response.headers)

    def test_device_detail_preloads_only_the_update_timeline(self):
        device_id = "af" * 32
        path = f"/admin/devices/{device_id}"
        frontend_spa_module._ctx = FrontendSpaContext(
            check_auth=lambda: True, dist_dir=self.dist, check_update_history_access=lambda: True,
        )
        expected = f"</api/admin/stats/update-history?page=1&pageSize=20&machine={device_id}"
        expected += "&view=timeline>; rel=preload; as=fetch; crossorigin=anonymous"
        for suffix in ("", "?view=updates&componentType=plugin"):
            history = self.client.get(path + suffix)
            self.responses.append(history)
            self.assertEqual(history.headers.getlist("Link"), [expected])
            self.assertEqual(history.headers["Cache-Control"], "private, no-store")
        for view in ("requests", "history", "feedback"):
            response = self.client.get(path + f"?view={view}")
            self.responses.append(response)
            self.assertNotIn("Link", response.headers)

        frontend_spa_module._ctx = FrontendSpaContext(
            check_auth=lambda: True, dist_dir=self.dist, check_update_history_access=lambda: False,
        )
        denied = self.client.get(path)
        self.responses.append(denied)
        self.assertNotIn("Link", denied.headers)

    def test_device_detail_preserves_login_destination_and_serves_refreshes(self):
        for root in ("/admin/devices", "/admin/update-history/devices"):
            with self.subTest(root=root):
                path = f"{root}/{'af' * 32}?view=downloads"
                frontend_spa_module._ctx = FrontendSpaContext(check_auth=lambda: False, dist_dir=self.dist)

                denied = self.client.get(path)
                self.responses.append(denied)
                self.assertEqual(denied.status_code, 302)
                login = urlsplit(denied.location)
                self.assertEqual(login.path, "/login")
                self.assertEqual(parse_qs(login.query), {"next": [path]})

                frontend_spa_module._ctx = FrontendSpaContext(check_auth=lambda: True, dist_dir=self.dist)
                for _ in range(2):
                    loaded = self.client.get(path)
                    self.responses.append(loaded)
                    self.assertEqual(loaded.status_code, 200)
                    self.assertEqual(loaded.data, self.index_bytes)
                    self.assertEqual(loaded.headers["Cache-Control"], "no-cache, must-revalidate")

    def test_device_list_preserves_login_destination_and_serves_refreshes(self):
        for root in ("/admin/devices", "/admin/devices/"):
            with self.subTest(root=root):
                path = f"{root}?machine=PC-01&machineMatch=exact"
                frontend_spa_module._ctx = FrontendSpaContext(check_auth=lambda: False, dist_dir=self.dist)
                denied = self.client.get(path)
                self.responses.append(denied)
                self.assertEqual(denied.status_code, 302)
                login = urlsplit(denied.location)
                self.assertEqual(login.path, "/login")
                self.assertEqual(parse_qs(login.query), {"next": [path]})

                frontend_spa_module._ctx = FrontendSpaContext(check_auth=lambda: True, dist_dir=self.dist)
                loaded = self.client.get(path)
                self.responses.append(loaded)
                self.assertEqual(loaded.status_code, 200)
                self.assertEqual(loaded.data, self.index_bytes)

    def test_device_detail_subtree_rejects_invalid_ids_and_extra_paths(self):
        device_id = "af" * 32
        invalid_suffixes = (
            f"/{device_id[:-1]}", f"/{device_id}1", f"/{'g' * 64}", f"/{device_id.upper()}",
            f"/{device_id}/assets/removed-build.js", "/removed-build.js",
        )
        for allow in (False, True):
            frontend_spa_module._ctx = FrontendSpaContext(check_auth=lambda: allow, dist_dir=self.dist)
            for root in ("/admin/devices", "/admin/update-history/devices"):
                suffixes = invalid_suffixes if root == "/admin/devices" else ("", "/", *invalid_suffixes)
                for suffix in suffixes:
                    path = root + suffix
                    with self.subTest(authenticated=allow, path=path):
                        response = self.client.get(path)
                        self.responses.append(response)
                        self.assertEqual(response.status_code, 404)
                        self.assertNotIn(b'<div id="root">', response.data)

    def test_assets_negotiate_precompressed_representations(self):
        brotli = self.client.get(
            "/assets/app-deadbeef.js",
            headers={"Accept-Encoding": "gzip, br"},
        )
        gzip_response = self.client.get(
            "/assets/app-deadbeef.js",
            headers={"Accept-Encoding": "gzip"},
        )
        identity = self.client.get(
            "/assets/app-deadbeef.js",
            headers={"Accept-Encoding": "gzip;q=0.5, identity;q=1"},
        )
        self.responses.extend((brotli, gzip_response, identity))

        self.assertEqual(brotli.data, self.brotli_bytes)
        self.assertEqual(brotli.headers["Content-Encoding"], "br")
        self.assertEqual(gzip_response.data, self.gzip_bytes)
        self.assertEqual(gzip_response.headers["Content-Encoding"], "gzip")
        self.assertEqual(identity.data, self.asset_bytes)
        self.assertIsNone(identity.headers.get("Content-Encoding"))
        self.assertIn(identity.mimetype, {"application/javascript", "text/javascript"})
        for response in (brotli, gzip_response, identity):
            self.assertEqual(response.mimetype, identity.mimetype)
            self.assertIn("Accept-Encoding", response.headers.get("Vary", ""))
            self.assertEqual(
                response.headers["Cache-Control"],
                "public, max-age=31536000, immutable",
            )

    def test_accept_encoding_quality_wildcard_and_identity_contract(self):
        cases = (
            ("br;q=0, gzip;q=1", 200, "gzip", self.gzip_bytes),
            ("gzip;q=0, *;q=0.5", 200, "br", self.brotli_bytes),
            ("br;q=0, gzip;q=0, identity;q=1", 200, None, self.asset_bytes),
            ("identity", 200, None, self.asset_bytes),
            ("*", 200, "br", self.brotli_bytes),
            ("*;q=0", 406, None, b""),
            ("br;q=0, gzip;q=0, identity;q=0", 406, None, b""),
        )

        for accept_encoding, status, content_encoding, body in cases:
            with self.subTest(accept_encoding=accept_encoding):
                response = self.client.get(
                    "/assets/app-deadbeef.js",
                    headers={"Accept-Encoding": accept_encoding},
                )
                self.responses.append(response)
                self.assertEqual(response.status_code, status)
                self.assertEqual(response.headers.get("Content-Encoding"), content_encoding)
                self.assertEqual(response.data, body)
                self.assertIn("Accept-Encoding", response.headers.get("Vary", ""))
                if status == 406:
                    self.assertIsNone(response.headers.get("Cache-Control"))

    def test_head_uses_the_same_compressed_representation_without_a_body(self):
        get_response = self.client.get(
            "/assets/app-deadbeef.js",
            headers={"Accept-Encoding": "gzip"},
        )
        head_response = self.client.head(
            "/assets/app-deadbeef.js",
            headers={"Accept-Encoding": "gzip"},
        )
        self.responses.extend((get_response, head_response))

        self.assertEqual(head_response.status_code, 200)
        self.assertEqual(head_response.data, b"")
        self.assertEqual(head_response.headers["Content-Encoding"], "gzip")
        self.assertEqual(
            head_response.headers["Content-Length"], str(len(self.gzip_bytes)),
        )
        self.assertEqual(head_response.headers["ETag"], get_response.headers["ETag"])

    def test_compressed_assets_keep_conditional_get_contract(self):
        compressed = self.client.get(
            "/assets/app-deadbeef.js",
            headers={"Accept-Encoding": "gzip"},
        )
        compressed_etag = compressed.headers["ETag"]
        compressed_last_modified = compressed.headers["Last-Modified"]
        identity = self.client.get(
            "/assets/app-deadbeef.js",
            headers={"Accept-Encoding": "identity"},
        )
        etag_match = self.client.get(
            "/assets/app-deadbeef.js",
            headers={"Accept-Encoding": "gzip", "If-None-Match": compressed_etag},
        )
        modified_match = self.client.get(
            "/assets/app-deadbeef.js",
            headers={
                "Accept-Encoding": "gzip",
                "If-Modified-Since": compressed_last_modified,
            },
        )
        different_representation = self.client.get(
            "/assets/app-deadbeef.js",
            headers={"Accept-Encoding": "identity", "If-None-Match": compressed_etag},
        )
        self.responses.extend((
            compressed,
            identity,
            etag_match,
            modified_match,
            different_representation,
        ))

        self.assertNotEqual(compressed_etag, identity.headers["ETag"])
        self.assertEqual(etag_match.status_code, 304)
        self.assertEqual(etag_match.data, b"")
        self.assertEqual(etag_match.headers["ETag"], compressed_etag)
        self.assertEqual(modified_match.status_code, 304)
        self.assertEqual(modified_match.data, b"")
        self.assertEqual(different_representation.status_code, 200)
        self.assertIn("Accept-Encoding", etag_match.headers.get("Vary", ""))

    def test_range_and_if_range_keep_representation_byte_offsets(self):
        identity = self.client.get(
            "/assets/app-deadbeef.js",
            headers={"Accept-Encoding": "identity"},
        )
        matched = self.client.get(
            "/assets/app-deadbeef.js",
            headers={
                "Accept-Encoding": "gzip, br",
                "Range": "bytes=0-99",
                "If-Range": identity.headers["ETag"],
            },
        )
        stale = self.client.get(
            "/assets/app-deadbeef.js",
            headers={
                "Accept-Encoding": "gzip, br",
                "Range": "bytes=0-99",
                "If-Range": '"stale-etag"',
            },
        )
        encoded = self.client.get(
            "/assets/app-deadbeef.js",
            headers={
                "Accept-Encoding": "gzip, identity;q=0",
                "Range": "bytes=0-99",
            },
        )
        self.responses.extend((identity, matched, stale, encoded))

        self.assertEqual(matched.status_code, 206)
        self.assertEqual(matched.data, self.asset_bytes[:100])
        self.assertEqual(
            matched.headers["Content-Range"],
            f"bytes 0-99/{len(self.asset_bytes)}",
        )
        self.assertIsNone(matched.headers.get("Content-Encoding"))
        self.assertEqual(stale.status_code, 200)
        self.assertEqual(stale.data, self.asset_bytes)
        self.assertIsNone(stale.headers.get("Content-Range"))
        self.assertEqual(encoded.status_code, 206)
        self.assertEqual(encoded.data, self.gzip_bytes[:100])
        self.assertEqual(encoded.headers["Content-Encoding"], "gzip")
        self.assertEqual(
            encoded.headers["Content-Range"],
            f"bytes 0-{min(99, len(self.gzip_bytes) - 1)}/{len(self.gzip_bytes)}",
        )
        for response in (matched, stale, encoded):
            self.assertIn("Accept-Encoding", response.headers.get("Vary", ""))

    def test_precompressed_variants_are_not_public_paths(self):
        gzip_path = self.client.get("/assets/app-deadbeef.js.gz")
        brotli_path = self.client.get("/assets/app-deadbeef.js.br")
        self.responses.extend((gzip_path, brotli_path))

        self.assertEqual(gzip_path.status_code, 404)
        self.assertEqual(brotli_path.status_code, 404)
        self.assertNotIn(b'<div id="root">', gzip_path.data)
        self.assertNotIn(b'<div id="root">', brotli_path.data)

    def test_spa_html_always_revalidates(self):
        plugin_response = self.client.get(
            "/plugins/DemoPlugin",
            headers={"Accept-Encoding": "gzip"},
        )
        admin_response = self.client.get(
            "/admin/settings",
            headers={"Accept-Encoding": "gzip"},
        )
        unknown_response = self.client.get("/not-an-application-route")
        self.responses.extend((plugin_response, admin_response, unknown_response))

        for response in (plugin_response, admin_response):
            self.assertEqual(response.status_code, 200)
            self.assertEqual(response.data, self.index_gzip_bytes)
            self.assertEqual(response.headers["Content-Encoding"], "gzip")
            self.assertEqual(
                response.headers["Cache-Control"], "no-cache, must-revalidate",
            )
        self.assertEqual(unknown_response.status_code, 404)


if __name__ == "__main__":
    unittest.main()
