from __future__ import annotations

import json
import os
import stat
import subprocess
import sys
import tempfile
import threading
import unittest
from contextlib import closing
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

from db_cache import CacheManager
from services.plugin_publication_recovery import (
    PluginPublicationJournal,
    PluginPublicationRecoveryError,
    PluginPublicationRecoveryWorker,
    has_pending_plugin_publication,
    has_unrecovered_plugin_publications,
    mark_plugin_publication_committed,
    recover_plugin_publications,
)


class PluginPublicationRecoveryTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.addCleanup(self.directory.cleanup)
        root = Path(self.directory.name)
        self.cache = CacheManager(root / "marketplace.db")
        self.cache.init_db()
        self.storage = root / "offline-storage"

    def test_empty_journal_recovery_does_not_probe_artifact_storage(self):
        with patch("pathlib.Path.resolve", side_effect=AssertionError("unexpected filesystem probe")):
            self.assertEqual(recover_plugin_publications(self.cache, self.storage), (0, 0))

    def test_worker_retries_deferred_recovery_and_rejects_overlapping_pass(self):
        started = threading.Event()
        resume = threading.Event()
        retried = threading.Event()
        worker = PluginPublicationRecoveryWorker(self.cache, self.storage, poll_interval=0.01)

        def recover(_cache, _storage):
            if not started.is_set():
                started.set()
                if not resume.wait(5):
                    raise OSError("Timed out waiting for test recovery release")
                return 0, 1
            retried.set()
            return 1, 0

        with patch("services.plugin_publication_recovery._recover_plugin_publications", side_effect=recover) as recovery:
            worker.start()
            try:
                self.assertTrue(started.wait(5))
                self.assertEqual(recover_plugin_publications(self.cache, self.storage), (0, 0))
                recovery.assert_called_once_with(self.cache, self.storage)
                resume.set()
                self.assertTrue(retried.wait(5))
            finally:
                resume.set()
                worker.stop()
                worker.join(5)
        self.assertFalse(worker.is_alive())

    def test_server_starts_with_scheduler_disabled_while_recovery_is_blocked(self):
        data = self.cache.db_path.parent
        self.storage.mkdir()
        docs = data / "docs"
        docs.mkdir()
        (data / "config.json").write_text(json.dumps({
            "storage_path": str(self.storage),
            "host": "127.0.0.1",
            "scheduler_enabled": False,
            "access_analytics_enabled": False,
            "secret_key": "test-only-recovery-secret",
            "upload_auth": {"username": "recovery-test", "password": "test-only-recovery-password"},
        }), encoding="utf-8")
        environment = {name: value for name, value in os.environ.items()
                       if not name.startswith("COLORVISION_") and name != "WERKZEUG_RUN_MAIN"}
        environment.update(COLORVISION_WEB_DATA_DIR=str(data), COLORVISION_WEB_DOCS_DIR=str(docs))
        program = """
import runpy
from threading import Event, current_thread
from unittest.mock import patch

from flask import Flask
from services.plugin_publication_recovery import PluginPublicationRecoveryWorker

recovery_started = Event()
listener_checked = Event()
active_workers = []

def blocked_recovery(*_):
    worker = current_thread()
    assert isinstance(worker, PluginPublicationRecoveryWorker)
    active_workers.append(worker)
    recovery_started.set()
    assert listener_checked.wait(5), 'the app waited for artifact recovery before entering Flask.run'
    return (1, 0)

def listen(app, **_):
    assert recovery_started.wait(5), 'recovery did not start with the scheduler disabled'
    with app.test_client() as client:
        assert client.get('/api/health').status_code == 200
    listener_checked.set()

try:
    with (
        patch('services.plugin_publication_recovery.recover_plugin_publications', side_effect=blocked_recovery),
        patch('services.scheduler.SchedulerThread.start', side_effect=AssertionError('scheduler is disabled')),
        patch('services.runtime_logging.install_runtime_logging', return_value='test log'),
        patch.object(Flask, 'run', autospec=True, side_effect=listen),
    ):
        runpy.run_path('app.py', run_name='__main__')
finally:
    listener_checked.set()
    for worker in active_workers:
        worker.stop()
        worker.join(5)
"""
        result = subprocess.run(
            [sys.executable, "-c", program], cwd=Path(__file__).resolve().parent,
            env=environment, capture_output=True, text=True, timeout=20,
        )
        self.assertEqual(result.returncode, 0, result.stderr)

    def test_pending_recovery_defers_only_plugin_scheduler_work(self):
        from services.scheduler import _CatalogCheck, _run_plugin_index_check, _run_startup_check

        journal = PluginPublicationJournal.begin(self.cache, self.storage, "Fixture")
        journal.claim()
        journal.release_owner()
        with (
            patch("services.plugin_publication_recovery.recover_plugin_publications", side_effect=AssertionError("scheduler must not recover files")),
            patch("plugin_marketplace.scan_plugin_catalog", side_effect=AssertionError("pending plugin storage must not be scanned")),
            patch("services.artifact_index.startup_check_all_indexes", return_value="artifacts verified"),
            patch("services.scheduler._check_spectrum_tool_snapshot", return_value=_CatalogCheck("Spectrum verified")),
        ):
            with self.assertRaisesRegex(OSError, "Plugin publication recovery is pending"):
                _run_plugin_index_check(self.cache, self.storage, self.cache.get_db)
            results = _run_startup_check(self.cache, self.storage, self.cache.get_db)
        self.assertIn("plugins: kept previous index", results)
        self.assertIn("artifacts verified", results)
        self.assertIn("Spectrum verified", results)

    def test_backfill_skips_plugin_with_pending_publication_even_for_current_owner(self):
        from services.plugin_icon_snapshot import backfill_plugin_icons
        from services.plugin_index import refresh_all_plugin_index
        from services.plugin_package_requirements import backfill_package_requirements

        plugin_dir = self.storage / "Plugins" / "Fixture"
        plugin_dir.mkdir(parents=True)
        (plugin_dir / "LATEST_RELEASE").write_text("1.0.0", encoding="utf-8")
        (plugin_dir / "Fixture-1.0.0.cvxp").write_bytes(b"published bytes")
        self.assertEqual(refresh_all_plugin_index(self.cache, self.storage)["status"], "ready")
        with closing(self.cache.get_db()) as db, db:
            db.execute("DELETE FROM plugin_icon_snapshot")
            db.execute("DELETE FROM plugin_package_requirements")
        journal = PluginPublicationJournal.begin(self.cache, self.storage, "Fixture")
        journal.claim()
        self.assertFalse(has_unrecovered_plugin_publications(self.cache, self.storage))

        with (
            patch("services.plugin_icon_snapshot.capture_plugin_icon", side_effect=AssertionError("pending icon was read")),
            patch("services.plugin_package_requirements._capture_package_requirement", side_effect=AssertionError("pending package was read")),
        ):
            self.assertEqual(backfill_plugin_icons(self.cache, self.storage), 0)
            self.assertEqual(backfill_package_requirements(self.cache, self.storage), 0)

    def test_windows_journal_uses_same_volume_identity_across_device_widths(self):
        from storage_uploads import _publication_file_identity

        path = self.storage / "fixture.cvxp"
        attributes = SimpleNamespace(st_dev=0xD0D31B45, st_mode=stat.S_IFREG, st_ino=42, st_size=5, st_mtime_ns=10)
        with patch("storage_uploads.os.name", "nt"), patch.object(Path, "lstat", return_value=attributes):
            narrow = _publication_file_identity(path)
            attributes.st_dev |= 0xD6D0CB6000000000
            wide = _publication_file_identity(path)
        self.assertEqual(narrow, wide)

    def test_pending_claim_excludes_other_publishers_for_the_same_plugin(self):
        first = PluginPublicationJournal.begin(self.cache, self.storage, "Fixture")
        retry = PluginPublicationJournal.begin(self.cache, self.storage, "fixture")
        other = PluginPublicationJournal.begin(self.cache, self.storage, "Other")
        first.claim()
        with self.assertRaises(PluginPublicationRecoveryError):
            retry.claim()
        other.claim()

        self.assertFalse(has_unrecovered_plugin_publications(self.cache, self.storage))
        self.assertTrue(has_pending_plugin_publication(self.cache, self.storage, "fixture"))
        self.assertFalse(has_pending_plugin_publication(self.cache, self.storage, "Fixture", excluding=first.transaction_id))
        first.release_owner()
        self.assertTrue(has_unrecovered_plugin_publications(self.cache, self.storage))
        first.mark_rolled_back()
        retry.claim()

    def test_detached_storage_does_not_acknowledge_undo_for_absent_files(self):
        journal = PluginPublicationJournal.begin(self.cache, self.storage, "Fixture")
        journal.claim()
        operation = {
            "kind": "replace", "target": "Plugins/Fixture/Fixture-1.0.0.cvxp",
            "after": "1:2:30:4", "before": None, "backup": None, "saved": None,
        }
        journal.record_undo(operation)
        journal.release_owner()
        self.storage.mkdir()

        self.assertEqual(recover_plugin_publications(self.cache, self.storage), (0, 1))
        self.assertEqual(journal.snapshot(), ("pending", [operation]))
        self.assertFalse((self.storage / "Plugins").exists())

    def test_commit_receipt_obeys_index_transaction(self):
        journal = PluginPublicationJournal.begin(self.cache, self.storage, "Fixture")
        journal.claim()
        operation = {"kind": "mkdir", "target": "Plugins/Fixture", "backup": None}
        journal.record_undo(operation)
        with closing(self.cache.get_db()) as db:
            db.execute("BEGIN")
            mark_plugin_publication_committed(db, self.storage, journal.plugin_id, journal.transaction_id)
            db.rollback()
        self.assertEqual(journal.snapshot(), ("pending", [operation]))

        with closing(self.cache.get_db()) as db, db:
            mark_plugin_publication_committed(db, self.storage, journal.plugin_id, journal.transaction_id)
        self.assertEqual(journal.snapshot(), ("committed", [operation]))
        self.assertFalse(has_pending_plugin_publication(self.cache, self.storage, "Fixture"))

    def test_undo_progress_survives_repeated_recovery(self):
        journal = PluginPublicationJournal.begin(self.cache, self.storage, "Fixture")
        journal.claim()
        first = {"kind": "mkdir", "target": "Plugins/Fixture", "backup": None}
        second = {"kind": "replace", "target": "Plugins/Fixture/LATEST_RELEASE", "backup": None}
        journal.record_undo(first)
        journal.record_undo(second)
        journal.undo_completed()
        image = PluginPublicationJournal(self.cache, journal.storage_key, journal.plugin_id, journal.transaction_id)
        self.assertEqual(image.snapshot(), ("pending", [first]))
        image.undo_completed()
        image.mark_rolled_back()
        image.remove()
        with self.assertRaises(PluginPublicationRecoveryError):
            image.snapshot()
