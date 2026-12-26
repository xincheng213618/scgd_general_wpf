from __future__ import annotations

import errno
import hashlib
import json
import os
import tempfile
import unittest
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone
from pathlib import Path
from threading import Barrier
from unittest.mock import patch

from feedback_service import (
    FeedbackValidationError, attachment_name, build_feedback_id, prepare_feedback_metadata, save_feedback,
    write_feedback_json,
)
from services.feedback_admin import get_feedback_detail, query_feedback, resolve_feedback_attachment
from services.feedback_uploads import handle_upload
from storage_paths import sanitize_filename


class _Files(dict):
    def getlist(self, key):
        return self[key]


class _Upload:
    def __init__(self, filename: str, payload: bytes):
        self.filename = filename
        self.payload = payload

    def save(self, path: str):
        Path(path).write_bytes(self.payload)


class FeedbackServiceTests(unittest.TestCase):
    def setUp(self):
        self._temp = tempfile.TemporaryDirectory()
        self.storage = Path(self._temp.name)

    def tearDown(self):
        self._temp.cleanup()

    @staticmethod
    def _sanitize(value: str) -> str:
        return Path(value).name.replace("?", "_")

    def _save(self, *, form=None, uploads=None, **kwargs):
        return save_feedback(
            self.storage,
            form=form or {"message": "diagnostics"},
            files=_Files({"files": uploads or []}),
            remote_addr="127.0.0.1",
            max_feedback_files=10,
            max_feedback_field_length=4000,
            sanitize_filename=self._sanitize,
            hash_ip=lambda value: "hashed-ip" if value else "",
            **kwargs,
        )

    def _open_upload(self, key, machine, content=b"", *, require_existing=False):
        manifest = {"machineName": machine, "files": [
            {"name": "trace.log", "size": len(content), "sha256": hashlib.sha256(content).hexdigest()},
        ]}
        metadata = prepare_feedback_metadata(form=manifest, remote_addr=None, max_feedback_field_length=4000,
                                             hash_ip=lambda _: "")
        return handle_upload(self.storage, key, None, manifest=manifest, metadata=metadata,
                             sanitize_filename=self._sanitize, require_existing=require_existing)

    @staticmethod
    def _interrupt_publication(target):
        rename = Path.rename

        def fail_publish(source, destination):
            if destination == target:
                raise OSError(errno.EXDEV, "separate volumes")
            return rename(source, destination)

        return patch.object(Path, "rename", fail_publish)

    def test_feedback_id_uses_explicit_beijing_time_and_a_unique_machine_independent_identifier(self):
        now = datetime(2026, 9, 15, 16, 30, tzinfo=timezone.utc)
        feedback_id = build_feedback_id(
            now,
            message="test",
            user_name="operator",
            machine_name="Win KAGV/测试?" + "x" * 80,
        )

        self.assertRegex(feedback_id, r"^20260916_003000_BJT_[0-9a-f]{12}$")
        self.assertLessEqual(len(feedback_id), 80)
        self.assertNotEqual(feedback_id, build_feedback_id(
            now,
            message="test",
            user_name="operator",
            machine_name="Win KAGV/测试?" + "x" * 80,
        ))

    def test_verified_owner_and_structured_machine_metadata_are_persisted(self):
        result = self._save(
            form={
                "message": "screen is blank",
                "userName": "client supplied name",
                "machineName": "ARVR-STATION-07",
                "machineInfo": "ARVR-STATION-07 / Windows 11",
                "clientSubmittedAt": "2026-09-16T14:40:38+08:00",
            },
            owner_user_id=42,
            owner_username="verified-account",
        )

        metadata = json.loads((result.feedback_dir / "feedback.json").read_text("utf-8"))
        self.assertEqual(metadata["ownerUserId"], 42)
        self.assertEqual(metadata["ownerUsername"], "verified-account")
        self.assertEqual(metadata["machineName"], "ARVR-STATION-07")
        self.assertEqual(metadata["clientSubmittedAt"], "2026-09-16T06:40:38+00:00")
        self.assertTrue(metadata["serverReceivedAt"].endswith("+00:00"))
        self.assertEqual(result.feedback_dir.parent, self.storage / "Feedback" / "ARVR-STATION-07")

    def test_client_cannot_smuggle_owner_fields_or_internal_metadata_files(self):
        result = self._save(
            form={"message": "test", "ownerUserId": "999", "ownerUsername": "forged"},
        )
        metadata = json.loads((result.feedback_dir / "feedback.json").read_text("utf-8"))
        self.assertIsNone(metadata["ownerUserId"])
        self.assertEqual(metadata["ownerUsername"], "")

        for filename in (
            "feedback.json",
            "FEEDBACK.JSON",
            ".feedback.json.attack.tmp",
            ".admin.json",
            ".admin.attack.tmp",
        ):
            with self.subTest(filename=filename), self.assertRaises(FeedbackValidationError):
                self._save(uploads=[_Upload(filename, b"forged")])

    def test_device_names_are_reserved_with_or_without_extensions_after_sanitizing(self):
        for name in ("CON", "aux .log", "Nul.dat", "prn.txt", "CONIN$.log", "CONOUT$", "com1.log.2", "lpt³.log"):
            with self.subTest(name=name), self.assertRaises(FeedbackValidationError) as error:
                attachment_name(name, sanitize_filename)
            self.assertEqual(error.exception.message, "Attachment filename is reserved")
        for name in ("console.log", "com10.log", "COM1-1.txt", "my.NUL.dat", "lpt?2.txt"):
            with self.subTest(name=name):
                self.assertEqual(attachment_name(name, sanitize_filename), name.replace("?", "_"))

    def test_feedback_times_must_fit_utc_after_applying_the_offset(self):
        for name, timestamp in (
            ("clientSubmittedAt", "9999-12-31T23:59:59-08:00"),
            ("diagnosticsCollectedAt", "0001-01-01T00:00:00+08:00"),
        ):
            with self.subTest(name=name), self.assertRaises(FeedbackValidationError) as error:
                self._save(form={"message": "invalid date", name: timestamp})
            self.assertEqual(error.exception.message, f"{name} must be an ISO 8601 timestamp")
        self.assertEqual(query_feedback(self.storage)["total"], 0)
        result = self._save(form={"message": "valid date", "clientSubmittedAt": "9999-12-31T23:59:59+08:00"})
        self.assertEqual(result.metadata["clientSubmittedAt"], "9999-12-31T15:59:59+00:00")

    def test_legacy_client_machine_info_names_new_folder_and_refreshes_share_index(self):
        result = self._save(form={"message": "legacy", "machineInfo": "PC-LEGACY / Windows 10"})
        self.assertEqual(result.feedback_dir.parent.name, "PC-LEGACY")
        self.assertEqual(result.metadata["machineName"], "PC-LEGACY")
        index = self.storage / "Feedback" / "index.html"
        self.assertIn("PC-LEGACY", index.read_text("utf-8"))

    def test_machine_directories_cannot_look_like_legacy_ids_or_windows_devices(self):
        cases = {
            "20261223_093958_PC": "PC-20261223_093958_PC",
            "20261223_093958_" + "x" * 80: "PC-20261223_093958_" + "X" * 13,
            "con": "PC-CON", "PRN": "PC-PRN", "aux": "PC-AUX", "NUL": "PC-NUL",
            "Com1": "PC-COM1", "lpt9": "PC-LPT9", "COM10": "COM10",
        }
        for machine, label in cases.items():
            with self.subTest(machine=machine):
                result = self._save(form={"machineName": machine}, uploads=[_Upload("trace.log", b"trace")])
                self.assertEqual(result.feedback_dir.parent.name, label)
                detail = get_feedback_detail(self.storage, result.feedback_id)
                self.assertEqual(detail["machine_name"], machine)
                path = resolve_feedback_attachment(self.storage, result.feedback_id, "trace.log")
                self.assertEqual(path.read_bytes(), b"trace")
        self.assertEqual(query_feedback(self.storage)["total"], len(cases))

    def test_timestamp_machine_keeps_an_existing_chunked_receipt_and_uses_safe_label_for_new_uploads(self):
        machine = "20261223_093958_PC"
        self._open_upload("a" * 64, machine)
        # Simulate a lost response from a server that used the original machine label.
        with patch("feedback_service._safe_machine_slug", return_value=machine):
            old = handle_upload(self.storage, "a" * 64, None)
        self._open_upload("b" * 64, machine)
        new = handle_upload(self.storage, "b" * 64, None)
        self.assertNotEqual(old["feedbackId"], new["feedbackId"])
        for token, receipt, label in (("a" * 64, old, machine), ("b" * 64, new, "PC-" + machine)):
            with self.subTest(label=label):
                self.assertEqual(handle_upload(self.storage, token, None), receipt)
                path = self.storage / "Feedback" / label / receipt["feedbackId"] / "feedback.json"
                self.assertEqual(json.loads(path.read_text("utf-8"))["machineName"], machine)

    def test_interrupted_chunk_commit_resumes_confirmed_bytes_and_original_id_without_an_empty_record(self):
        key, machine, content = "a" * 64, "CHUNK-PC", b"trace"
        feedback_id = "20261223_194000_BJT_000011112222"
        self._open_upload(key, machine, content)
        confirmed = handle_upload(self.storage, key, None, offset=0, data=content)
        target = self.storage / "Feedback" / machine
        rename = Path.rename

        def fail_metadata(path, data):
            if path.name == "feedback.json":
                raise OSError("disk full")
            write_feedback_json(path, data)

        for failure in (
            patch("services.feedback_uploads.write_feedback_json", side_effect=fail_metadata),
            patch.object(Path, "rename", side_effect=OSError("before staging")),
            self._interrupt_publication(target),
        ):
            with failure, patch("feedback_service.build_feedback_id", return_value=feedback_id), self.assertRaises(OSError):
                handle_upload(self.storage, key, None)
            self.assertEqual(query_feedback(self.storage)["total"], 0)
            with self.assertRaises(FileNotFoundError):
                get_feedback_detail(self.storage, machine)
            self.assertEqual(self._open_upload(key, machine, content, require_existing=True), confirmed)

        def lose_receipt(source, destination):
            result = rename(source, destination)
            if destination == target:
                raise OSError("lost final response")
            return result

        with patch.object(Path, "rename", lose_receipt), self.assertRaises(OSError):
            handle_upload(self.storage, key, None)
        receipt = self._open_upload(key, machine, content, require_existing=True)
        self.assertEqual(receipt, {**confirmed, "feedbackId": feedback_id, "complete": True})
        self.assertEqual(handle_upload(self.storage, key, None), receipt)
        self.assertEqual(query_feedback(self.storage)["total"], 1)
        self.assertEqual(resolve_feedback_attachment(self.storage, feedback_id, "trace.log").read_bytes(), content)
        self.assertEqual([path.name for path in target.iterdir()], [feedback_id])

    def test_chunk_publication_rejects_an_existing_empty_target_and_keeps_its_session(self):
        existing = self.storage / "Feedback" / "DESKTOP" / "20261223_194000_BJT_000011112222"
        existing.mkdir(parents=True)
        original = self._open_upload("a" * 64, "DESKTOP")
        with patch("feedback_service.build_feedback_id", return_value=existing.name), self.assertRaises(FileExistsError):
            handle_upload(self.storage, "a" * 64, None)
        self.assertEqual(list(existing.iterdir()), [])
        self.assertEqual(self._open_upload("a" * 64, "DESKTOP", require_existing=True), original)

    def test_expiry_only_reclaims_an_interrupted_private_chunk_publication_without_links(self):
        old = self._save(uploads=[_Upload("trace.log", b"public")])
        self._open_upload("a" * 64, "NEW-PC")
        with self._interrupt_publication(self.storage / "Feedback" / "NEW-PC"), self.assertRaises(OSError):
            handle_upload(self.storage, "a" * 64, None)
        session = next((self.storage / ".feedback-uploads").iterdir())
        staged = next((session / "machine").iterdir())
        os.utime(session, (1_600_000_000, 1_600_000_000))
        for linked in (staged.parent, staged):
            with patch("services.feedback_uploads._is_link", side_effect=lambda path: path == linked):
                with self.assertRaises(FeedbackValidationError):
                    handle_upload(self.storage, "a" * 64, None)
                with patch("services.feedback_uploads._next_sweep", 0), self.assertLogs("services.feedback_uploads"):
                    self._open_upload("b" * 64, "TEST")
            self.assertTrue((staged / "feedback.json").is_file())
        with patch("services.feedback_uploads._next_sweep", 0):
            self._open_upload("c" * 64, "OTHER")
        self.assertFalse(session.exists())
        self.assertEqual(query_feedback(self.storage)["total"], 1)
        self.assertEqual((old.feedback_dir / "trace.log").read_bytes(), b"public")

    def test_share_index_failure_does_not_turn_a_saved_feedback_into_a_failed_upload(self):
        with patch("services.feedback_admin.write_feedback_index", side_effect=OSError("index blocked")):
            with self.assertLogs("feedback_service", level="WARNING"):
                result = self._save()
        self.assertTrue((result.feedback_dir / "feedback.json").is_file())

    def test_unreadable_machine_keeps_last_complete_share_index_and_new_receipt(self):
        previous = self._save(form={"message": "initial", "machineName": "LAB-A"})
        index = self.storage / "Feedback" / "index.html"
        before = index.read_bytes()
        scan = os.scandir

        def unavailable(path):
            if path == previous.feedback_dir.parent:
                raise PermissionError("offline")
            return scan(path)

        with patch("os.scandir", side_effect=unavailable), self.assertLogs("feedback_service", level="WARNING"):
            saved = self._save(form={"message": "subsequent", "machineName": "LAB-B"})
        self.assertEqual(index.read_bytes(), before)
        self.assertEqual(get_feedback_detail(self.storage, saved.feedback_id)["message"], "subsequent")
        self._save()
        refreshed = index.read_text("utf-8")
        self.assertIn(previous.feedback_id, refreshed)
        self.assertIn(saved.feedback_id, refreshed)

    def test_out_of_range_beijing_display_in_old_feedback_does_not_break_new_receipts(self):
        legacy = self.storage / "Feedback" / "legacy"
        legacy.mkdir(parents=True)
        original = b'{"serverReceivedAt":"9999-12-31T23:59:59Z"}'
        (legacy / "feedback.json").write_bytes(original)
        result = self._save(uploads=[_Upload("trace.log", b"example")])
        document = (self.storage / "Feedback" / "index.html").read_text("utf-8")
        self.assertIn("9999-12-31 23:59:59 UTC", document)
        self.assertIn(result.feedback_id, document)
        self.assertEqual((legacy / "feedback.json").read_bytes(), original)

    def test_failed_metadata_replace_does_not_look_complete(self):
        with patch("feedback_service.os.replace", side_effect=OSError("disk failure")):
            with self.assertRaises(OSError):
                self._save(uploads=[_Upload("diagnostics.zip", b"zip")])

        self.assertEqual(query_feedback(self.storage)["total"], 0)
        for name in ("feedback.json", ".feedback.json.*.tmp", "diagnostics.zip"):
            self.assertEqual(list(self.storage.rglob(name)), [])

    def test_late_invalid_filename_or_interrupted_write_never_publishes_a_partial_record(self):
        old = self._save(uploads=[_Upload("trace.log", b"previous")])
        index = self.storage / "Feedback" / "index.html"
        original = index.read_bytes()
        new_id = "20261223_194000_BJT_000011112222"

        def check_inbox():
            self.assertEqual([row["feedback_id"] for row in query_feedback(self.storage)["items"]], [old.feedback_id])
            with self.assertRaises(FileNotFoundError):
                get_feedback_detail(self.storage, new_id)
            with self.assertRaises(FileNotFoundError):
                resolve_feedback_attachment(self.storage, new_id, "trace.log")
            self.assertEqual(index.read_bytes(), original)
            self.assertEqual((old.feedback_dir / "trace.log").read_bytes(), b"previous")

        def interrupt(path):
            Path(path).write_bytes(b"partial")
            check_inbox()
            raise OSError("interrupted transfer")

        with patch("feedback_service.build_feedback_id", return_value=new_id):
            first = _Upload("trace.log", b"new")
            with self.assertRaises(FeedbackValidationError):
                self._save(uploads=[first, _Upload(".admin.json", b"invalid")])
            check_inbox()
            second = _Upload("second.txt", b"data")
            with patch.object(second, "save", side_effect=interrupt), self.assertRaises(OSError):
                self._save(uploads=[first, second])
            check_inbox()
            self.assertEqual(list(self.storage.rglob("second.txt")), [])
            result = self._save(uploads=[first, _Upload("trace.log", b"second")])
        self.assertEqual(result.metadata["files"], ["trace.log", "trace-1.log"])
        self.assertEqual(resolve_feedback_attachment(self.storage, new_id, "trace-1.log").read_bytes(), b"second")
        self.assertEqual(query_feedback(self.storage)["total"], 2)

    def test_concurrent_first_receipts_for_a_machine_are_both_published_complete(self):
        machine = self.storage / "Feedback" / "UNKNOWN"
        publish = Barrier(2, timeout=10)
        rename = Path.rename

        def simultaneous_publication(source, target):
            if target == machine:
                self.assertEqual(query_feedback(self.storage)["total"], 0)
                publish.wait()
            return rename(source, target)

        with patch.object(Path, "rename", simultaneous_publication), ThreadPoolExecutor(max_workers=2) as workers:
            saved = list(workers.map(lambda content: self._save(uploads=[_Upload("trace.log", content)]),
                                     (b"first", b"second")))
        self.assertEqual([item.feedback_dir.parent for item in saved], [machine, machine])
        self.assertEqual([(item.feedback_dir / "trace.log").read_bytes() for item in saved], [b"first", b"second"])
        rows = query_feedback(self.storage)["items"]
        self.assertCountEqual([row["feedback_id"] for row in rows], [item.feedback_id for item in saved])
        self.assertTrue(all(row["metadata_valid"] for row in rows))

    def test_publish_failure_does_not_copy_across_volumes_or_replace_an_existing_directory(self):
        with self._interrupt_publication(self.storage / "Feedback" / "UNKNOWN"), self.assertRaises(OSError):
            self._save(uploads=[_Upload("trace.log", b"data")])
        self.assertEqual(query_feedback(self.storage)["total"], 0)
        self.assertEqual(list(self.storage.rglob("trace.log")), [])

        existing = self.storage / "Feedback" / "UNKNOWN" / "20261223_194000_BJT_000011112222"
        existing.mkdir(parents=True)
        with patch("feedback_service.build_feedback_id", return_value=existing.name), self.assertRaises(FileExistsError):
            self._save(uploads=[_Upload("trace.log", b"data")])
        self.assertEqual(list(existing.iterdir()), [])

    def test_rechecks_machine_directory_after_writing_large_files(self):
        machine = self.storage / "Feedback" / "UNKNOWN"
        machine.mkdir(parents=True)
        uploaded = _Upload("trace.log", b"data")
        linked = False

        def save(path):
            nonlocal linked
            Path(path).write_bytes(uploaded.payload)
            linked = True

        with patch("services.feedback_admin._is_link", side_effect=lambda path: path == machine and linked), \
                patch.object(uploaded, "save", side_effect=save), self.assertRaises(FeedbackValidationError):
            self._save(uploads=[uploaded])
        self.assertEqual(list(machine.iterdir()), [])


if __name__ == "__main__":
    unittest.main()
