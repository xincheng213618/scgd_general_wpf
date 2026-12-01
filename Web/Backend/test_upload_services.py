import io
import os
import tempfile
import unittest
from contextlib import closing
from pathlib import Path
from unittest.mock import patch

from werkzeug.exceptions import Forbidden

from db_cache import CacheManager
from package_publish import (
    extract_package_version,
    load_manifest,
    persist_plugin_metadata,
    update_latest_release_file,
    validate_html_upload_request,
)
from plugin_marketplace import reconcile_plugin_package_history
from services.plugin_publication_recovery import (
    PluginPublicationJournal,
    PluginPublicationRecoveryError,
    mark_plugin_publication_committed,
)
from storage_uploads import (
    UploadTooLargeError,
    UploadWorkflowError,
    is_plugin_first_release_pending,
    publish_plugin_files,
    recover_plugin_publication_files,
    store_legacy_upload,
)
from storage_paths import normalize_relative_path


class _FakeUpload:
    def __init__(self, filename: str, payload: bytes = b"payload"):
        self.filename = filename
        self._payload = payload

    def save(self, target_path: str) -> None:
        Path(target_path).write_bytes(self._payload)


class UploadServiceTests(unittest.TestCase):
    def setUp(self):
        self.temp_dir = tempfile.TemporaryDirectory()
        self.storage = Path(self.temp_dir.name) / "storage"
        (self.storage / "Plugins").mkdir(parents=True, exist_ok=True)

    def tearDown(self):
        self.temp_dir.cleanup()

    @staticmethod
    def _sanitize_filename(filename: str) -> str:
        return Path(filename).name

    @staticmethod
    def _validate_plugin_id(plugin_id: str) -> bool:
        return plugin_id.replace("_", "").replace("-", "").isalnum()

    @staticmethod
    def _validate_version(version: str) -> bool:
        parts = version.split(".")
        return bool(version) and all(part.isdigit() for part in parts)

    @staticmethod
    def _version_tuple(version: str) -> tuple[int, ...]:
        return tuple(int(part) for part in version.split(".") if part.isdigit())

    def test_validate_html_upload_request_infers_plugin_id(self):
        upload = _FakeUpload("DemoPlugin-1.2.3.cvxp")

        request = validate_html_upload_request(
            upload,
            "",
            sanitize_filename=self._sanitize_filename,
            validate_plugin_id=self._validate_plugin_id,
            validate_version=self._validate_version,
        )

        self.assertEqual(request.plugin_id, "DemoPlugin")
        self.assertEqual(request.version, "1.2.3")
        self.assertEqual(request.safe_filename, "DemoPlugin-1.2.3.cvxp")

    def test_update_latest_release_file_promotes_new_version(self):
        plugin_dir = self.storage / "Plugins" / "DemoPlugin"
        plugin_dir.mkdir(parents=True, exist_ok=True)
        (plugin_dir / "LATEST_RELEASE").write_text("1.0.0", encoding="utf-8")

        selected = update_latest_release_file(
            plugin_dir, "1.2.3", read_text_file=lambda path: path.read_text(encoding="utf-8"),
            version_tuple=self._version_tuple,
        )

        self.assertEqual(selected, "1.2.3")
        self.assertEqual((plugin_dir / "LATEST_RELEASE").read_text(encoding="utf-8"), "1.2.3")

    def test_update_latest_release_file_does_not_downgrade(self):
        plugin_dir = self.storage / "Plugins" / "DemoPlugin"
        plugin_dir.mkdir(parents=True, exist_ok=True)
        latest_release = plugin_dir / "LATEST_RELEASE"
        latest_release.write_text("2.0.0", encoding="utf-8")

        selected = update_latest_release_file(
            plugin_dir, "1.9.9", read_text_file=lambda path: path.read_text(encoding="utf-8"),
            version_tuple=self._version_tuple,
        )

        self.assertEqual(selected, "2.0.0")
        self.assertEqual(latest_release.read_text(encoding="utf-8"), "2.0.0")

    def test_persist_plugin_metadata_writes_manifest_changelog_and_icon(self):
        plugin_dir = self.storage / "Plugins" / "MetaPlugin"
        plugin_dir.mkdir(parents=True, exist_ok=True)

        persist_plugin_metadata(
            plugin_dir,
            plugin_id="MetaPlugin",
            version="2.0.0",
            name="Meta Plugin",
            description="demo",
            author="copilot",
            category="Tools",
            requires_version="2026.03",
            changelog_text="## 2.0.0\n- added",
            icon_file=_FakeUpload("PackageIcon.png", b"png"),
            manifest_loader=load_manifest,
        )

        manifest = load_manifest(plugin_dir / "manifest.json")
        self.assertEqual(manifest["id"], "MetaPlugin")
        self.assertEqual(manifest["name"], "Meta Plugin")
        self.assertEqual(manifest["version"], "2.0.0")
        self.assertEqual(manifest["requires"], "2026.03")
        self.assertTrue((plugin_dir / "CHANGELOG.md").exists())
        self.assertTrue((plugin_dir / "PackageIcon.png").exists())

    def test_multipart_files_can_rollback_sidecars_and_both_retention_actions(self):
        plugin_id = "DemoPlugin"
        plugin_dir = self.storage / "Plugins" / plugin_id
        history = self.storage / "History" / "Plugins" / plugin_id
        plugin_dir.mkdir()
        history.mkdir(parents=True)
        original = {
            "manifest.json": b'{"name":"old"}',
            "PackageIcon.png": b"prior icon",
            "LATEST_RELEASE": b"1.0.0",
            "DemoPlugin-1.0.0.cvxp": b"active package",
            "DemoPlugin-2.0.0.cvxp": b"identical archive",
        }
        for name, contents in original.items():
            (plugin_dir / name).write_bytes(contents)
        (history / "DemoPlugin-2.0.0.cvxp").write_bytes(original["DemoPlugin-2.0.0.cvxp"])

        def prepare(active, staged):
            self.assertEqual(active, plugin_dir)
            (staged / "manifest.json").write_bytes(b'{"name":"new"}')
            (staged / "CHANGELOG.md").write_bytes(b"new changelog")
            (staged / "PackageIcon.png").write_bytes(b"new icon")
            (staged / "LATEST_RELEASE").write_bytes(b"3.0.0")

        def commit(files):
            self.assertEqual((plugin_dir / "LATEST_RELEASE").read_bytes(), b"3.0.0")
            self.assertEqual((plugin_dir / "DemoPlugin-3.0.0.cvxp").read_bytes(), b"new package")
            reconcile_plugin_package_history(
                self.storage.resolve(), plugin_id, keep_latest=1,
                move_package=files.move_package, remove_duplicate=files.remove_duplicate,
            )
            self.assertFalse((plugin_dir / "DemoPlugin-1.0.0.cvxp").exists())
            self.assertFalse((plugin_dir / "DemoPlugin-2.0.0.cvxp").exists())
            self.assertEqual((history / "DemoPlugin-1.0.0.cvxp").read_bytes(), b"active package")
            raise UploadWorkflowError("Index unavailable", 503)

        with self.assertRaises(UploadWorkflowError) as error:
            publish_plugin_files(
                self.storage, plugin_id, "DemoPlugin-3.0.0.cvxp", io.BytesIO(b"new package"), 1024,
                prepare_sidecars=prepare, commit=commit,
            )

        self.assertEqual(error.exception.status_code, 503)
        self.assertEqual({path.name: path.read_bytes() for path in plugin_dir.iterdir()}, original)
        self.assertEqual({path.name: path.read_bytes() for path in history.iterdir()}, {
            "DemoPlugin-2.0.0.cvxp": b"identical archive",
        })
        self.assertEqual(list((self.storage / ".plugin-upload-staging").iterdir()), [])

    def test_multipart_cleanup_removes_only_new_empty_plugin_directories(self):
        plugin_dir = self.storage / "Plugins" / "NewPlugin"
        history = self.storage / "History" / "Plugins" / "NewPlugin"
        error = UploadWorkflowError("Index unavailable", 503)

        def commit(files):
            files.move_package(plugin_dir.resolve() / "NewPlugin-1.0.0.cvxp", history.resolve() / "NewPlugin-1.0.0.cvxp")
            raise error

        with self.assertRaises(UploadWorkflowError) as caught:
            publish_plugin_files(
                self.storage, "NewPlugin", "NewPlugin-1.0.0.cvxp", io.BytesIO(b"package"), 1024,
                prepare_sidecars=lambda _active, _staged: None, commit=commit,
            )
        self.assertIs(caught.exception, error)
        self.assertFalse(plugin_dir.exists())
        self.assertFalse(history.exists())
        self.assertTrue((self.storage / "Plugins").is_dir())

    def test_multipart_retains_backup_if_restoring_previous_package_fails(self):
        plugin_dir = self.storage / "Plugins" / "DemoPlugin"
        plugin_dir.mkdir()
        target = plugin_dir / "DemoPlugin-1.0.0.cvxp"
        target.write_bytes(b"previous package")
        replace = os.replace

        def fail_restore(source, dest):
            if source.name.startswith(".backup-") and dest == target:
                raise PermissionError("previous package was locked")
            replace(source, dest)

        def commit(_files):
            raise UploadWorkflowError("Index unavailable", 503)

        with (
            patch("storage_uploads.os.replace", side_effect=fail_restore),
            self.assertLogs("storage_uploads", level="ERROR"),
            self.assertRaises(UploadWorkflowError),
        ):
            publish_plugin_files(
                self.storage, "DemoPlugin", target.name, io.BytesIO(b"new package"), 1024,
                prepare_sidecars=lambda _active, _staged: None, commit=commit,
            )
        backups = (self.storage / ".plugin-upload-staging").glob("publish-*/.backup-*")
        self.assertEqual([backup.read_bytes() for backup in backups], [b"previous package"])

    def test_multipart_rejects_hardlinked_sidecars_before_prepare_reads_them(self):
        plugin_dir = self.storage / "Plugins" / "DemoPlugin"
        plugin_dir.mkdir()
        external = self.storage / "other.json"
        external.write_bytes(b"private contents")
        (plugin_dir / "manifest.json").hardlink_to(external)

        with self.assertRaises(UploadWorkflowError) as error:
            publish_plugin_files(
                self.storage, "DemoPlugin", "DemoPlugin-1.0.0.cvxp", io.BytesIO(b"new package"), 1024,
                prepare_sidecars=self.fail, commit=self.fail,
            )
        self.assertEqual(error.exception.status_code, 403)
        self.assertFalse((plugin_dir / "DemoPlugin-1.0.0.cvxp").exists())
        self.assertEqual(external.read_bytes(), b"private contents")

    def _publication_journal(self, plugin_id="JournalPlugin"):
        cache = CacheManager(self.storage.parent / "publication.db")
        cache.init_db()
        return PluginPublicationJournal.begin(cache, self.storage, plugin_id)

    def test_pending_journal_repeats_recovery_safely_when_interrupted_after_move_inverse(self):
        journal = self._publication_journal()
        plugin_dir = self.storage.resolve() / "Plugins" / journal.plugin_id
        filename = f"{journal.plugin_id}-2.0.0.cvxp"
        target = plugin_dir / filename
        archive = self.storage.resolve() / "History" / "Plugins" / journal.plugin_id / filename
        plugin_dir.mkdir()
        target.write_bytes(b"previous version")

        def prepare(_active, staged):
            (staged / "LATEST_RELEASE").write_bytes(b"2.0.0")

        def interrupted(files):
            files.move_package(target, archive)
            raise SystemExit("interrupted before SQLite commit")

        with self.assertRaises(SystemExit):
            publish_plugin_files(
                self.storage, journal.plugin_id, filename, io.BytesIO(b"pending version"), 1024,
                prepare_sidecars=prepare, commit=interrupted, journal=journal,
            )
        self.assertEqual(journal.snapshot()[0], "pending")
        self.assertEqual(archive.read_bytes(), b"pending version")

        with patch.object(PluginPublicationJournal, "undo_completed", side_effect=SystemExit("interrupted before moving cursor")):
            with self.assertRaises(SystemExit):
                recover_plugin_publication_files(self.storage, journal)
        self.assertEqual(target.read_bytes(), b"pending version")
        self.assertFalse(archive.exists())

        self.assertEqual(recover_plugin_publication_files(self.storage, journal), "rolled_back")
        self.assertEqual(target.read_bytes(), b"previous version")
        self.assertFalse((plugin_dir / "LATEST_RELEASE").exists())
        self.assertFalse(archive.parent.exists())
        self.assertEqual(list((self.storage / ".plugin-upload-staging").iterdir()), [])
        with self.assertRaises(PluginPublicationRecoveryError):
            journal.snapshot()

    def test_journal_can_repeat_copy_fallback_restore_after_cursor_interruption(self):
        journal = self._publication_journal()
        plugin_dir = self.storage / "Plugins" / journal.plugin_id
        plugin_dir.mkdir()
        target = plugin_dir / f"{journal.plugin_id}-1.0.0.cvxp"
        target.write_bytes(b"original")

        def interrupted(_files):
            raise SystemExit("interrupted before commit")

        with patch("storage_uploads.os.link", side_effect=OSError("link unsupported")):
            with self.assertRaises(SystemExit):
                publish_plugin_files(
                    self.storage, journal.plugin_id, target.name, io.BytesIO(b"modified"), 1024,
                    prepare_sidecars=lambda *_: None, commit=interrupted, journal=journal,
                )
            with patch.object(PluginPublicationJournal, "undo_completed", side_effect=SystemExit("cursor unchanged")):
                with self.assertRaises(SystemExit):
                    recover_plugin_publication_files(self.storage, journal)
            self.assertEqual(target.read_bytes(), b"original")
            self.assertEqual(recover_plugin_publication_files(self.storage, journal), "rolled_back")
        self.assertEqual(target.read_bytes(), b"original")

    def test_pending_intent_before_replacement_preserves_original_file(self):
        journal = self._publication_journal()
        plugin_dir = self.storage / "Plugins" / journal.plugin_id
        plugin_dir.mkdir()
        target = plugin_dir / f"{journal.plugin_id}-1.0.0.cvxp"
        target.write_bytes(b"original")

        with (
            patch("storage_uploads.os.replace", side_effect=SystemExit("interrupted before rename")),
            self.assertRaises(SystemExit),
        ):
            publish_plugin_files(
                self.storage, journal.plugin_id, target.name, io.BytesIO(b"modified"), 1024,
                prepare_sidecars=lambda *_: None, commit=self.fail, journal=journal,
            )
        self.assertEqual(len(journal.snapshot()[1]), 1)
        self.assertEqual(recover_plugin_publication_files(self.storage, journal), "rolled_back")
        self.assertEqual(target.read_bytes(), b"original")

    def test_committed_journal_recovery_keeps_new_files_after_process_interruption(self):
        journal = self._publication_journal()
        filename = f"{journal.plugin_id}-1.0.0.cvxp"
        target = self.storage / "Plugins" / journal.plugin_id / filename

        def commit_and_interrupt(_files):
            with closing(journal.cache.get_db()) as db, db:
                mark_plugin_publication_committed(db, self.storage, journal.plugin_id, journal.transaction_id)
            raise SystemExit("interrupted after SQLite commit")

        with self.assertRaises(SystemExit):
            publish_plugin_files(
                self.storage, journal.plugin_id, filename, io.BytesIO(b"committed version"), 1024,
                prepare_sidecars=lambda *_: None, commit=commit_and_interrupt, journal=journal,
            )
        self.assertEqual(journal.snapshot()[0], "committed")
        self.assertEqual(recover_plugin_publication_files(self.storage, journal), "committed")
        self.assertEqual(target.read_bytes(), b"committed version")
        with self.assertRaises(PluginPublicationRecoveryError):
            journal.snapshot()

    def test_recovery_rejects_unscoped_journal_paths_before_undoing_anything(self):
        journal = self._publication_journal()
        journal.claim()
        workspace = self.storage / ".plugin-upload-staging" / f"publish-{journal.transaction_id}"
        workspace.mkdir(parents=True)
        plugin_dir = self.storage / "Plugins" / journal.plugin_id
        plugin_dir.mkdir()
        journal.record_undo({"kind": "mkdir", "target": "Plugins/OtherPlugin"})
        journal.record_undo({"kind": "mkdir", "target": f"Plugins/{journal.plugin_id}"})

        with self.assertRaises(PluginPublicationRecoveryError):
            recover_plugin_publication_files(self.storage, journal)
        self.assertTrue(plugin_dir.is_dir())
        self.assertEqual(len(journal.snapshot()[1]), 2)

    def test_pending_recovery_defers_when_workspace_cannot_be_seen(self):
        journal = self._publication_journal()
        journal.claim()
        journal.record_undo({"kind": "mkdir", "target": f"Plugins/{journal.plugin_id}"})

        with self.assertRaisesRegex(PluginPublicationRecoveryError, "workspace is unavailable"):
            recover_plugin_publication_files(self.storage, journal)
        with self.assertRaises(FileNotFoundError):
            recover_plugin_publication_files(self.storage / "detached-volume", journal)
        self.assertEqual(journal.snapshot()[0], "pending")

    def test_store_legacy_upload_rejects_oversized_payload(self):
        with self.assertRaises(UploadTooLargeError):
            store_legacy_upload(
                storage=self.storage,
                raw_filepath="ColorVision/Plugins/DemoPlugin/DemoPlugin-1.0.0.cvxp",
                stream=io.BytesIO(b"0123456789"),
                max_size=4,
                normalize_relative_path=lambda value: value.replace("\\", "/").strip("/"),
                authorize_upload=lambda scope: None,
                validate_plugin_id=self._validate_plugin_id,
                extract_package_version=lambda filename, plugin_id: extract_package_version(
                    filename,
                    plugin_id,
                    sanitize_filename=self._sanitize_filename,
                    validate_version=self._validate_version,
                ),
                is_root_release_file=lambda path: False,
                reconcile_app_release_history=lambda: [],
                reconcile_plugin_package_history=lambda plugin_id: [],
                prune_update_packages=lambda storage: None,
                refresh_related_caches=lambda **kwargs: None,
            )

    def test_store_legacy_upload_rejects_invalid_plugin_package_filename(self):
        with self.assertRaises(UploadWorkflowError) as context:
            store_legacy_upload(
                storage=self.storage,
                raw_filepath="ColorVision/Plugins/DemoPlugin/bad-name.cvxp",
                stream=io.BytesIO(b"abc"),
                max_size=32,
                normalize_relative_path=lambda value: value.replace("\\", "/").strip("/"),
                authorize_upload=lambda scope: None,
                validate_plugin_id=self._validate_plugin_id,
                extract_package_version=lambda filename, plugin_id: extract_package_version(
                    filename,
                    plugin_id,
                    sanitize_filename=self._sanitize_filename,
                    validate_version=self._validate_version,
                ),
                is_root_release_file=lambda path: False,
                reconcile_app_release_history=lambda: [],
                reconcile_plugin_package_history=lambda plugin_id: [],
                prune_update_packages=lambda storage: None,
                refresh_related_caches=lambda **kwargs: None,
            )

        self.assertEqual(context.exception.status_code, 400)
        self.assertIn("Invalid plugin package filename", context.exception.message)

    def test_store_legacy_upload_rejects_case_variant_path_escape_without_side_effects(self):
        temp_root = Path(self.temp_dir.name)
        paths = (
            "ColorVision/../escaped-canonical.bin",
            r"cOlOrViSiOn\..\escaped-case-variant.bin",
        )

        for raw_filepath in paths:
            with self.subTest(raw_filepath=raw_filepath):
                effects: list[str] = []
                files_before = {
                    path.relative_to(temp_root).as_posix()
                    for path in temp_root.rglob("*")
                }

                with self.assertRaises(Forbidden):
                    store_legacy_upload(
                        storage=self.storage,
                        raw_filepath=raw_filepath,
                        stream=io.BytesIO(b"must-not-be-written"),
                        max_size=64,
                        normalize_relative_path=normalize_relative_path,
                        authorize_upload=lambda scope: effects.append(scope),
                        validate_plugin_id=self._validate_plugin_id,
                        extract_package_version=lambda filename, plugin_id: None,
                        is_root_release_file=lambda path: effects.append("root-release") or False,
                        reconcile_app_release_history=lambda: effects.append("app-history") or [],
                        reconcile_plugin_package_history=lambda plugin_id: effects.append("plugin-history") or [],
                        prune_update_packages=lambda storage: effects.append("prune"),
                        refresh_related_caches=lambda **kwargs: effects.append("refresh"),
                        on_upload_complete=lambda normalized: effects.append("complete"),
                    )

                files_after = {
                    path.relative_to(temp_root).as_posix()
                    for path in temp_root.rglob("*")
                }
                escaped_name = Path(raw_filepath.replace("\\", "/")).name
                self.assertFalse((temp_root / escaped_name).exists())
                self.assertEqual(files_after, files_before)
                self.assertEqual(effects, [])

    def test_store_legacy_upload_normalizes_windows_update_paths_and_prunes(self):
        events: list[tuple[str, object]] = []

        result = store_legacy_upload(
            storage=self.storage,
            raw_filepath=r"ColorVision\Update\ColorVision-Update-[1.2.3.4].cvx",
            stream=io.BytesIO(b"incremental"),
            max_size=64,
            normalize_relative_path=lambda value: value.replace("\\", "/").strip("/"),
            authorize_upload=lambda scope: events.append(("authorize", scope)),
            validate_plugin_id=self._validate_plugin_id,
            extract_package_version=lambda filename, plugin_id: extract_package_version(
                filename,
                plugin_id,
                sanitize_filename=self._sanitize_filename,
                validate_version=self._validate_version,
            ),
            is_root_release_file=lambda path: False,
            reconcile_app_release_history=lambda: [],
            reconcile_plugin_package_history=lambda plugin_id: [],
            prune_update_packages=lambda storage: events.append(("prune", storage)),
            refresh_related_caches=lambda **kwargs: events.append(("refresh", kwargs["relative_path"])),
        )

        expected_path = self.storage / "Update" / "ColorVision-Update-[1.2.3.4].cvx"
        self.assertEqual(result.normalized_path, "Update/ColorVision-Update-[1.2.3.4].cvx")
        self.assertEqual(result.target, expected_path)
        self.assertTrue(expected_path.exists())
        self.assertEqual(events, [
            ("authorize", "release:publish"),
            ("prune", self.storage),
            ("refresh", "Update/ColorVision-Update-[1.2.3.4].cvx"),
        ])

    def _upload_latest_release(
        self,
        payload,
        publish,
        events,
        *,
        filepath="ColorVision/LATEST_RELEASE",
        max_size=1024,
    ):
        return store_legacy_upload(
            storage=self.storage,
            raw_filepath=filepath,
            stream=io.BytesIO(payload),
            max_size=max_size,
            normalize_relative_path=normalize_relative_path,
            authorize_upload=lambda scope: events.append(("authorize", scope)),
            validate_plugin_id=self._validate_plugin_id,
            extract_package_version=lambda filename, plugin_id: None,
            is_root_release_file=lambda path: False,
            reconcile_app_release_history=lambda: [],
            reconcile_plugin_package_history=lambda plugin_id: [],
            prune_update_packages=lambda storage: None,
            refresh_related_caches=lambda **kwargs: events.append(("refresh", kwargs["relative_path"])),
            on_upload_complete=lambda path: events.append(("complete", path)),
            publish_latest_version=publish,
        )

    def test_store_latest_release_commits_and_preserves_legacy_marker_contents(self):
        marker = self.storage / "LATEST_RELEASE"
        marker.write_bytes(b"1.2.3.4")
        payload = b" 1.2.3.5\r\n"
        events = []

        def publish(version):
            events.append(("publish", version))
            self.assertEqual(marker.read_bytes(), payload)

        result = self._upload_latest_release(payload, publish, events)

        self.assertEqual(result.normalized_path, "LATEST_RELEASE")
        self.assertEqual(result.target, marker)
        self.assertEqual(result.bytes_written, len(payload))
        self.assertEqual(marker.read_bytes(), payload)
        self.assertEqual(set(self.storage.iterdir()), {self.storage / "Plugins", marker})
        self.assertEqual(events, [
            ("authorize", "release:publish"),
            ("publish", "1.2.3.5"),
            ("refresh", "LATEST_RELEASE"),
            ("complete", "LATEST_RELEASE"),
        ])

    def test_store_latest_release_rejects_bad_markers_before_publication(self):
        marker = self.storage / "LATEST_RELEASE"
        marker.write_bytes(b"1.2.3.4")
        for payload, max_size, status in (
            (b"\xff", 1024, 400),
            (b"1.2.3-preview", 1024, 400),
            (b"1.2.3\n1.2.4", 1024, 400),
            (b"   ", 1024, 400),
            (b"1" * 257, 1024, 413),
            (b"1.2.3.5", 4, 413),
        ):
            with self.subTest(payload=payload, max_size=max_size):
                events = []
                with self.assertRaises(UploadWorkflowError) as context:
                    self._upload_latest_release(payload, self.fail, events, max_size=max_size)
                self.assertEqual(context.exception.status_code, status)
                self.assertEqual(marker.read_bytes(), b"1.2.3.4")
                self.assertEqual(events, [("authorize", "release:publish")])

    def test_store_latest_release_rolls_back_when_publication_fails(self):
        marker = self.storage / "LATEST_RELEASE"
        rejection = UploadWorkflowError("Release package is unavailable", 409)

        def publish(version):
            self.assertEqual(version, "1.2.3.5")
            self.assertEqual(marker.read_bytes(), b"1.2.3.5")
            raise rejection

        for previous in (None, b"1.2.3.4\n"):
            with self.subTest(previous=previous):
                if previous is not None:
                    marker.write_bytes(previous)
                paths_before = set(self.storage.iterdir())
                events = []
                with self.assertRaises(UploadWorkflowError) as context:
                    self._upload_latest_release(b"1.2.3.5", publish, events)
                self.assertIs(context.exception, rejection)
                self.assertEqual(events, [("authorize", "release:publish")])
                self.assertEqual(set(self.storage.iterdir()), paths_before)
                if previous is not None:
                    self.assertEqual(marker.read_bytes(), previous)

    def test_store_latest_release_rejects_alternate_marker_paths(self):
        marker = self.storage / "LATEST_RELEASE"
        marker.write_bytes(b"1.2.3.4")
        alias = self.storage / "Plugins" / "alias"
        alias.hardlink_to(marker)
        for filepath in (
            "ColorVision/latest_release",
            "ColorVision/./LATEST_RELEASE",
            "ColorVision/LATEST_RELEASE ",
            "ColorVision/Plugins/alias",
        ):
            with self.subTest(filepath=filepath):
                events = []
                with self.assertRaises(UploadWorkflowError) as context:
                    self._upload_latest_release(b"1.2.3.5", self.fail, events, filepath=filepath)
                self.assertEqual(context.exception.status_code, 403)
                self.assertEqual(marker.read_bytes(), b"1.2.3.4")
                self.assertEqual(events, [])

    def _upload_plugin_file(self, filepath, stream, publish, events, *, max_size=1024, authorize=None, ensure_writable=None):
        return store_legacy_upload(
            storage=self.storage,
            raw_filepath=filepath,
            stream=stream,
            max_size=max_size,
            normalize_relative_path=normalize_relative_path,
            authorize_upload=authorize or (lambda scope: events.append(("authorize", scope))),
            validate_plugin_id=self._validate_plugin_id,
            extract_package_version=lambda filename, plugin_id: extract_package_version(
                filename, plugin_id, sanitize_filename=self._sanitize_filename, validate_version=self._validate_version,
            ),
            reconcile_plugin_package_history=lambda plugin_id: events.append(("reconcile", plugin_id)) or [],
            refresh_related_caches=lambda **kwargs: events.append(("refresh", kwargs["relative_path"])),
            on_upload_complete=lambda path: events.append(("complete", path)),
            publish_plugin_version=publish,
            ensure_plugin_writable=ensure_writable,
        )

    def test_plugin_marker_commits_with_plugin_scope_and_only_one_publication_callback(self):
        path = "Plugins/DemoPlugin/LATEST_RELEASE"
        marker = self.storage / path
        raw_payload = b" 2.0.1\r\n"
        events = []

        def publish(plugin_id, version):
            self.assertEqual(marker.read_bytes(), raw_payload)
            events.append((plugin_id, version))

        result = self._upload_plugin_file(r"ColorVision\Plugins\DemoPlugin\LATEST_RELEASE", io.BytesIO(raw_payload), publish, events)

        self.assertEqual(result.target, marker)
        self.assertEqual(result.bytes_written, len(raw_payload))
        self.assertEqual(events, [("authorize", "plugin:publish"), ("DemoPlugin", "2.0.1"), ("refresh", path)])
        self.assertEqual(list((self.storage / ".plugin-upload-staging").iterdir()), [])

    def test_failed_plugin_marker_publication_restores_previous_marker_and_keeps_uploaded_package(self):
        path = "Plugins/DemoPlugin/LATEST_RELEASE"
        marker = self.storage / path
        marker.parent.mkdir()
        package = marker.with_name("DemoPlugin-2.0.0.cvxp")
        package.write_bytes(b"staged package")

        def unavailable(plugin_id, version):
            self.assertEqual((plugin_id, version), ("DemoPlugin", "2.0.0"))
            self.assertEqual(marker.read_bytes(), b"2.0.0")
            raise UploadWorkflowError("Index unavailable", 503)

        for previous in (None, b"1.0.0\n"):
            with self.subTest(previous=previous):
                if previous is not None:
                    marker.write_bytes(previous)
                events = []
                with self.assertRaises(UploadWorkflowError) as context:
                    self._upload_plugin_file(path, io.BytesIO(b"2.0.0"), unavailable, events)
                self.assertEqual(context.exception.status_code, 503)
                self.assertEqual(events, [("authorize", "plugin:publish")])
                self.assertEqual(package.read_bytes(), b"staged package")
                if previous is None:
                    self.assertFalse(marker.exists())
                else:
                    self.assertEqual(marker.read_bytes(), previous)
                self.assertEqual(list((self.storage / ".plugin-upload-staging").iterdir()), [])

    def test_plugin_marker_rejects_invalid_payload_and_paths_before_creating_plugin_directory(self):
        for filepath, payload, status in (
            ("Plugins/DemoPlugin/latest_release", b"2.0.0", 403),
            ("plugins/DemoPlugin/LATEST_RELEASE", b"2.0.0", 403),
            ("Plugins/DemoPlugin/./LATEST_RELEASE", b"2.0.0", 403),
            ("Plugins/DemoPlugin/LATEST_RELEASE ", b"2.0.0", 403),
            ("Plugins/DemoPlugin/LATEST_RELEASE", b"\xff", 400),
            ("Plugins/DemoPlugin/LATEST_RELEASE", b"2.0.0-preview", 400),
            ("Plugins/DemoPlugin/LATEST_RELEASE", b"2" * 257, 413),
        ):
            with self.subTest(filepath=filepath, status=status):
                with self.assertRaises(UploadWorkflowError) as context:
                    self._upload_plugin_file(filepath, io.BytesIO(payload), self.fail, [])
                self.assertEqual(context.exception.status_code, status)
                self.assertFalse((self.storage / "Plugins" / "DemoPlugin").exists())
                self.assertFalse((self.storage / ".plugin-upload-staging").exists())

    def test_plugin_marker_hardlink_and_alias_are_rejected(self):
        path = "Plugins/DemoPlugin/LATEST_RELEASE"
        marker = self.storage / path
        marker.parent.mkdir()
        marker.write_bytes(b"1.0.0")
        alias = marker.with_name("marker-alias")
        alias.hardlink_to(marker)

        for filepath in (path, alias.relative_to(self.storage).as_posix()):
            with self.subTest(filepath=filepath):
                with self.assertRaises(UploadWorkflowError) as context:
                    self._upload_plugin_file(filepath, io.BytesIO(b"2.0.0"), self.fail, [])
                self.assertEqual(context.exception.status_code, 403)
                self.assertEqual(marker.read_bytes(), b"1.0.0")

    def test_unauthorized_plugin_marker_does_not_create_storage(self):
        def deny(scope):
            self.assertEqual(scope, "plugin:publish")
            raise Forbidden()

        with self.assertRaises(Forbidden):
            self._upload_plugin_file("Plugins/DemoPlugin/LATEST_RELEASE", io.BytesIO(b"2.0.0"), self.fail, [], authorize=deny)
        self.assertFalse((self.storage / "Plugins" / "DemoPlugin").exists())
        self.assertFalse((self.storage / ".plugin-upload-staging").exists())

    def test_raw_plugin_mutations_respect_pending_journal_fence(self):
        def deny(plugin_id):
            self.assertEqual(plugin_id, "DemoPlugin")
            raise UploadWorkflowError("A publication still needs recovery", 503)

        for path in (
            "Plugins/DemoPlugin/LATEST_RELEASE",
            "Plugins/DemoPlugin/DemoPlugin-1.0.0.cvxp",
            "Plugins/DemoPlugin/manifest.json",
            "History/Plugins/DemoPlugin/DemoPlugin-1.0.0.cvxp",
        ):
            with self.subTest(path=path), self.assertRaises(UploadWorkflowError) as blocked:
                self._upload_plugin_file(path, io.BytesIO(b"1.0.0"), self.fail, [], ensure_writable=deny)
            self.assertEqual(blocked.exception.status_code, 503)
            self.assertFalse((self.storage / path).exists())

    def test_plugin_package_with_existing_current_or_archived_version_needs_no_first_release_marker(self):
        for root, plugin_id in (("Plugins", "CurrentPlugin"), ("History/Plugins", "ArchivedPlugin")):
            with self.subTest(root=root):
                prior = self.storage / root / plugin_id / f"{plugin_id}-1.0.0.cvxp"
                prior.parent.mkdir(parents=True)
                prior.write_bytes(b"existing version")
                path = f"Plugins/{plugin_id}/{plugin_id}-2.0.0.cvxp"
                self._upload_plugin_file(path, io.BytesIO(b"next version"), self.fail, [])
                self.assertFalse(is_plugin_first_release_pending(self.storage, plugin_id))

    def test_plugin_marker_stays_committed_when_pending_cleanup_fails(self):
        root = "Plugins/DemoPlugin"
        self._upload_plugin_file(f"{root}/DemoPlugin-1.0.0.cvxp", io.BytesIO(b"package"), self.fail, [])
        self.assertTrue(is_plugin_first_release_pending(self.storage, "DemoPlugin"))
        original_unlink = Path.unlink

        def deny_pending(path, missing_ok=False):
            if path.suffix == ".pending":
                raise PermissionError("pending file in use")
            return original_unlink(path, missing_ok=missing_ok)

        with (
            patch.object(Path, "unlink", deny_pending),
            self.assertLogs("storage_uploads", level="WARNING"),
        ):
            self._upload_plugin_file(f"{root}/LATEST_RELEASE", io.BytesIO(b"1.0.0"), lambda *_: None, [])
        self.assertEqual((self.storage / root / "LATEST_RELEASE").read_bytes(), b"1.0.0")
        self.assertTrue(is_plugin_first_release_pending(self.storage, "DemoPlugin"))

    def test_archived_plugin_version_requires_identical_bytes_before_any_replace(self):
        filename = "DemoPlugin-1.0.0.cvxp"
        archive = self.storage / "History" / "Plugins" / "DemoPlugin" / filename
        target = self.storage / "Plugins" / "DemoPlugin" / filename
        for path in (archive, target):
            path.parent.mkdir(parents=True)
        archive.write_bytes(b"archive")
        target.write_bytes(b"current bytes")
        upload = target.relative_to(self.storage).as_posix()

        with (
            patch("storage_uploads._compute_file_hash", side_effect=AssertionError("size mismatch should skip hashing")),
            self.assertRaises(UploadWorkflowError) as different_size,
        ):
            self._upload_plugin_file(upload, io.BytesIO(b"different length"), self.fail, [])
        self.assertEqual(different_size.exception.status_code, 409)

        with self.assertRaises(UploadWorkflowError) as equal_size:
            self._upload_plugin_file(upload, io.BytesIO(b"changed"), self.fail, [])
        self.assertEqual(equal_size.exception.status_code, 409)

        with (
            patch("storage_uploads._compute_file_hash", return_value=None),
            self.assertLogs("storage_uploads", level="WARNING"),
            self.assertRaises(UploadWorkflowError) as unavailable,
        ):
            self._upload_plugin_file(upload, io.BytesIO(b"archive"), self.fail, [])
        self.assertEqual(unavailable.exception.status_code, 503)
        self.assertEqual(archive.read_bytes(), b"archive")
        self.assertEqual(target.read_bytes(), b"current bytes")

        replay = self._upload_plugin_file(upload, io.BytesIO(b"archive"), self.fail, [])
        self.assertEqual(replay.bytes_written, len(b"archive"))
        self.assertEqual(archive.read_bytes(), b"archive")
        self.assertEqual(target.read_bytes(), b"archive")

    def test_plugin_package_stream_failure_preserves_existing_bytes_and_success_keeps_marker(self):
        path = "Plugins/DemoPlugin/DemoPlugin-2.0.0.cvxp"
        package = self.storage / path
        package.parent.mkdir()
        package.write_bytes(b"previous package")
        marker = package.with_name("LATEST_RELEASE")
        marker.write_bytes(b"1.0.0")
        events = []

        with self.assertRaises(UploadTooLargeError):
            self._upload_plugin_file(path, io.BytesIO(b"incomplete package"), self.fail, events, max_size=5)

        with self.assertRaises(UploadWorkflowError) as empty:
            self._upload_plugin_file(path, io.BytesIO(b""), self.fail, events)
        self.assertEqual(empty.exception.status_code, 409)

        class BrokenStream(io.BytesIO):
            def read(self, size=-1):
                if self.tell() > 0:
                    raise OSError("client disconnected")
                return super().read(size)

        with self.assertRaisesRegex(OSError, "client disconnected"):
            self._upload_plugin_file(path, BrokenStream(b"partial write"), self.fail, events)

        self.assertEqual(package.read_bytes(), b"previous package")
        self.assertEqual(events, [("authorize", "plugin:publish")] * 3)
        events.clear()

        with patch("storage_uploads.shutil.copy2", side_effect=AssertionError("must not duplicate a whole package")):
            result = self._upload_plugin_file(path, io.BytesIO(b"new package"), self.fail, events)
        self.assertEqual(result.bytes_written, len(b"new package"))
        self.assertEqual(package.read_bytes(), b"new package")
        self.assertEqual(marker.read_bytes(), b"1.0.0")
        self.assertEqual(events, [("authorize", "plugin:publish"), ("reconcile", "DemoPlugin"), ("refresh", path), ("complete", path)])
        self.assertEqual(list((self.storage / ".plugin-upload-staging").iterdir()), [])


if __name__ == "__main__":
    unittest.main()



