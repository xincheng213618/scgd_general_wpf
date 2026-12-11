import tempfile
import unittest
from contextlib import closing
from pathlib import Path
from unittest.mock import patch

from db_cache import CacheManager
from services.docs_site import DOCS_BASE_PATH, build_docs_status
from services.publish_integrity import build_publish_integrity_report


class PublishIntegrityTests(unittest.TestCase):
    def test_indexed_projection_preserves_missing_checks_and_counts(self):
        with tempfile.TemporaryDirectory() as directory:
            storage = Path(directory)
            cache = CacheManager(storage / "marketplace.db")
            cache.init_db()
            (storage / "CHANGELOG.md").write_text("## 1.0.0.2", encoding="utf-8")
            with closing(cache.get_db()) as db, db:
                db.executemany(
                    "INSERT INTO release_index (relative_path, version, source) VALUES (?, ?, ?)",
                    [("History/archived.exe", "1.0.0.1", "archive"), ("current.exe", "1.0.0.2", "current")],
                )
                db.executemany(
                    "INSERT INTO update_index (filename, version, is_deleted) VALUES (?, ?, ?)",
                    [("first.cvx", "1.0.0.2", 0), ("second.cvx", "1.0.0.2", 0),
                     ("old.cvx", "1.0.0.1", 0), ("gone.cvx", "1.0.0.2", 1)],
                )
                db.executemany(
                    """INSERT INTO plugin_index
                       (plugin_id, name, latest_version, readme, changelog, current_package_count, is_deleted)
                       VALUES (?, ?, ?, ?, ?, ?, ?)""",
                    [("Demo", None, "1.0.0", " \t\u00a0", "# Notes", 0, 0),
                     ("Full", "Complete Demo", "1.2.3", "# Manual", "\x1c\u3000", 2, 0),
                     ("Gone", "", "", "", "", 0, 1)],
                )

            with patch("services.publish_integrity.get_latest_version_cached", return_value="1.0.0.2"), \
                 patch("services.publish_integrity.build_docs_status", return_value={}):
                report = build_publish_integrity_report(storage, cache)
                self.assertEqual("current.exe", report["app"]["latestRelease"]["relative_path"])
                self.assertEqual(1, report["app"]["currentReleaseCount"])
                self.assertEqual(3, report["app"]["updatePackageCount"])
                self.assertEqual(2, report["app"]["matchedUpdateCount"])
                self.assertEqual(2, report["plugins"]["total"])
                self.assertEqual(
                    [{"pluginId": "Demo", "name": "Demo", "latestVersion": "1.0.0"}],
                    report["plugins"]["missingReadme"],
                )
                self.assertEqual(report["plugins"]["missingReadme"], report["plugins"]["missingPackage"])
                self.assertEqual(
                    [{"pluginId": "Full", "name": "Complete Demo", "latestVersion": "1.2.3"}],
                    report["plugins"]["missingChangelog"],
                )

                with closing(cache.get_db()) as db, db:
                    db.execute("UPDATE release_index SET is_deleted = 1 WHERE source = 'current'")
                # A nonempty index containing only history still has no current release.
                with patch("services.artifact_index._scan_release_artifacts", side_effect=AssertionError):
                    report = build_publish_integrity_report(storage, cache)
                self.assertIsNone(report["app"]["latestRelease"])
                self.assertEqual(0, report["app"]["currentReleaseCount"])

    def test_summary_docs_status_keeps_index_freshness_without_inventory_walk(self):
        with tempfile.TemporaryDirectory() as directory:
            source = Path(directory)
            dist = source / "dist"
            dist.mkdir()
            (dist / "index.html").touch()
            cache = object()
            index = {"summary": {"total": 2}, "cacheUpdatedAt": "2026-12-11T00:00:00Z"}
            with patch("services.docs_site.docs_source_dir", return_value=source), \
                 patch("services.docs_site.docs_dist_dir", return_value=dist), \
                 patch("services.docs_site.get_docs_index", return_value=index) as get_index, \
                 patch("services.docs_site._source_markdown_files", side_effect=AssertionError), \
                 patch.object(Path, "rglob", side_effect=AssertionError):
                summary = build_docs_status(cache, summary_only=True)
            get_index.assert_called_once_with(cache, refresh_if_missing=True)
            self.assertEqual(
                {"entryUrl": DOCS_BASE_PATH, "sourceExists": True, "built": True,
                 "indexedDocumentCount": 2, "indexUpdatedAt": index["cacheUpdatedAt"]},
                summary,
            )


if __name__ == "__main__":
    unittest.main()
