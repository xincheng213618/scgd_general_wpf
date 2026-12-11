import hashlib
import io
import json
import os
import sqlite3
import tempfile
import unittest
from contextlib import closing
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock, patch

from db_cache import CacheManager
from services.changelog_catalog import build_changelog_page
from services.changelog_publication import ChangelogInvalid, refresh_changelog_catalog
from services.marketplace_api import MarketplacePackageService
from storage_uploads import UploadWorkflowError


class ChangelogPublicationTests(unittest.TestCase):
    def setUp(self):
        scratch = tempfile.TemporaryDirectory()
        self.addCleanup(scratch.cleanup)
        self.root = Path(scratch.name).resolve()
        self.storage = self.root / "storage"
        self.storage.mkdir()
        self.target = self.storage / "CHANGELOG.md"
        self.cache = CacheManager(self.root / "marketplace.db")
        self.cache.init_db()
        self.packages = MarketplacePackageService(
            SimpleNamespace(reconcile_plugin_package_history=Mock()),
            self.cache,
            SimpleNamespace(root=self.storage),
            max_upload_size_bytes=1024,
            config_getter=dict,
        )
        self.authorize = Mock()

    def _publish(self, payload, filepath="ColorVision/CHANGELOG.md"):
        self.packages.legacy_upload(filepath, io.BytesIO(payload), self.authorize, Mock())

    def _read_snapshot(self):
        with closing(self.cache.get_read_db()) as db:
            return (
                dict(db.execute("SELECT * FROM app_changelog_snapshot").fetchone()),
                [tuple(row) for row in db.execute("SELECT ordinal, markdown FROM app_changelog_section ORDER BY ordinal")],
            )

    def test_official_put_keeps_original_bytes_and_commits_normalized_projection(self):
        raw = "# 更新日志\r\n\r\n## [2.1] 2026-10-01\r\n- 修复\r\n\r\n## [2.0] 2026-09-01\r\n- 新增\r\n".encode()
        self._publish(raw)

        self.authorize.assert_called_once_with("release:publish")
        self.assertEqual(self.target.read_bytes(), raw)
        snapshot, sections = self._read_snapshot()
        self.assertEqual(snapshot["source_signature"], "sha256:" + hashlib.sha256(raw).hexdigest())
        self.assertEqual(snapshot["markdown"], raw.decode().replace("\r\n", "\n").strip())
        self.assertEqual(snapshot["preamble"], "# 更新日志\n")
        self.assertEqual(snapshot["total_entries"], 2)
        self.assertEqual(sections, [(1, "## [2.1] 2026-10-01\n- 修复\n"), (2, "## [2.0] 2026-09-01\n- 新增")])
        self.assertIn("<h1>更新日志</h1>", snapshot["full_html"])
        self.assertIn("<h1>更新日志</h1>", snapshot["preview_html"])
        self.assertEqual([entry["version"] for entry in json.loads(snapshot["analysis_json"])["entries"]], ["2.1", "2.0"])

    def test_indexed_page_keeps_preamble_and_bounds_sections(self):
        text = "# CHANGELOG\n\n" + "\n".join(
            f"## [{index}.0.0] 2026.01.{index:02d}\n\n- change {index}\n"
            for index in range(1, 6)
        )
        self._publish(text.encode())

        first = build_changelog_page(self.cache, self.storage, page=1, page_size=2)
        middle = build_changelog_page(self.cache, self.storage, page=2, page_size=2)
        last = build_changelog_page(self.cache, self.storage, page=99, page_size=2)

        first_html = first["app_info"]["changelog_html"]
        self.assertIn("<h1>CHANGELOG</h1>", first_html)
        self.assertIn("[1.0.0]", first_html)
        self.assertIn("[2.0.0]", first_html)
        self.assertNotIn("[3.0.0]", first_html)
        middle_html = middle["app_info"]["changelog_html"]
        self.assertNotIn("CHANGELOG", middle_html)
        self.assertIn("[3.0.0]", middle_html)
        self.assertIn("[4.0.0]", middle_html)
        self.assertEqual(last["changelog_page"], 3)
        self.assertIn("[5.0.0]", last["app_info"]["changelog_html"])
        self.assertEqual(last["changelog_total_entries"], 5)
        self.assertEqual(last["changelog_total_pages"], 3)
        self.assertEqual(last["changelog_page_entry_count"], 1)
        self.assertTrue(last["changelog_has_previous"])
        self.assertFalse(last["changelog_has_next"])

    def test_invalid_input_and_failed_sql_transaction_preserve_file_and_generation(self):
        original = b"## [2.0] 2026-10-01\n- Original\n"
        self._publish(original)
        committed = self._read_snapshot()

        with self.assertRaises(UploadWorkflowError) as invalid:
            self._publish(b"\xff\xfe")
        self.assertEqual(invalid.exception.status_code, 400)
        self.assertEqual(self._read_snapshot(), committed)

        with closing(self.cache.get_db()) as db, db:
            db.execute("""CREATE TRIGGER reject_changelog_section BEFORE INSERT ON app_changelog_section
                          BEGIN SELECT RAISE(ABORT, 'test failure'); END""")
        with self.assertLogs("services.marketplace_api", "WARNING"), self.assertRaises(UploadWorkflowError) as error:
            self._publish(b"## [2.1] 2026-10-02\n- Next\n", "CHANGELOG.md")
        self.assertEqual(error.exception.status_code, 503)
        self.assertEqual(self.target.read_bytes(), original)
        self.assertEqual(self._read_snapshot(), committed)
        self.assertEqual(list((self.storage / ".app-changelog-staging").iterdir()), [])

        with closing(self.cache.get_db()) as db, db:
            db.execute("DROP TRIGGER reject_changelog_section")
        self._publish(b"## [2.1] 2026-10-02\n- Next\n")
        self.assertIn("Next", self._read_snapshot()[0]["markdown"])

    def test_root_upload_aliases_cannot_bypass_publication(self):
        self._publish(b"Original")
        link = self.storage / "other.md"
        os.link(self.target, link)
        for filepath in ("changelog.md", "other.md", ".app-changelog-staging/other.md", "CHANGELOG.md"):
            with self.subTest(filepath=filepath), self.assertRaises(UploadWorkflowError) as error:
                self._publish(b"Overwrite", filepath)
            self.assertEqual(error.exception.status_code, 403)
        self.assertEqual(self.target.read_bytes(), b"Original")

    def test_background_verification_detects_same_size_and_timestamp_file_edit(self):
        self.target.write_bytes(b"first")
        self.assertTrue(refresh_changelog_catalog(self.cache, self.storage))
        metadata = self.target.stat()
        self.target.write_bytes(b"other")
        os.utime(self.target, ns=(metadata.st_atime_ns, metadata.st_mtime_ns))

        with patch.object(Path, "resolve", side_effect=AssertionError("unexpected filesystem access")):
            self.assertFalse(refresh_changelog_catalog(self.cache, self.storage, minimum_interval=3600))
        self.assertEqual(self._read_snapshot()[0]["markdown"], "first")
        self.assertTrue(refresh_changelog_catalog(self.cache, self.storage))
        self.assertEqual(self._read_snapshot()[0]["markdown"], "other")
        with patch("services.changelog_publication._projection", side_effect=AssertionError("unchanged generation rebuilt")):
            self.assertFalse(refresh_changelog_catalog(self.cache, self.storage))

    def test_preparation_repairs_a_recreated_incomplete_sections_table(self):
        self._publish(b"## First\n- one\n\n## Second\n- two")
        snapshot, original_sections = self._read_snapshot()
        with closing(self.cache.get_db()) as db, db:
            db.execute("DROP TABLE app_changelog_section")
        self.cache.init_db()

        self.assertTrue(refresh_changelog_catalog(self.cache, self.storage, minimum_interval=3600))
        repaired, sections = self._read_snapshot()
        self.assertEqual(repaired["source_signature"], snapshot["source_signature"])
        self.assertEqual(sections, original_sections)

    def test_backfill_preserves_last_snapshot_on_detached_storage_and_invalid_source(self):
        self.target.write_bytes(b"## Existing\noriginal content")
        self.assertTrue(refresh_changelog_catalog(self.cache, self.storage))
        prior, sections = self._read_snapshot()

        self.target.write_bytes(b"\xff")
        with self.assertRaises(ChangelogInvalid):
            refresh_changelog_catalog(self.cache, self.storage)
        self.assertEqual(self._read_snapshot(), (prior, sections))
        self.storage.rename(self.root / "offline")
        with self.assertRaises(OSError):
            refresh_changelog_catalog(self.cache, self.storage)
        self.assertEqual(self._read_snapshot(), (prior, sections))

        self.storage.mkdir()
        self.assertTrue(refresh_changelog_catalog(self.cache, self.storage))
        missing, remaining_sections = self._read_snapshot()
        self.assertEqual(missing["source_signature"], "missing")
        self.assertEqual(missing["has_text"], 0)
        self.assertEqual(missing["markdown"], "")
        self.assertEqual(remaining_sections, [])

    def test_background_verification_cannot_commit_previous_file_after_replacement(self):
        self.target.write_bytes(b"first")
        self.assertTrue(refresh_changelog_catalog(self.cache, self.storage))
        committed = self._read_snapshot()
        self.target.write_bytes(b"other")

        from services import changelog_publication

        build_projection = changelog_publication._projection

        def replace_source_after_read(source):
            projected = build_projection(source)
            replacement = self.storage / "unpublished.tmp"
            replacement.write_bytes(b"newer")
            metadata = self.target.stat()
            os.utime(replacement, ns=(metadata.st_atime_ns, metadata.st_mtime_ns))
            os.replace(replacement, self.target)
            return projected

        with patch.object(changelog_publication, "_projection", side_effect=replace_source_after_read), self.assertRaises(OSError):
            refresh_changelog_catalog(self.cache, self.storage)
        self.assertEqual(self._read_snapshot(), committed)


if __name__ == "__main__":
    unittest.main()
