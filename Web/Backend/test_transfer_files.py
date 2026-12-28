import base64
import copy
import http.client
from hashlib import sha256
import tempfile
import threading
import unittest
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime
from io import BytesIO
from pathlib import Path
from unittest.mock import Mock, patch

import app as marketplace_app
from test_frontend_spa import use_spa_fixture
import transfer_files
from werkzeug.serving import make_server
from transfer_files import (
    ANONYMOUS_TRANSFER_OWNER_TYPE,
    ANONYMOUS_TRANSFER_FILE_TTL_SECONDS,
    TransferFileError,
    complete_transfer_upload,
    put_transfer_part,
    create_or_resume_transfer_upload,
    delete_transfer_file,
    get_transfer_upload_session,
    get_transfer_share,
    list_transfer_files,
    stream_transfer_upload,
    transfer_root,
)


class TransferFileServiceTests(unittest.TestCase):
    def setUp(self):
        self.temp_dir = tempfile.TemporaryDirectory()
        self.root = Path(self.temp_dir.name)

    def tearDown(self):
        self.temp_dir.cleanup()

    def test_stream_upload_rejects_nested_paths(self):
        with self.assertRaises(TransferFileError) as context:
            stream_transfer_upload(self.root, "nested/demo.bin", stream=b"payload")

        self.assertEqual(context.exception.status_code, 403)

    def test_delete_only_removes_files_in_transfer_root(self):
        target = self.root / "demo.bin"
        target.write_bytes(b"payload")

        deleted = delete_transfer_file(self.root, "demo.bin")

        self.assertEqual(deleted, target)
        self.assertFalse(target.exists())

    def test_list_transfer_files_ignores_incomplete_temp_files(self):
        (self.root / "ready.bin").write_bytes(b"ready")
        (self.root / ".ready.bin.123.uploading").write_bytes(b"partial")

        files = list_transfer_files(self.root)

        self.assertEqual([item.name for item in files], ["ready.bin"])

    def test_listing_reads_shares_once_and_reuses_tokens_for_existing_and_new_files(self):
        for filename in ("first.bin", "second.bin", "third.bin"):
            (self.root / filename).write_bytes(b"data")
        first = transfer_files.get_or_create_transfer_share(self.root, "first.bin")
        second = transfer_files.get_or_create_transfer_share(self.root, "second.bin")
        metadata = self.root / transfer_files.TRANSFER_SHARE_DIR
        (metadata / "malformed.json").write_bytes(b"\xff")

        with patch.object(transfer_files, "_load_transfer_share", wraps=transfer_files._load_transfer_share) as load:
            records = list_transfer_files(self.root)
        self.assertEqual(load.call_count, 3)
        shares = {record.name: record.share_url for record in records}
        self.assertEqual(shares["first.bin"], first.share_url)
        self.assertEqual(shares["second.bin"], second.share_url)
        self.assertEqual(shares["third.bin"], transfer_files.get_or_create_transfer_share(self.root, "third.bin").share_url)
        self.assertEqual(records, list_transfer_files(self.root))

    owner = {"owner_type": "user", "owner_id": "alice"}

    def _put(self, session, number, data):
        return put_transfer_part(
            self.root, session.upload_id, number, BytesIO(data), sha256(data).hexdigest(),
            owner_type=session.owner_type, owner_id=session.owner_id,
        )

    def test_independent_parts_resume_without_treating_a_hole_as_complete(self):
        first = b"a" * (1 << 20)
        name, size = "resume.bin", len(first) + 4
        session = create_or_resume_transfer_upload(self.root, name, size, "a" * 64, **self.owner)
        self._put(session, 2, b"tail")
        resumed = create_or_resume_transfer_upload(self.root, name, size, "a" * 64, **self.owner)
        self.assertEqual(resumed.upload_id, session.upload_id)
        self.assertEqual(resumed.parts, {2: sha256(b"tail").hexdigest()})
        with self.assertRaises(TransferFileError) as error:
            complete_transfer_upload(self.root, session.upload_id, **self.owner)
        self.assertEqual(error.exception.status_code, 409)
        self.assertFalse(list_transfer_files(self.root))
        self._put(session, 1, first)
        self.assertFalse((self.root / name).exists())
        with self.assertRaises(TransferFileError) as error:
            complete_transfer_upload(self.root, session.upload_id, sha256="0" * 64, **self.owner)
        self.assertEqual(error.exception.status_code, 422)
        self.assertFalse((self.root / name).exists())
        digest = sha256(first + b"tail").hexdigest()
        result = complete_transfer_upload(self.root, session.upload_id, sha256=digest, **self.owner)
        self.assertEqual(result.session.sha256, digest)
        self.assertTrue(result.newly_completed)
        self.assertEqual(result.session.expires_at, 0)
        self.assertEqual((self.root / name).read_bytes(), first + b"tail")
        self.assertFalse(list((self.root / ".transfer_uploads").glob("*.part")))

    def test_absent_or_corrupt_staged_data_only_invalidates_that_part(self):
        session = create_or_resume_transfer_upload(self.root, "check.bin", (1 << 20) + 4, "d" * 64, **self.owner)
        self._put(session, 1, b"a" * (1 << 20))
        self._put(session, 2, b"tail")
        tail = self.root / ".transfer_uploads" / f"{session.upload_id}.2.part"
        tail.unlink()
        self.assertEqual(set(get_transfer_upload_session(self.root, session.upload_id, **self.owner).parts), {1})
        self._put(session, 2, b"tail")
        tail.write_bytes(b"oops")
        with self.assertRaises(TransferFileError) as rejected:
            complete_transfer_upload(self.root, session.upload_id, **self.owner)
        self.assertEqual(rejected.exception.status_code, 409)
        self.assertFalse((self.root / "check.bin").exists())
        self.assertEqual(set(get_transfer_upload_session(self.root, session.upload_id, **self.owner).parts), {1})
        self._put(session, 2, b"tail")
        self.assertTrue(complete_transfer_upload(self.root, session.upload_id, **self.owner).session.complete)

    def test_interrupted_body_is_invisible_and_retry_can_overtake_a_stalled_request(self):
        reading = threading.Event()
        release = threading.Event()

        class InterruptedStream(BytesIO):
            def read(self, size=-1):
                if self.tell():
                    raise ConnectionError("client disconnected")
                return super().read(2)

        class BlockedStream(BytesIO):
            def read(self, size=-1):
                reading.set()
                if not release.wait(timeout=10):
                    raise TimeoutError("test did not release the request body")
                return super().read(size)

        session = create_or_resume_transfer_upload(self.root, "concurrent.bin", 4, "a" * 64, **self.owner)
        digest = sha256(b"old!").hexdigest()
        with self.assertRaises(TransferFileError) as interrupted:
            put_transfer_part(self.root, session.upload_id, 1, InterruptedStream(b"old!"), digest, **self.owner)
        self.assertEqual(interrupted.exception.status_code, 500)
        self.assertFalse(get_transfer_upload_session(self.root, session.upload_id, **self.owner).parts)
        with ThreadPoolExecutor(max_workers=2) as pool:
            previous = pool.submit(
                put_transfer_part, self.root, session.upload_id, 1, BlockedStream(b"old!"), digest, **self.owner
            )
            try:
                self.assertTrue(reading.wait(timeout=5))
                self.assertEqual(pool.submit(self._put, session, 1, b"new!").result(5), sha256(b"new!").hexdigest())
            finally:
                release.set()
            with self.assertRaises(TransferFileError) as stale:
                previous.result(timeout=5)
            self.assertEqual(stale.exception.status_code, 409)
        self._put(session, 1, b"new!")
        completed = complete_transfer_upload(self.root, session.upload_id, **self.owner)
        self.assertTrue(completed.session.complete)
        self.assertEqual((self.root / "concurrent.bin").read_bytes(), b"new!")

    def test_invalid_part_never_changes_the_manifest(self):
        session = create_or_resume_transfer_upload(self.root, "bounded.bin", 4, "b" * 64, **self.owner)
        for number, body, status in ((0, b"data", 400), (2, b"data", 400), (1, b"", 400),
                                     (1, b"abc", 400), (1, b"long!", 413), (1, b"oops", 422)):
            with self.subTest(number=number, body=body), self.assertRaises(TransferFileError) as rejected:
                put_transfer_part(self.root, session.upload_id, number, BytesIO(body), sha256(b"data").hexdigest(), **self.owner)
            self.assertEqual(rejected.exception.status_code, status)
            self.assertFalse(get_transfer_upload_session(self.root, session.upload_id, **self.owner).parts)
        self.assertFalse(list((self.root / ".transfer_uploads").glob("*.tmp")))

    def test_anonymous_upload_does_not_replace_file_created_during_upload(self):
        owner = dict(owner_type=ANONYMOUS_TRANSFER_OWNER_TYPE, owner_id="11111111-1111-4111-8111-111111111111")
        session = create_or_resume_transfer_upload(self.root, "race.bin", 4, "a" * 64, **owner)
        self._put(session, 1, b"data")
        target = self.root / "race.bin"
        target.write_bytes(b"same")
        with self.assertRaises(TransferFileError) as error:
            complete_transfer_upload(self.root, session.upload_id, **owner)
        self.assertEqual(error.exception.status_code, 409)
        self.assertEqual(target.read_bytes(), b"same")
        self.assertFalse(get_transfer_upload_session(self.root, session.upload_id, **owner).complete)

    def test_publish_recovery_requires_a_verified_target_and_preserves_temporary_sharing(self):
        owner = dict(owner_type=ANONYMOUS_TRANSFER_OWNER_TYPE, owner_id="11111111-1111-4111-8111-111111111111")
        session = create_or_resume_transfer_upload(self.root, "crash.bin", 4, "b" * 64, **owner)
        self._put(session, 1, b"data")
        write = transfer_files._write_upload_session

        def fail_receipt(metadata, state):
            if state.complete:
                raise OSError("interrupted before saving receipt")
            write(metadata, state)

        with patch.object(transfer_files, "_write_upload_session", fail_receipt):
            with self.assertRaises(TransferFileError):
                complete_transfer_upload(self.root, session.upload_id, **owner)
        listed = list_transfer_files(self.root)
        self.assertTrue(listed[0].temporary)
        target = self.root / "crash.bin"
        self.assertEqual(target.read_bytes(), b"data")
        target.write_bytes(b"oops")
        with self.assertRaises(TransferFileError) as rejected:
            complete_transfer_upload(self.root, session.upload_id, **owner)
        self.assertEqual(rejected.exception.status_code, 409)
        target.write_bytes(b"data")
        recovered = complete_transfer_upload(self.root, session.upload_id, **owner).session
        self.assertTrue(get_transfer_share(self.root, recovered.share_token).temporary)
        self.assertEqual(listed[0].share_url, recovered.share_url)

    def test_expiring_an_incomplete_session_removes_only_its_staging_files(self):
        session = create_or_resume_transfer_upload(self.root, "abandoned.bin", 4, "d" * 64, **self.owner)
        self._put(session, 1, b"data")
        other = create_or_resume_transfer_upload(self.root, "fresh.bin", 4, "a" * 64, **self.owner)
        future = session.updated_at + transfer_files.TRANSFER_UPLOAD_SESSION_TTL_SECONDS + 60
        with patch("transfer_files.time.time", return_value=future):
            self._put(other, 1, b"more")
            create_or_resume_transfer_upload(self.root, "trigger.bin", 0, "c" * 64, **self.owner)
        with self.assertRaises(TransferFileError) as expired:
            get_transfer_upload_session(self.root, session.upload_id, **self.owner)
        self.assertEqual(expired.exception.status_code, 404)
        self.assertFalse(list((self.root / ".transfer_uploads").glob(session.upload_id + ".*")))
        self.assertTrue(complete_transfer_upload(self.root, other.upload_id, **self.owner).session.complete)
        self.assertEqual((self.root / other.filename).read_bytes(), b"more")

    def test_zero_byte_completion_is_explicit_and_idempotent(self):
        session = create_or_resume_transfer_upload(self.root, "empty.bin", 0, "e" * 64, **self.owner)
        self.assertFalse(session.complete)
        with ThreadPoolExecutor(max_workers=2) as pool:
            jobs = [pool.submit(complete_transfer_upload, self.root, session.upload_id, **self.owner) for _ in range(2)]
            receipts = [job.result(3) for job in jobs]
        self.assertEqual(sum(r.newly_completed for r in receipts), 1)
        self.assertEqual(receipts[0].session, receipts[1].session)
        self.assertTrue(receipts[0].session.share_url)
        self.assertEqual((self.root / "empty.bin").read_bytes(), b"")

    def test_expired_anonymous_share_is_hidden_without_deleting_file(self):
        session = create_or_resume_transfer_upload(
            self.root,
            "temporary.bin",
            4,
            "0" * 64,
            owner_type=ANONYMOUS_TRANSFER_OWNER_TYPE,
            owner_id="11111111-1111-4111-8111-111111111111",
        )
        self._put(session, 1, b"data")
        completed = complete_transfer_upload(
            self.root, session.upload_id, owner_type=session.owner_type, owner_id=session.owner_id,
        ).session
        share = get_transfer_share(self.root, completed.share_token)
        list_transfer_files(self.root)
        share_after_list = get_transfer_share(self.root, completed.share_token)

        self.assertTrue(share.temporary)
        self.assertTrue(share_after_list.temporary)
        self.assertEqual(share_after_list.expires_at, share.expires_at)
        self.assertAlmostEqual(
            completed.expires_at - completed.updated_at,
            ANONYMOUS_TRANSFER_FILE_TTL_SECONDS,
            delta=1,
        )
        metadata = self.root / ".transfer_shares" / f"{completed.share_token}.json"
        original_metadata = metadata.read_bytes()
        (self.root / "permanent.bin").write_bytes(b"permanent")
        with patch("transfer_files.time.time", return_value=completed.expires_at - 1):
            self.assertEqual([item.name for item in list_transfer_files(self.root)], ["permanent.bin", "temporary.bin"])
        with patch("transfer_files.time.time", return_value=completed.expires_at):
            self.assertEqual([item.name for item in list_transfer_files(self.root)], ["permanent.bin"])
            with self.assertRaises(TransferFileError) as context:
                get_transfer_share(self.root, completed.share_token)
            self.assertEqual(context.exception.status_code, 410)
            with self.assertRaises(TransferFileError) as context:
                get_transfer_upload_session(
                    self.root, completed.upload_id,
                    owner_type=ANONYMOUS_TRANSFER_OWNER_TYPE, owner_id=completed.owner_id,
                )
            self.assertEqual(context.exception.status_code, 410)
            with self.assertRaises(TransferFileError) as context:
                create_or_resume_transfer_upload(
                    self.root, completed.filename, completed.total_size, completed.fingerprint,
                    owner_type=ANONYMOUS_TRANSFER_OWNER_TYPE, owner_id=completed.owner_id,
                )
            self.assertEqual(context.exception.status_code, 409)
        # Cleaning old upload receipts must not resurrect the retained expired share.
        with patch("transfer_files.time.time", return_value=completed.expires_at + 1):
            empty = create_or_resume_transfer_upload(self.root, "new.bin", 0, "2" * 64, **self.owner)
            complete_transfer_upload(self.root, empty.upload_id, **self.owner)
            self.assertEqual([item.name for item in list_transfer_files(self.root)], ["new.bin", "permanent.bin"])
            with self.assertRaises(TransferFileError) as context:
                get_transfer_share(self.root, completed.share_token)
            self.assertEqual(context.exception.status_code, 410)
        self.assertEqual((self.root / "temporary.bin").read_bytes(), b"data")
        self.assertEqual(metadata.read_bytes(), original_metadata)

    def test_legacy_scheduler_job_preserves_expired_anonymous_files(self):
        from services.scheduler import DEFAULT_JOBS, run_job_now

        session = create_or_resume_transfer_upload(
            self.root,
            "scheduled.bin",
            4,
            "1" * 64,
            owner_type=ANONYMOUS_TRANSFER_OWNER_TYPE,
            owner_id="11111111-1111-4111-8111-111111111111",
        )
        self._put(session, 1, b"data")
        completed = complete_transfer_upload(
            self.root, session.upload_id, owner_type=session.owner_type, owner_id=session.owner_id,
        ).session

        with patch("transfer_files.time.time", return_value=completed.expires_at + 1):
            cache = Mock()
            cache.jobs.start_run.return_value = 1
            result = run_job_now(
                cache, self.root, lambda: {"transfer_upload_dir": str(self.root)},
                lambda: None, "transfer_file_cleanup",
            )

        self.assertFalse(any(item["id"] == "transfer_file_cleanup" for item in DEFAULT_JOBS))
        self.assertEqual(result["status"], "success")
        self.assertIn("files are retained", result["summary"])
        self.assertEqual((self.root / "scheduled.bin").read_bytes(), b"data")
        self.assertTrue((self.root / ".transfer_shares" / f"{completed.share_token}.json").is_file())


class TransferRouteTests(unittest.TestCase):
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
        self.original_max_content_length = marketplace_app.app.config.get("MAX_CONTENT_LENGTH")

        marketplace_app.STORAGE = self.storage
        marketplace_app.DB_PATH = self.root / "marketplace.db"
        marketplace_app.CONFIG = copy.deepcopy(marketplace_app.CONFIG)
        marketplace_app.CONFIG["storage_path"] = str(self.storage)
        marketplace_app.CONFIG["transfer_upload_dir"] = "Transfer"
        marketplace_app.CONFIG["access_analytics_enabled"] = False
        marketplace_app.CONFIG["anonymous_transfer_upload_enabled"] = False
        marketplace_app.CONFIG["anonymous_transfer_max_bytes"] = 8
        marketplace_app.CONFIG["public_registration_enabled"] = True
        marketplace_app.CONFIG["upload_auth"] = {"username": "tester", "password": "secret"}
        marketplace_app.CONFIG["secret_key"] = "test-secret-key"
        marketplace_app.app.secret_key = "test-secret-key"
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
        marketplace_app.app.config["MAX_CONTENT_LENGTH"] = self.original_max_content_length
        self.temp_dir.cleanup()

    def _auth_headers(self, username="tester", password="secret"):
        token = base64.b64encode(f"{username}:{password}".encode("utf-8")).decode("ascii")
        return {"Authorization": f"Basic {token}"}

    def _anonymous_upload_headers(self, client_id="11111111-1111-4111-8111-111111111111"):
        return {
            "Origin": "http://localhost",
            "Sec-Fetch-Site": "same-origin",
            "X-ColorVision-Web": "1",
            "X-Transfer-Client": client_id,
        }

    def test_transfer_page_route_returns_spa(self):
        use_spa_fixture(self, self.root)
        with self.client.get("/transfer", follow_redirects=False) as response:
            self.assertEqual(response.status_code, 200)
            self.assertIn("text/html", response.content_type)

    def test_admin_files_route_requires_login(self):
        response = self.client.get("/admin/files", follow_redirects=False)
        self.assertIn(response.status_code, (302, 303))
        self.assertIn("login", response.headers.get("Location", ""))

    def test_transfer_api_requires_authentication(self):
        response = self.client.put(
            "/api/transfer/files/demo.bin",
            data=b"payload",
            content_type="application/octet-stream",
        )

        self.assertEqual(response.status_code, 401)
        self.assertIn("Basic", response.headers.get("WWW-Authenticate", ""))

    def test_anonymous_resumable_upload_is_disabled_by_default(self):
        response = self.client.post(
            "/api/transfer/uploads",
            headers=self._anonymous_upload_headers(),
            json={
                "filename": "guest.bin",
                "total_size": 4,
                "fingerprint": "a" * 64,
            },
        )

        self.assertEqual(response.status_code, 401)

    def _put_part(self, url, number, data, headers):
        return self.client.put(
            f"{url}/parts/{number}", headers={**headers, "X-Part-SHA256": sha256(data).hexdigest()},
            data=data, content_type="application/octet-stream",
        )

    def test_reverse_order_parts_and_duplicate_completion_publish_once(self):
        marketplace_app.CONFIG["anonymous_transfer_upload_enabled"] = True
        headers = self._anonymous_upload_headers()
        first, middle, last = b"a" * (1 << 20), b"b" * (1 << 20), b"tail"
        whole = first + middle + last
        marketplace_app.CONFIG["anonymous_transfer_max_bytes"] = len(whole)
        session = self.client.post("/api/transfer/uploads", headers=headers, json={
            "filename": "parallel.bin", "total_size": len(whole), "fingerprint": "a" * 64,
        }).get_json()
        self.assertGreater(session["max_parallel_parts"], 1)
        self.assertEqual(session["part_size"], len(first))
        url = f"/api/transfer/uploads/{session['upload_id']}"
        self.assertEqual(self._put_part(url, 3, last, headers).status_code, 200)
        self.assertEqual(self._put_part(url, 2, middle, headers).status_code, 200)
        self.assertEqual(self._put_part(url, 3, last, headers).get_json()["sha256"], sha256(last).hexdigest())
        self.assertEqual(self._put_part(url, 3, b"bad!", headers).status_code, 409)
        self.assertEqual(set(self.client.get(url, headers=headers).get_json()["parts"]), {"2", "3"})
        self.assertEqual(self.client.post(url + "/complete", headers=headers, json={}).status_code, 409)
        self.assertFalse((self.storage / "Transfer" / "parallel.bin").exists())
        self.assertEqual(self._put_part(url, 1, first, headers).status_code, 200)
        with patch("routes.transfer._write_audit") as audit:
            receipts = [self.client.post(url + "/complete", headers=headers, json={}).get_json() for _ in range(2)]
        self.assertEqual(len(audit.call_args_list), 1)
        self.assertEqual(receipts[0], receipts[1])
        self.assertTrue(receipts[0]["complete"])
        self.assertEqual(receipts[0]["sha256"], sha256(whole).hexdigest())
        self.assertEqual((self.storage / "Transfer" / "parallel.bin").read_bytes(), whole)

    def test_anonymous_user_can_resume_upload_but_cannot_browse_or_manage_files(self):
        marketplace_app.CONFIG["anonymous_transfer_upload_enabled"] = True
        headers = self._anonymous_upload_headers()
        session_payload = self.client.get("/api/auth/session").get_json()
        create_body = {
            "filename": "guest.bin",
            "total_size": 8,
            "fingerprint": "a" * 64,
        }

        created = self.client.post("/api/transfer/uploads", headers=headers, json=create_body)
        upload_id = created.get_json()["upload_id"]
        url = f"/api/transfer/uploads/{upload_id}"
        first_part = self._put_part(url, 1, b"halfdone", headers)
        resumed = self.client.post("/api/transfer/uploads", headers=headers, json=create_body)
        other = self._anonymous_upload_headers("22222222-2222-4222-8222-222222222222")
        self.assertEqual(self.client.get(url, headers=other).status_code, 404)
        self.assertEqual(self._put_part(url, 1, b"halfdone", other).status_code, 404)
        self.assertEqual(self.client.post(url + "/complete", headers=other, json={}).status_code, 404)
        completed = self.client.post(url + "/complete", headers=headers, json={})

        self.assertFalse(session_payload["authenticated"])
        self.assertTrue(session_payload["anonymous_transfer_upload_enabled"])
        self.assertEqual(session_payload["anonymous_transfer_max_bytes"], 8)
        self.assertEqual(created.status_code, 201)
        self.assertEqual(first_part.get_json()["part_number"], 1)
        self.assertEqual(resumed.get_json()["upload_id"], upload_id)
        self.assertEqual(resumed.get_json()["parts"], {"1": sha256(b"halfdone").hexdigest()})
        self.assertTrue(completed.get_json()["complete"])
        self.assertTrue(completed.get_json()["temporary"])
        self.assertTrue(completed.get_json()["share_url"].startswith("/transfer/share/"))
        self.assertIsNotNone(completed.get_json()["expires_at"])
        self.assertEqual((self.storage / "Transfer" / "guest.bin").read_bytes(), b"halfdone")

        share_token = completed.get_json()["share_url"].rsplit("/", 1)[-1]
        share_page = self.client.get(f"/api/transfer/shares/{share_token}")
        shared_download = self.client.get(f"/api/transfer/shares/{share_token}/download")
        self.assertEqual(share_page.status_code, 200)
        self.assertEqual(share_page.get_json()["name"], "guest.bin")
        self.assertTrue(share_page.get_json()["temporary"])
        self.assertEqual(shared_download.status_code, 200)
        self.assertEqual(shared_download.get_data(), b"halfdone")
        shared_download.close()

        self.assertEqual(self.client.get("/api/transfer/files", headers=headers).status_code, 401)
        self.assertEqual(self.client.get("/api/transfer/files/guest.bin", headers=headers).status_code, 401)
        self.assertEqual(self.client.delete("/api/transfer/files/guest.bin", headers=headers).status_code, 401)
        self.assertTrue((self.storage / "Transfer" / "guest.bin").is_file())

    def test_expired_anonymous_share_returns_gone_and_preserves_file(self):
        marketplace_app.CONFIG["anonymous_transfer_upload_enabled"] = True
        headers = self._anonymous_upload_headers()
        created = self.client.post(
            "/api/transfer/uploads",
            headers=headers,
            json={"filename": "expires.bin", "total_size": 4, "fingerprint": "9" * 64},
        ).get_json()
        url = f"/api/transfer/uploads/{created['upload_id']}"
        self.assertEqual(self._put_part(url, 1, b"data", headers).status_code, 200)
        completed = self.client.post(url + "/complete", headers=headers, json={}).get_json()
        share_token = completed["share_url"].rsplit("/", 1)[-1]
        expires_at = datetime.fromisoformat(completed["expires_at"]).timestamp()

        with patch("transfer_files.time.time", return_value=expires_at + 1):
            response = self.client.get(f"/api/transfer/shares/{share_token}")
            download = self.client.get(f"/api/transfer/shares/{share_token}/download")
            listed = self.client.get("/api/transfer/files", headers=self._auth_headers())
            receipt = self.client.get(f"/api/transfer/uploads/{created['upload_id']}", headers=headers)

        self.assertEqual(response.status_code, 410)
        self.assertEqual(download.status_code, 410)
        self.assertEqual(receipt.status_code, 410)
        self.assertEqual(listed.status_code, 200)
        self.assertEqual(listed.get_json()["files"], [])
        self.assertEqual(listed.get_json()["total_size"], 0)
        self.assertEqual((self.storage / "Transfer" / "expires.bin").read_bytes(), b"data")

    def test_anonymous_upload_cannot_overwrite_existing_file(self):
        marketplace_app.CONFIG["anonymous_transfer_upload_enabled"] = True
        target = transfer_root(self.storage, marketplace_app.CONFIG) / "existing.bin"
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(b"original")

        response = self.client.post(
            "/api/transfer/uploads",
            headers=self._anonymous_upload_headers(),
            json={
                "filename": "existing.bin",
                "total_size": 4,
                "fingerprint": "b" * 64,
            },
        )

        self.assertEqual(response.status_code, 409)
        self.assertEqual(target.read_bytes(), b"original")

    def test_anonymous_upload_honors_configured_file_size_limit(self):
        marketplace_app.CONFIG["anonymous_transfer_upload_enabled"] = True
        marketplace_app.CONFIG["anonymous_transfer_max_bytes"] = 4

        response = self.client.post(
            "/api/transfer/uploads",
            headers=self._anonymous_upload_headers(),
            json={
                "filename": "too-large.bin",
                "total_size": 5,
                "fingerprint": "c" * 64,
            },
        )

        self.assertEqual(response.status_code, 413)

    def test_browser_transfer_auth_avoids_basic_challenge_and_redirects_navigation(self):
        fetch_headers = {
            "X-ColorVision-Web": "1",
        }

        transfer_api = self.client.get("/api/transfer/files", headers=fetch_headers)
        browse_api = self.client.get("/api/site/browse/Transfer", headers=fetch_headers)
        download = self.client.get(
            "/download/Transfer/missing.bin",
            headers={"Accept": "text/html,application/xhtml+xml"},
            follow_redirects=False,
        )

        self.assertEqual(transfer_api.status_code, 401)
        self.assertNotIn("WWW-Authenticate", transfer_api.headers)
        self.assertEqual(browse_api.status_code, 401)
        self.assertNotIn("WWW-Authenticate", browse_api.headers)
        self.assertIn(download.status_code, (302, 303))
        self.assertIn("/login?", download.headers["Location"])
        self.assertIn("next=%2Fdownload%2FTransfer%2Fmissing.bin", download.headers["Location"])

    def test_registered_user_can_use_transfer_and_default_admin_permissions(self):
        register_response = self.client.post(
            "/api/auth/register",
            json={"username": "alice", "password": "correct-horse-1"},
        )
        self.assertEqual(register_response.status_code, 201)
        self.assertFalse(register_response.get_json()["is_admin"])
        self.assertTrue(register_response.get_json()["can_access_admin"])

        admin_response = self.client.get("/api/admin/cache/status")
        self.assertEqual(admin_response.status_code, 200)

        upload_response = self.client.put(
            "/api/transfer/files/user.bin",
            data=b"payload",
            content_type="application/octet-stream",
        )
        self.assertEqual(upload_response.status_code, 201)
        self.assertEqual((self.storage / "Transfer" / "user.bin").read_bytes(), b"payload")

    def test_browser_session_transfer_write_requires_csrf_token(self):
        register_response = self.client.post(
            "/api/auth/register",
            json={"username": "browser-user", "password": "correct-horse-1"},
        )
        token = register_response.get_json()["csrf_token"]
        browser_headers = {
            "Origin": "http://localhost",
            "Sec-Fetch-Site": "same-origin",
            "Content-Type": "application/octet-stream",
        }

        rejected = self.client.put(
            "/api/transfer/files/browser.bin",
            headers=browser_headers,
            data=b"payload",
        )
        target = self.storage / "Transfer" / "browser.bin"
        self.assertEqual(rejected.status_code, 403)
        self.assertFalse(target.exists())

        accepted = self.client.put(
            "/api/transfer/files/browser.bin",
            headers={**browser_headers, "X-CSRF-Token": token},
            data=b"payload",
        )
        self.assertEqual(accepted.status_code, 201)
        self.assertEqual(target.read_bytes(), b"payload")

    def test_browser_session_resumable_upload_requires_csrf_token(self):
        register_response = self.client.post(
            "/api/auth/register",
            json={"username": "resume-browser", "password": "correct-horse-1"},
        )
        token = register_response.get_json()["csrf_token"]
        browser_headers = {
            "Origin": "http://localhost",
            "Sec-Fetch-Site": "same-origin",
        }
        create_body = {
            "filename": "browser-resume.bin",
            "total_size": 4,
            "fingerprint": "f" * 64,
        }

        rejected_create = self.client.post(
            "/api/transfer/uploads",
            headers=browser_headers,
            json=create_body,
        )
        accepted_create = self.client.post(
            "/api/transfer/uploads",
            headers={**browser_headers, "X-CSRF-Token": token},
            json=create_body,
        )
        upload_id = accepted_create.get_json()["upload_id"]
        url = f"/api/transfer/uploads/{upload_id}"
        verified = {**browser_headers, "X-CSRF-Token": token}
        self.assertEqual(rejected_create.status_code, 403)
        self.assertEqual(accepted_create.status_code, 201)
        self.assertEqual(self._put_part(url, 1, b"data", browser_headers).status_code, 403)
        self.assertEqual(self._put_part(url, 1, b"data", verified).status_code, 200)
        self.assertEqual(self.client.post(url + "/complete", headers=browser_headers, json={}).status_code, 403)
        completed = self.client.post(url + "/complete", headers=verified, json={})
        self.assertTrue(completed.get_json()["complete"])

    def test_transfer_upload_download_list_and_delete_with_basic_auth(self):
        response = self.client.put(
            "/api/transfer/files/demo.bin",
            headers=self._auth_headers(),
            data=b"payload",
            content_type="application/octet-stream",
        )

        self.assertEqual(response.status_code, 201)
        target = self.storage / "Transfer" / "demo.bin"
        self.assertEqual(target.read_bytes(), b"payload")

        list_response = self.client.get("/api/transfer/files", headers=self._auth_headers())
        self.assertEqual(list_response.status_code, 200)
        self.assertEqual(list_response.get_json()["files"][0]["name"], "demo.bin")

        download_response = self.client.get("/api/transfer/files/demo.bin", headers=self._auth_headers())
        self.assertEqual(download_response.status_code, 200)
        self.assertEqual(download_response.get_data(), b"payload")
        self.assertEqual(download_response.headers["Accept-Ranges"], "bytes")
        self.assertEqual(download_response.headers["X-Content-Type-Options"], "nosniff")
        download_response.close()

        delete_response = self.client.delete("/api/transfer/files/demo.bin", headers=self._auth_headers())
        self.assertEqual(delete_response.status_code, 200)
        self.assertFalse(target.exists())

    def test_authorized_resume_replaces_target_only_after_explicit_verified_completion(self):
        headers = self._auth_headers()
        target = self.storage / "Transfer" / "resumable.bin"
        target.parent.mkdir()
        target.write_bytes(b"old")
        body = {"filename": target.name, "total_size": 4, "fingerprint": "d" * 64}
        created = self.client.post("/api/transfer/uploads", headers=headers, json=body)
        self.assertEqual(created.status_code, 201)
        upload_id = created.get_json()["upload_id"]
        url = f"/api/transfer/uploads/{upload_id}"
        self.assertEqual(self.client.put(url + "/parts/1", headers=headers, data=b"data").status_code, 400)
        self.assertEqual(self._put_part(url, 1, b"data", headers).status_code, 200)
        resumed = self.client.post("/api/transfer/uploads", headers=headers, json=body)
        self.assertEqual(resumed.status_code, 200)
        self.assertEqual(resumed.get_json()["upload_id"], upload_id)
        self.assertEqual(resumed.get_json()["parts"], {"1": sha256(b"data").hexdigest()})
        self.assertEqual(target.read_bytes(), b"old")
        response = self.client.post(url + "/complete", headers=headers, json={"sha256": sha256(b"data").hexdigest()})
        self.assertTrue(response.get_json()["replaced"])
        self.assertFalse(response.get_json()["temporary"])
        self.assertEqual(target.read_bytes(), b"data")

    def test_transfer_file_head_does_not_delete_the_file(self):
        target = transfer_root(self.storage, marketplace_app.CONFIG) / "head-check.bin"
        target.parent.mkdir(parents=True, exist_ok=True)
        target.write_bytes(b"payload")

        with self.client.head(
            "/api/transfer/files/head-check.bin",
            headers=self._auth_headers(),
        ) as response:
            self.assertEqual(response.status_code, 200)
            self.assertEqual(response.get_data(), b"")
            self.assertEqual(response.headers["Content-Length"], "7")

        self.assertEqual(target.read_bytes(), b"payload")

    def test_transfer_upload_ignores_global_content_length_limit(self):
        marketplace_app.app.config["MAX_CONTENT_LENGTH"] = 1

        response = self.client.put(
            "/api/transfer/files/large.bin",
            headers=self._auth_headers(),
            data=b"larger-than-one-byte",
            content_type="application/octet-stream",
        )

        self.assertEqual(response.status_code, 201)
        self.assertEqual((self.storage / "Transfer" / "large.bin").read_bytes(), b"larger-than-one-byte")

    def test_transfer_upload_completes_without_waiting_for_client_disconnect(self):
        server = make_server("127.0.0.1", 0, marketplace_app.app, threaded=True)
        server_thread = threading.Thread(target=server.serve_forever, daemon=True)
        server_thread.start()
        connection = http.client.HTTPConnection("127.0.0.1", server.server_port, timeout=2)
        payload = b"x" * 4097

        try:
            connection.request(
                "PUT",
                "/api/transfer/files/keep-alive.bin",
                body=payload,
                headers={
                    **self._auth_headers(),
                    "Content-Type": "application/octet-stream",
                },
            )
            response = connection.getresponse()
            response.read()

            self.assertEqual(response.status, 201)
            self.assertEqual((self.storage / "Transfer" / "keep-alive.bin").read_bytes(), payload)
        finally:
            connection.close()
            server.shutdown()
            server_thread.join(timeout=3)

    def test_transfer_api_rejects_subdirectories(self):
        response = self.client.put(
            "/api/transfer/files/nested/demo.bin",
            headers=self._auth_headers(),
            data=b"payload",
            content_type="application/octet-stream",
        )

        self.assertEqual(response.status_code, 403)
        self.assertFalse((self.storage / "Transfer" / "nested" / "demo.bin").exists())

    def test_storage_download_for_transfer_folder_requires_auth(self):
        transfer_dir = transfer_root(self.storage, marketplace_app.CONFIG)
        transfer_dir.mkdir(parents=True, exist_ok=True)
        (transfer_dir / "demo.bin").write_bytes(b"payload")

        response = self.client.get("/download/Transfer/demo.bin")
        self.assertEqual(response.status_code, 401)

        authed = self.client.get("/download/Transfer/demo.bin", headers=self._auth_headers())
        self.assertEqual(authed.status_code, 200)
        self.assertEqual(authed.get_data(), b"payload")
        authed.close()

    def test_file_transfer_api_key_scope_is_accepted(self):
        key_response = self.client.post(
            "/api/admin/api-keys",
            headers=self._auth_headers(),
            json={"name": "Transfer Key", "scopes": "file:transfer"},
        )
        self.assertEqual(key_response.status_code, 201)
        api_key = key_response.get_json()["key"]

        response = self.client.put(
            "/api/transfer/files/key.bin",
            headers={"Authorization": f"Bearer {api_key}"},
            data=b"payload",
            content_type="application/octet-stream",
        )

        self.assertEqual(response.status_code, 201)
        self.assertEqual((self.storage / "Transfer" / "key.bin").read_bytes(), b"payload")


if __name__ == "__main__":
    unittest.main()
