"""Write-time capture and targeted backfill of plugin package requirements."""

import json
import os
import tempfile
import unittest
import zipfile
from contextlib import closing
from pathlib import Path
from unittest.mock import patch

from db_cache import CacheManager
from services import plugin_package_requirements as requirements
from services.plugin_index import refresh_plugin_index


class PluginPackageRequirementsTests(unittest.TestCase):
    plugin_id = "RequirementPlugin"

    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name).resolve()
        self.storage = self.root / "storage"
        self.current = self.storage / "Plugins" / self.plugin_id
        self.history = self.storage / "History" / "Plugins" / self.plugin_id
        self.current.mkdir(parents=True)
        self.history.mkdir(parents=True)
        (self.current / "LATEST_RELEASE").write_text("2.0.0", encoding="utf-8")
        (self.current / "manifest.json").write_text(
            json.dumps({"id": self.plugin_id, "requires": "1.4.18.1"}), encoding="utf-8",
        )
        self.cache = CacheManager(self.root / "marketplace.db")
        self.cache.init_db()

    def package(self, version: str, manifest: str, *, archive: bool = True) -> Path:
        directory = self.history if archive else self.current
        path = directory / f"{self.plugin_id}-{version}.cvxp"
        with zipfile.ZipFile(path, "w", compression=zipfile.ZIP_DEFLATED) as zipped:
            zipped.writestr(f"{self.plugin_id}/manifest.json", manifest)
        return path

    def read_values(self) -> dict[str, str | None]:
        with closing(self.cache.get_read_db()) as db:
            return dict(db.execute(
                """SELECT r.relative_path, r.requires_text FROM plugin_package_requirements AS r
                   JOIN package_index AS p ON p.relative_path = r.relative_path AND p.file_signature = r.file_signature
                   WHERE r.storage_key = ? AND NOT p.is_deleted""",
                (requirements.package_requirement_storage_key(self.storage),),
            ).fetchall())

    def clear_requirements(self):
        with closing(self.cache.get_db()) as db, db:
            db.execute("DELETE FROM plugin_package_requirements")

    def test_refresh_records_real_empty_and_absent_requirements_once(self):
        packages = {
            self.package("2.0.0", '{"requires":"9.9.0"}', archive=False): "9.9.0",
            self.package("1.0.0", '{"RequiresVersion":" 1.4.17.116 "}'): "1.4.17.116",
            self.package("0.9.0", '{"requires":" "}'): "",
            self.package("0.8.0", "{"): None,
            self.package("0.7.0", json.dumps({"requires": "v" * (1024 * 1024)})): None,
        }
        refresh_plugin_index(self.cache, self.storage, self.plugin_id)

        self.assertEqual(self.read_values(), {path.relative_to(self.storage).as_posix(): value
                                             for path, value in packages.items()})
        self.assertFalse(requirements.has_pending_package_requirements(self.cache, self.storage))
        with patch.object(requirements, "_capture_package_requirement", side_effect=AssertionError("already verified")):
            refresh_plugin_index(self.cache, self.storage, self.plugin_id)

    def test_backfill_skips_sidecar_covered_latest_and_never_rehashes(self):
        self.package("2.0.0", '{"requires":"9.9.0"}', archive=False)
        old = self.package("1.0.0", '{"RequiresVersion":"1.4.17.116"}')
        refresh_plugin_index(self.cache, self.storage, self.plugin_id)
        self.clear_requirements()

        self.assertTrue(requirements.has_pending_package_requirements(self.cache, self.storage))
        with patch("plugin_marketplace._compute_file_hash", side_effect=AssertionError("must not rehash")):
            self.assertEqual(requirements.backfill_package_requirements(self.cache, self.storage), 1)
        self.assertEqual(self.read_values(), {old.relative_to(self.storage).as_posix(): "1.4.17.116"})
        self.assertFalse(requirements.has_pending_package_requirements(self.cache, self.storage))
        with patch.object(Path, "resolve", side_effect=AssertionError("backfill already complete")):
            self.assertEqual(requirements.backfill_package_requirements(self.cache, self.storage), 0)

    def test_confirmed_missing_package_is_known_absent_but_inaccessible_storage_stays_pending(self):
        old = self.package("1.0.0", '{"requires":"1.4.17.116"}')
        refresh_plugin_index(self.cache, self.storage, self.plugin_id)
        self.clear_requirements()

        with patch.object(Path, "resolve", side_effect=PermissionError("storage temporarily unavailable")):
            self.assertEqual(requirements.backfill_package_requirements(self.cache, self.storage), 0)
        self.assertTrue(requirements.has_pending_package_requirements(self.cache, self.storage))
        self.assertEqual(self.read_values(), {})

        old.unlink()
        self.assertEqual(requirements.backfill_package_requirements(self.cache, self.storage), 1)
        self.assertEqual(self.read_values(), {old.relative_to(self.storage).as_posix(): None})
        self.assertFalse(requirements.has_pending_package_requirements(self.cache, self.storage))

    def test_resolved_alias_is_known_excluded_without_opening_manifest(self):
        old = self.package("1.0.0", '{"requires":"1.4.17.116"}')
        refresh_plugin_index(self.cache, self.storage, self.plugin_id)
        self.clear_requirements()
        resolve = Path.resolve

        def resolve_alias(path, *args, **kwargs):
            return self.root / "outside.cvx" if path == old else resolve(path, *args, **kwargs)

        with (
            patch.object(Path, "resolve", resolve_alias),
            patch.object(requirements, "read_package_manifest_requirement", side_effect=AssertionError("alias opened")),
        ):
            self.assertEqual(requirements.backfill_package_requirements(self.cache, self.storage), 1)
        self.assertEqual(self.read_values(), {old.relative_to(self.storage).as_posix(): None})

    def test_changed_file_during_manifest_read_stays_pending(self):
        old = self.package("1.0.0", '{"requires":"1.4.17.116"}')
        refresh_plugin_index(self.cache, self.storage, self.plugin_id)
        self.clear_requirements()
        read_manifest = requirements.read_package_manifest_requirement

        def read_then_change_fingerprint(archive):
            value = read_manifest(archive)
            before = old.stat()
            os.utime(old, ns=(before.st_atime_ns, before.st_mtime_ns + 2_000_000_000))
            return value

        with patch.object(requirements, "read_package_manifest_requirement", side_effect=read_then_change_fingerprint):
            self.assertEqual(requirements.backfill_package_requirements(self.cache, self.storage), 0)
        self.assertEqual(self.read_values(), {})
        self.assertTrue(requirements.has_pending_package_requirements(self.cache, self.storage))

    def test_republished_plugin_generation_cannot_commit_stale_backfill(self):
        self.package("1.0.0", '{"requires":"1.4.17.116"}')
        refresh_plugin_index(self.cache, self.storage, self.plugin_id)
        self.clear_requirements()
        capture = requirements._capture_package_requirement

        def capture_then_publish(root, relative_path, signature):
            captured = capture(root, relative_path, signature)
            with closing(self.cache.get_db()) as db, db:
                db.execute("UPDATE plugin_index SET indexed_at = 'replacement generation' WHERE plugin_id = ?", (self.plugin_id,))
            return captured

        with patch.object(requirements, "_capture_package_requirement", side_effect=capture_then_publish):
            self.assertEqual(requirements.backfill_package_requirements(self.cache, self.storage), 0)
        self.assertEqual(self.read_values(), {})
        self.assertTrue(requirements.has_pending_package_requirements(self.cache, self.storage))
