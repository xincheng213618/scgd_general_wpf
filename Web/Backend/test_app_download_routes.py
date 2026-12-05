"""Delivery contracts for exact application downloads with local replicas."""

import hashlib
import tempfile
import unittest
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

from flask import Flask

from db_cache import CacheManager
from routes import pages
from services.app_download_replicas import AppDownloadReplica, find_app_download_replica, register_app_download_replica
from services.artifact_delivery import ArtifactDeliveryService
from services.artifact_index import refresh_release_index, refresh_tool_index, refresh_update_index
from storage_paths import is_safe_version, normalize_relative_path, resolve_storage_file, storage_target


class AppDownloadRouteTests(unittest.TestCase):
    version = "1.2.3.4"
    downloads = (
        (f"/api/app/releases/{version}/download", f"ColorVision-{version}.exe"),
        (f"/api/app/updates/{version}/download", f"Update/ColorVision-Update-[{version}].cvx"),
    )

    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        root = Path(temp.name).resolve()
        self.storage = root / "storage"
        self.replica_root = root / "replicas"
        self.replica_root.mkdir()
        self.payload = b"exact artifact bytes"
        self.etag = hashlib.sha256(self.payload).hexdigest()
        self.active_config = {"app_download_replica_path": str(self.replica_root)}
        self.cache = CacheManager(root / "marketplace.db")
        self.cache.init_db()
        for _, logical_path in self.downloads:
            artifact = self.storage / logical_path
            artifact.parent.mkdir(parents=True, exist_ok=True)
            artifact.write_bytes(self.payload)
        refresh_release_index(self.cache, self.storage)
        refresh_update_index(self.cache, self.storage)

        self.app = Flask(__name__)
        self.app.config["TESTING"] = True
        self.app.register_blueprint(pages.pages)
        context = patch.object(pages, "_ctx", SimpleNamespace(
            storage=self.storage,
            cache=self.cache,
            active_config=self.active_config,
            is_safe_version=is_safe_version,
            artifact_delivery=ArtifactDeliveryService(),
        ))
        context.start()
        self.addCleanup(context.stop)
        self.client = self.app.test_client()

    def test_public_storage_path_roundtrip_for_hash_space_and_literal_percent_escape(self):
        relative_paths = (
            ("Tool/C# SDK.zip", "Tool/C%23%20SDK.zip"),
            ("Tool/C# 100%/SDK %2F.zip", "Tool/C%23%20100%25/SDK%20%252F.zip"),
        )
        for relative_path, _ in relative_paths:
            target = self.storage / relative_path
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_bytes(self.payload)
        self.assertFalse(refresh_tool_index(self.cache, self.storage)["errors"])
        tools = self.client.get("/api/site/tools")
        self.assertEqual(tools.status_code, 200)
        self.assertIn(relative_paths[0][0], {item["relative_path"] for item in tools.get_json()["items"]})

        with (
            patch.object(pages._ctx, "normalize_relative_path", normalize_relative_path, create=True),
            patch.object(pages._ctx, "storage_target", lambda path: storage_target(self.storage, path), create=True),
            patch.object(pages._ctx, "services", SimpleNamespace(
                resolve_storage_file=lambda path: resolve_storage_file(self.storage, path),
            ), create=True),
            patch.object(pages, "_has_admin_storage_auth", return_value=False),
        ):
            directory_url = "/api/site/browse/Tool/C%23%20100%25"
            directory = self.client.get(directory_url)
            self.assertEqual(directory.status_code, 200)
            self.assertEqual(directory.get_json()["breadcrumbs"][-1], ["C# 100%", "/browse/Tool/C%23%20100%25"])
            self.assertEqual(directory.get_json()["items"][0]["relative_path"], relative_paths[1][0])
            for relative_path, encoded_path in relative_paths:
                with self.subTest(relative_path=relative_path):
                    detail = self.client.get(f"/api/site/browse/{encoded_path}")
                    self.assertEqual(detail.status_code, 200)
                    self.assertEqual(detail.get_json()["subpath"], relative_path)
                    self.assertEqual(detail.get_json()["download_url"], f"/download/{encoded_path}")
                    with self.client.get(detail.get_json()["download_url"]) as download:
                        self.assertEqual(download.status_code, 200)
                        self.assertEqual(download.get_data(), self.payload)

    def test_exact_downloads_serve_verified_replicas_without_resolving_the_originals(self):
        for endpoint, logical_path in self.downloads:
            source = self.storage / logical_path
            self.assertTrue(register_app_download_replica(
                self.cache, self.storage, self.active_config, logical_path, source, len(self.payload),
            ))
            source.unlink()
            with (
                self.subTest(endpoint=endpoint),
                patch("services.app_download_replicas.find_app_download_replica", wraps=find_app_download_replica) as lookup,
                patch("storage_paths.resolve_storage_file", side_effect=AssertionError("original storage touched")),
            ):
                with self.client.head(endpoint) as head:
                    self.assertEqual(head.status_code, 200)
                    self.assertEqual(head.get_data(), b"")
                    self.assertEqual(head.headers["Content-Length"], str(len(self.payload)))
                    self.assertEqual(head.headers["ETag"], f'"{self.etag}"')
                    self.assertIn(Path(logical_path).name, head.headers["Content-Disposition"])
                lookup.assert_called_once_with(self.cache, self.storage, self.active_config, logical_path)

                with self.client.get(endpoint, headers={"Range": "bytes=1-2", "If-Range": f'"{self.etag}"'}) as ranged:
                    self.assertEqual(ranged.status_code, 206)
                    self.assertEqual(ranged.get_data(), self.payload[1:3])
                    self.assertEqual(ranged.headers["Content-Range"], f"bytes 1-2/{len(self.payload)}")
                with self.client.get(endpoint, headers={"If-None-Match": f'"{self.etag}"'}) as conditional:
                    self.assertEqual(conditional.status_code, 304)

    def test_exact_downloads_use_the_original_if_the_replica_is_unavailable(self):
        disappeared = AppDownloadReplica(self.replica_root / "missing.package", self.etag, len(self.payload), 0)
        for endpoint, logical_path in self.downloads:
            for candidate in (None, disappeared):
                with (
                    self.subTest(endpoint=endpoint, candidate=candidate),
                    patch("services.app_download_replicas.find_app_download_replica", return_value=candidate),
                    self.client.get(endpoint, headers={"Range": "bytes=0-0"}) as response,
                ):
                    self.assertEqual(response.status_code, 206)
                    self.assertEqual(response.get_data(), self.payload[:1])
                    self.assertIn(Path(logical_path).name, response.headers["Content-Disposition"])
                    self.assertNotEqual(response.headers["ETag"], f'"{self.etag}"')
