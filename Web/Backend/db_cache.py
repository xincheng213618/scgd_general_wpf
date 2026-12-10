"""
Database and cache helpers for ColorVision Marketplace.

Provides SQLite connection management, schema initialization,
and a key-value cache layer backed by the cache_entry table.
"""

from __future__ import annotations

import json
import os
import sqlite3
from contextlib import closing
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from ports.index_state import IndexStateRepository
from ports.jobs import JobRepository


def now_ts() -> int:
    """Current UTC timestamp as integer seconds."""
    return int(datetime.now(timezone.utc).timestamp())


def now_iso() -> str:
    """Current UTC time as ISO 8601 string."""
    return datetime.now(timezone.utc).isoformat()


class CacheManager:
    """SQLite-backed key-value cache with TTL and optional signature invalidation."""

    def __init__(self, db_path: Path):
        self._db_path = db_path
        from db.repositories.index_state import SqliteIndexStateRepository
        from db.repositories.jobs import SqliteJobRepository

        self._index_states: IndexStateRepository = SqliteIndexStateRepository(self.get_db, self.get_read_db)
        self._jobs: JobRepository = SqliteJobRepository(self.get_db)

    @property
    def db_path(self) -> Path:
        return self._db_path

    @property
    def index_states(self) -> IndexStateRepository:
        """Index-state persistence port shared by all index services."""
        return self._index_states

    @property
    def jobs(self) -> JobRepository:
        """Scheduled-job persistence port."""
        return self._jobs

    def get_db(self) -> sqlite3.Connection:
        db = sqlite3.connect(str(self._db_path), timeout=15)
        db.row_factory = sqlite3.Row
        db.execute("PRAGMA journal_mode=WAL")
        db.execute("PRAGMA busy_timeout=5000")
        db.execute("PRAGMA foreign_keys=ON")
        return db

    def get_read_db(self) -> sqlite3.Connection:
        uri = self._db_path.absolute().as_uri() + "?mode=ro"
        db = sqlite3.connect(uri, uri=True, timeout=5)
        db.row_factory = sqlite3.Row
        return db

    def init_db(self):
        db = self.get_db()
        db.executescript(
            """
            CREATE TABLE IF NOT EXISTS download_log (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                plugin_id   TEXT    NOT NULL,
                version     TEXT    NOT NULL,
                client_ip   TEXT,
                client_ver  TEXT,
                downloaded_at TEXT NOT NULL DEFAULT (datetime('now'))
            );
            CREATE INDEX IF NOT EXISTS idx_dl_plugin ON download_log(plugin_id);
            CREATE INDEX IF NOT EXISTS idx_dl_time   ON download_log(downloaded_at);
            CREATE TABLE IF NOT EXISTS cache_entry (
                key         TEXT PRIMARY KEY,
                value       TEXT NOT NULL,
                signature   TEXT NOT NULL DEFAULT '',
                expires_at  INTEGER NOT NULL,
                updated_at  TEXT NOT NULL DEFAULT (datetime('now'))
            );
            CREATE INDEX IF NOT EXISTS idx_cache_expiry ON cache_entry(expires_at);

            -- Plugin index: persistent read-model for plugin catalog
            CREATE TABLE IF NOT EXISTS plugin_index (
                plugin_id               TEXT PRIMARY KEY,
                name                    TEXT,
                description             TEXT,
                author                  TEXT,
                category                TEXT,
                latest_version          TEXT,
                requires_version        TEXT,
                url                     TEXT,
                has_icon                INTEGER DEFAULT 0,
                current_package_count   INTEGER DEFAULT 0,
                historical_package_count INTEGER DEFAULT 0,
                total_downloads         INTEGER DEFAULT 0,
                modified                TEXT,
                readme                  TEXT DEFAULT '',
                changelog               TEXT DEFAULT '',
                source_manifest_path    TEXT,
                source_archive_path     TEXT,
                file_signature          TEXT,
                indexed_at              TEXT,
                is_deleted              INTEGER DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS plugin_icon_snapshot (
                storage_key     TEXT NOT NULL,
                plugin_id       TEXT NOT NULL,
                file_signature  TEXT NOT NULL,
                payload         BLOB,
                etag            TEXT NOT NULL,
                last_modified   INTEGER NOT NULL,
                oversized       INTEGER NOT NULL,
                PRIMARY KEY (storage_key, plugin_id)
            );

            -- Package index: persistent read-model for plugin package versions
            CREATE TABLE IF NOT EXISTS package_index (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                plugin_id       TEXT NOT NULL,
                version         TEXT NOT NULL,
                filename        TEXT,
                relative_path   TEXT UNIQUE,
                size            INTEGER DEFAULT 0,
                source          TEXT,
                modified        TEXT,
                file_hash       TEXT,
                file_signature  TEXT,
                indexed_at      TEXT,
                is_deleted      INTEGER DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_pkg_plugin ON package_index(plugin_id);
            CREATE INDEX IF NOT EXISTS idx_pkg_deleted ON package_index(is_deleted);
            CREATE INDEX IF NOT EXISTS idx_pkg_plugin_deleted ON package_index(plugin_id, is_deleted);

            CREATE TABLE IF NOT EXISTS plugin_catalog_state (
                singleton       INTEGER PRIMARY KEY CHECK (singleton = 1),
                storage_key     TEXT NOT NULL,
                completed_at    TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS plugin_publication_recovery (
                transaction_id TEXT PRIMARY KEY,
                storage_key    TEXT NOT NULL,
                plugin_id      TEXT NOT NULL COLLATE NOCASE,
                owner          TEXT NOT NULL,
                state          TEXT NOT NULL CHECK(state IN ('staging', 'pending', 'committed', 'rolled_back')),
                undo_json      TEXT NOT NULL DEFAULT '[]'
            );
            CREATE INDEX IF NOT EXISTS idx_plugin_publication_recovery
                ON plugin_publication_recovery(storage_key, state, plugin_id);

            CREATE TABLE IF NOT EXISTS plugin_package_requirements (
                storage_key    TEXT NOT NULL,
                relative_path  TEXT NOT NULL,
                file_signature TEXT NOT NULL,
                requires_text  TEXT,
                PRIMARY KEY (storage_key, relative_path)
            );

            -- Release index: persistent read-model for app release artifacts
            CREATE TABLE IF NOT EXISTS release_index (
                relative_path   TEXT PRIMARY KEY,
                version         TEXT NOT NULL,
                filename        TEXT,
                size            INTEGER DEFAULT 0,
                kind            TEXT,
                kind_label      TEXT,
                era             TEXT,
                era_label       TEXT,
                source          TEXT,
                major_minor     TEXT,
                branch          TEXT,
                modified        TEXT,
                modified_display TEXT,
                display_title   TEXT,
                file_signature  TEXT,
                indexed_at      TEXT,
                is_deleted      INTEGER DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_rel_deleted ON release_index(is_deleted);
            CREATE INDEX IF NOT EXISTS idx_rel_version ON release_index(version);
            CREATE INDEX IF NOT EXISTS idx_rel_current_android ON release_index(is_deleted, version DESC, modified DESC, relative_path DESC)
                WHERE is_deleted = 0 AND UPPER(kind) = 'APK' AND LOWER(source) = 'current';

            CREATE TABLE IF NOT EXISTS release_catalog_state (
                id          INTEGER PRIMARY KEY CHECK (id = 1),
                storage_key TEXT NOT NULL,
                checked_at  INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS android_release_integrity (
                storage_key    TEXT NOT NULL,
                relative_path  TEXT NOT NULL,
                file_signature TEXT NOT NULL,
                sha256         TEXT NOT NULL,
                PRIMARY KEY (storage_key, relative_path)
            );
            CREATE TABLE IF NOT EXISTS app_changelog_snapshot (
                id               INTEGER PRIMARY KEY CHECK (id = 1),
                storage_key      TEXT NOT NULL,
                source_signature TEXT NOT NULL,
                checked_at       INTEGER NOT NULL,
                has_text         INTEGER NOT NULL,
                markdown         TEXT NOT NULL,
                preamble         TEXT NOT NULL,
                total_entries    INTEGER NOT NULL,
                full_html        TEXT NOT NULL,
                preview_html     TEXT NOT NULL,
                analysis_json    TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS app_changelog_section (
                ordinal  INTEGER PRIMARY KEY,
                markdown TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS release_archive_move (
                storage_key      TEXT NOT NULL,
                source_path      TEXT NOT NULL,
                destination_path TEXT NOT NULL,
                destination_signature TEXT NOT NULL,
                PRIMARY KEY (storage_key, source_path)
            );

            CREATE TABLE IF NOT EXISTS app_download_replicas (
                storage_key   TEXT NOT NULL,
                replica_key   TEXT NOT NULL,
                relative_path TEXT NOT NULL,
                sha256        TEXT NOT NULL,
                size          INTEGER NOT NULL,
                modified_ns   INTEGER NOT NULL,
                source_modified_ns INTEGER NOT NULL,
                updated_at    INTEGER NOT NULL,
                PRIMARY KEY (storage_key, replica_key, relative_path)
            );
            CREATE INDEX IF NOT EXISTS idx_app_download_replica_blob ON app_download_replicas(replica_key, sha256);

            -- Update index: persistent read-model for incremental update packages
            CREATE TABLE IF NOT EXISTS update_index (
                filename        TEXT PRIMARY KEY,
                version         TEXT NOT NULL,
                branch          TEXT,
                fix             INTEGER DEFAULT 0,
                size            INTEGER DEFAULT 0,
                modified        TEXT,
                relative_path   TEXT,
                file_signature  TEXT,
                indexed_at      TEXT,
                is_deleted      INTEGER DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_upd_deleted ON update_index(is_deleted);
            CREATE INDEX IF NOT EXISTS idx_upd_version ON update_index(version);

            CREATE TABLE IF NOT EXISTS update_catalog_state (
                id          INTEGER PRIMARY KEY CHECK (id = 1),
                storage_key TEXT NOT NULL,
                checked_at  INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS update_other_file_index (
                relative_path TEXT PRIMARY KEY,
                filename      TEXT NOT NULL,
                size          INTEGER NOT NULL,
                modified      TEXT NOT NULL,
                file_signature TEXT NOT NULL,
                is_deleted    INTEGER NOT NULL DEFAULT 0
            );

            -- Tool index: persistent read-model for Tool directory contents
            CREATE TABLE IF NOT EXISTS tool_index (
                relative_path   TEXT PRIMARY KEY,
                name            TEXT,
                filename        TEXT,
                size            INTEGER DEFAULT 0,
                modified        TEXT,
                modified_display TEXT,
                is_dir          INTEGER DEFAULT 0,
                file_count      INTEGER DEFAULT 0,
                file_signature  TEXT,
                indexed_at      TEXT,
                is_deleted      INTEGER DEFAULT 0
            );
            CREATE INDEX IF NOT EXISTS idx_tool_deleted ON tool_index(is_deleted);

            CREATE TABLE IF NOT EXISTS tool_catalog_state (
                id               INTEGER PRIMARY KEY CHECK (id = 1),
                storage_key      TEXT NOT NULL,
                directory_exists INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS cvws_catalog_state (
                storage_key       TEXT PRIMARY KEY NOT NULL,
                latest_version    TEXT NOT NULL,
                direct_file_count INTEGER NOT NULL,
                directory_exists  INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS cvws_package_index (
                storage_key      TEXT NOT NULL REFERENCES cvws_catalog_state(storage_key) ON DELETE CASCADE,
                file_name        TEXT NOT NULL,
                version          TEXT NOT NULL,
                suffix           TEXT NOT NULL,
                suffix_rank      TEXT NOT NULL,
                size             INTEGER NOT NULL,
                modified         TEXT NOT NULL,
                modified_display TEXT NOT NULL,
                ordinal          INTEGER NOT NULL,
                PRIMARY KEY (storage_key, file_name)
            );
            CREATE INDEX IF NOT EXISTS idx_cvws_package_version ON cvws_package_index(storage_key, version);

            CREATE TABLE IF NOT EXISTS home_overview_snapshot (
                storage_key TEXT PRIMARY KEY NOT NULL,
                items_json  TEXT NOT NULL,
                checked_at  INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS spectrum_tool_snapshot (
                storage_key TEXT PRIMARY KEY,
                latest_json TEXT NOT NULL,
                checked_at  INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS spectrum_tool_verification_retry (
                storage_key      TEXT PRIMARY KEY,
                retry_not_before INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS setup_download_snapshot (
                storage_key TEXT PRIMARY KEY,
                size        INTEGER NOT NULL,
                modified_ns INTEGER NOT NULL,
                available   INTEGER NOT NULL
            );

            -- Index state: tracks refresh status per scope
            CREATE TABLE IF NOT EXISTS index_state (
                scope           TEXT PRIMARY KEY,
                signature       TEXT,
                status          TEXT DEFAULT 'ready',
                last_started_at TEXT,
                last_finished_at TEXT,
                last_error      TEXT,
                item_count      INTEGER DEFAULT 0,
                duration_ms     INTEGER DEFAULT 0
            );

            -- Users: administrator and transfer-user accounts
            CREATE TABLE IF NOT EXISTS users (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                username        TEXT UNIQUE NOT NULL,
                password_hash   TEXT NOT NULL,
                role            TEXT DEFAULT 'admin',
                is_active       INTEGER DEFAULT 1,
                auth_version    INTEGER NOT NULL DEFAULT 0,
                must_change_password INTEGER NOT NULL DEFAULT 0,
                account_origin  TEXT NOT NULL DEFAULT 'legacy',
                display_name    TEXT NOT NULL DEFAULT '',
                email           TEXT NOT NULL DEFAULT '',
                created_at      TEXT NOT NULL,
                updated_at      TEXT,
                last_login_at   TEXT,
                password_changed_at TEXT
            );
            -- Independently revocable browser login sessions
            CREATE TABLE IF NOT EXISTS user_sessions (
                id              TEXT PRIMARY KEY,
                user_id         INTEGER NOT NULL,
                auth_version    INTEGER NOT NULL DEFAULT 0,
                ip_address      TEXT NOT NULL DEFAULT '',
                user_agent      TEXT NOT NULL DEFAULT '',
                created_at      TEXT NOT NULL,
                last_seen_at    TEXT NOT NULL,
                revoked_at      TEXT,
                revoke_reason   TEXT NOT NULL DEFAULT '',
                FOREIGN KEY(user_id) REFERENCES users(id) ON DELETE CASCADE
            );
            CREATE INDEX IF NOT EXISTS idx_user_sessions_active
                ON user_sessions(user_id, revoked_at, last_seen_at DESC);

            -- Persisted failed-login windows, grouped by account and source address
            CREATE TABLE IF NOT EXISTS login_attempts (
                username_key     TEXT NOT NULL,
                ip_address       TEXT NOT NULL,
                failed_count     INTEGER NOT NULL DEFAULT 0,
                window_started_at TEXT NOT NULL,
                last_failed_at   TEXT NOT NULL,
                locked_until     TEXT,
                PRIMARY KEY (username_key, ip_address)
            );
            CREATE INDEX IF NOT EXISTS idx_login_attempts_expiry
                ON login_attempts(locked_until, last_failed_at);

            -- Per-source signup velocity windows with in-flight reservations
            CREATE TABLE IF NOT EXISTS registration_rate_limits (
                ip_address                 TEXT PRIMARY KEY,
                attempt_count              INTEGER NOT NULL DEFAULT 0,
                attempt_window_started_at  TEXT NOT NULL,
                success_count              INTEGER NOT NULL DEFAULT 0,
                pending_count              INTEGER NOT NULL DEFAULT 0,
                success_window_started_at  TEXT NOT NULL,
                last_attempt_at            TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_registration_rate_limits_stale
                ON registration_rate_limits(last_attempt_at);

            -- Administrator-assisted password recovery without account disclosure
            CREATE TABLE IF NOT EXISTS password_recovery_requests (
                id                 INTEGER PRIMARY KEY AUTOINCREMENT,
                user_id            INTEGER NOT NULL,
                request_count      INTEGER NOT NULL DEFAULT 1,
                first_requested_at TEXT NOT NULL,
                last_requested_at  TEXT NOT NULL,
                last_ip            TEXT NOT NULL DEFAULT '',
                status             TEXT NOT NULL DEFAULT 'pending'
                                   CHECK(status IN ('pending', 'resolved')),
                resolved_at        TEXT,
                resolved_by        TEXT NOT NULL DEFAULT '',
                resolution         TEXT NOT NULL DEFAULT '',
                FOREIGN KEY(user_id) REFERENCES users(id) ON DELETE CASCADE
            );
            CREATE UNIQUE INDEX IF NOT EXISTS idx_password_recovery_pending_user
                ON password_recovery_requests(user_id) WHERE status = 'pending';
            CREATE INDEX IF NOT EXISTS idx_password_recovery_status_requested
                ON password_recovery_requests(status, last_requested_at DESC);

            -- Per-source password-recovery velocity windows
            CREATE TABLE IF NOT EXISTS password_recovery_rate_limits (
                ip_address        TEXT PRIMARY KEY,
                attempt_count     INTEGER NOT NULL DEFAULT 0,
                window_started_at TEXT NOT NULL,
                last_attempt_at   TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_password_recovery_rate_limits_stale
                ON password_recovery_rate_limits(last_attempt_at);

            -- Role and permission catalog for browser accounts
            CREATE TABLE IF NOT EXISTS roles (
                code            TEXT PRIMARY KEY,
                name            TEXT NOT NULL,
                description     TEXT NOT NULL DEFAULT '',
                is_system       INTEGER NOT NULL DEFAULT 1,
                created_at      TEXT NOT NULL,
                updated_at      TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS permissions (
                code            TEXT PRIMARY KEY,
                name            TEXT NOT NULL,
                description     TEXT NOT NULL DEFAULT '',
                category        TEXT NOT NULL DEFAULT '',
                sort_order      INTEGER NOT NULL DEFAULT 0,
                created_at      TEXT NOT NULL,
                updated_at      TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS role_permissions (
                role_code       TEXT NOT NULL,
                permission_code TEXT NOT NULL,
                granted_at      TEXT NOT NULL,
                PRIMARY KEY (role_code, permission_code),
                FOREIGN KEY(role_code) REFERENCES roles(code),
                FOREIGN KEY(permission_code) REFERENCES permissions(code)
            );
            CREATE INDEX IF NOT EXISTS idx_role_permissions_permission
                ON role_permissions(permission_code, role_code);

            -- API keys: lifecycle-managed keys with scopes
            CREATE TABLE IF NOT EXISTS api_keys (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                name            TEXT NOT NULL,
                description     TEXT DEFAULT '',
                key_prefix      TEXT UNIQUE NOT NULL,
                key_hash        TEXT NOT NULL,
                scopes          TEXT DEFAULT '',
                created_by      TEXT,
                created_at      TEXT NOT NULL,
                expires_at      TEXT,
                last_used_at    TEXT,
                revoked_at      TEXT,
                is_active       INTEGER DEFAULT 1
            );

            -- Audit log: records all admin operations
            CREATE TABLE IF NOT EXISTS audit_log (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                actor_type      TEXT,
                actor_id        TEXT,
                action          TEXT NOT NULL,
                target_type     TEXT,
                target_id       TEXT,
                ip              TEXT,
                user_agent      TEXT,
                detail          TEXT,
                created_at      TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_audit_action ON audit_log(action);
            CREATE INDEX IF NOT EXISTS idx_audit_created ON audit_log(created_at);
            CREATE INDEX IF NOT EXISTS idx_audit_actor ON audit_log(actor_type, actor_id, id DESC);
            CREATE INDEX IF NOT EXISTS idx_audit_target ON audit_log(target_type, target_id, id DESC);

            -- Operations relay: outbound-only host control plane. Tasks are catalog-bound,
            -- immutable intents and never contain arbitrary commands.
            CREATE TABLE IF NOT EXISTS operations_hosts (
                host_id         TEXT PRIMARY KEY,
                display_name    TEXT,
                app_version     TEXT,
                status          TEXT DEFAULT 'unknown',
                capabilities    TEXT DEFAULT '[]',
                snapshot        TEXT DEFAULT '{}',
                relay_snapshot_body TEXT,
                relay_snapshot_signature TEXT,
                last_seen_at    TEXT NOT NULL,
                created_at      TEXT NOT NULL,
                updated_at      TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_ops_hosts_seen ON operations_hosts(last_seen_at);

            CREATE TABLE IF NOT EXISTS operations_tasks (
                task_id         TEXT PRIMARY KEY,
                host_id         TEXT NOT NULL,
                capability_id   TEXT NOT NULL,
                payload         TEXT NOT NULL DEFAULT '{}',
                status          TEXT NOT NULL DEFAULT 'queued',
                idempotency_key TEXT NOT NULL,
                created_by      TEXT,
                created_at      TEXT NOT NULL,
                expires_at      TEXT NOT NULL,
                delivered_at    TEXT,
                source_type     TEXT NOT NULL DEFAULT 'operator',
                device_id       TEXT,
                request_body    TEXT,
                request_timestamp TEXT,
                request_nonce   TEXT,
                request_signature TEXT,
                UNIQUE(host_id, idempotency_key)
            );
            CREATE INDEX IF NOT EXISTS idx_ops_tasks_host_status ON operations_tasks(host_id, status, created_at);

            CREATE TABLE IF NOT EXISTS operations_task_receipts (
                receipt_id      TEXT PRIMARY KEY,
                task_id         TEXT NOT NULL,
                host_id         TEXT NOT NULL,
                status          TEXT NOT NULL,
                evidence        TEXT NOT NULL DEFAULT '{}',
                created_at      TEXT NOT NULL,
                relay_receipt_body TEXT,
                relay_receipt_signature TEXT,
                FOREIGN KEY(task_id) REFERENCES operations_tasks(task_id)
            );
            CREATE INDEX IF NOT EXISTS idx_ops_receipts_task ON operations_task_receipts(task_id, created_at);

            CREATE TABLE IF NOT EXISTS operations_support_events (
                event_id        TEXT PRIMARY KEY,
                host_id         TEXT NOT NULL,
                session_id      TEXT NOT NULL,
                event_type      TEXT NOT NULL,
                payload         TEXT NOT NULL DEFAULT '{}',
                created_at      TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_ops_support_session ON operations_support_events(session_id, created_at);

            CREATE TABLE IF NOT EXISTS operations_relay_host_identities (
                host_id          TEXT PRIMARY KEY,
                certificate_der  TEXT NOT NULL,
                certificate_sha256 TEXT NOT NULL,
                created_at       TEXT NOT NULL,
                updated_at       TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS operations_relay_devices (
                host_id          TEXT NOT NULL,
                device_id        TEXT NOT NULL,
                display_name     TEXT NOT NULL,
                public_key_spki  TEXT NOT NULL,
                scopes           TEXT NOT NULL DEFAULT '[]',
                approved_at      TEXT NOT NULL,
                revoked_at       TEXT,
                updated_at       TEXT NOT NULL,
                PRIMARY KEY (host_id, device_id)
            );
            CREATE INDEX IF NOT EXISTS idx_ops_relay_devices_active
                ON operations_relay_devices(host_id, revoked_at);

            CREATE TABLE IF NOT EXISTS operations_relay_nonces (
                principal_type   TEXT NOT NULL,
                principal_id     TEXT NOT NULL,
                nonce            TEXT NOT NULL,
                expires_at       TEXT NOT NULL,
                PRIMARY KEY (principal_type, principal_id, nonce)
            );
            CREATE INDEX IF NOT EXISTS idx_ops_relay_nonces_expiry
                ON operations_relay_nonces(expires_at);

            CREATE TABLE IF NOT EXISTS operations_relay_window_snapshots (
                task_id          TEXT PRIMARY KEY,
                host_id          TEXT NOT NULL,
                device_id        TEXT NOT NULL,
                job_id           TEXT NOT NULL,
                sealed_sha256    TEXT NOT NULL,
                sealed_bytes     INTEGER NOT NULL,
                captured_at      TEXT NOT NULL,
                expires_at       TEXT NOT NULL,
                created_at       TEXT NOT NULL,
                FOREIGN KEY(task_id) REFERENCES operations_tasks(task_id)
            );
            CREATE INDEX IF NOT EXISTS idx_ops_relay_window_snapshots_expiry
                ON operations_relay_window_snapshots(expires_at);

            -- Scheduled jobs: persistent job definitions
            CREATE TABLE IF NOT EXISTS scheduled_jobs (
                id              TEXT PRIMARY KEY,
                name            TEXT NOT NULL,
                job_type        TEXT NOT NULL,
                enabled         INTEGER DEFAULT 1,
                interval_seconds INTEGER DEFAULT 300,
                next_run_at     TEXT,
                config          TEXT DEFAULT '{}',
                created_at      TEXT NOT NULL,
                updated_at      TEXT
            );

            -- Job runs: execution history
            CREATE TABLE IF NOT EXISTS job_runs (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                job_id          TEXT NOT NULL,
                status          TEXT DEFAULT 'running',
                started_at      TEXT NOT NULL,
                finished_at     TEXT,
                duration_ms     INTEGER DEFAULT 0,
                summary         TEXT,
                error           TEXT
            );
            CREATE INDEX IF NOT EXISTS idx_job_runs_job ON job_runs(job_id);
            CREATE INDEX IF NOT EXISTS idx_job_runs_status ON job_runs(status);
            CREATE INDEX IF NOT EXISTS idx_job_runs_started_at ON job_runs(started_at);
        """
        )
        from db.schema_version import ensure_schema_version
        from db.update_history_schema import create_update_history_schema
        from db.update_request_schema import create_update_request_schema

        ensure_schema_version(db)
        # These independent tables also work in the shared database after a rollback.
        create_update_history_schema(db)
        create_update_request_schema(db)
        db.commit()
        db.close()

    def set_cache_entry(self, key: str, value: Any, *, ttl_seconds: int, signature: str = ""):
        try:
            payload = json.dumps(value, ensure_ascii=False, separators=(",", ":"))
            db = self.get_db()
            db.execute(
                """
                INSERT INTO cache_entry (key, value, signature, expires_at, updated_at)
                VALUES (?, ?, ?, ?, datetime('now'))
                ON CONFLICT(key) DO UPDATE SET
                    value = excluded.value,
                    signature = excluded.signature,
                    expires_at = excluded.expires_at,
                    updated_at = datetime('now')
                """,
                (key, payload, signature, now_ts() + ttl_seconds),
            )
            db.commit()
            db.close()
        except Exception as exc:
            print(f"[cache] set_cache_entry failed for '{key}': {exc}")

    def get_cache_entry(self, key: str, *, signature: str | None = None) -> dict | None:
        try:
            with closing(self.get_read_db()) as db:
                row = db.execute(
                    "SELECT value, signature, expires_at, updated_at FROM cache_entry WHERE key = ?",
                    (key,),
                ).fetchone()
        except Exception as exc:
            print(f"[cache] get_cache_entry failed for '{key}': {exc}")
            return None

        if not row or row["expires_at"] <= now_ts():
            return None
        if signature is not None and row["signature"] != signature:
            return None

        try:
            value = json.loads(row["value"])
        except (TypeError, json.JSONDecodeError):
            return None

        return {
            "value": value,
            "updated_at": row["updated_at"],
            "expires_at": row["expires_at"],
            "signature": row["signature"],
        }

    def invalidate_cache_prefix(self, prefix: str):
        try:
            db = self.get_db()
            db.execute("DELETE FROM cache_entry WHERE key LIKE ?", (f"{prefix}%",))
            db.commit()
            db.close()
        except Exception as exc:
            print(f"[cache] invalidate_cache_prefix failed for '{prefix}': {exc}")

    def refresh_related_caches(
        self,
        *,
        plugin_id: str | None = None,
        relative_path: str = "",
        invalidate_plugin_catalog: bool = True,
    ):
        """Invalidate all caches that may be affected by a file change."""
        self.invalidate_cache_prefix("storage_overview:")
        self.invalidate_cache_prefix("app_releases:")
        self.invalidate_cache_prefix("home_release_snapshot:")
        self.invalidate_cache_prefix("home_tool_preview:")
        self.invalidate_cache_prefix("release_timeline:")

        top_level = Path(relative_path).parts[0] if relative_path else ""
        if top_level:
            self.invalidate_cache_prefix(f"dir_file_count:{top_level}")

        if plugin_id:
            if invalidate_plugin_catalog:
                self.invalidate_cache_prefix("plugin_catalog:")
            self.invalidate_cache_prefix("plugin_summary:")
            self.invalidate_cache_prefix("plugin_detail:")
            self.invalidate_cache_prefix(f"dir_file_count:Plugins/{plugin_id}")

        normalized_relative = Path(relative_path).as_posix().strip()
        if normalized_relative:
            self.invalidate_cache_prefix(f"plugin_package_hash:v1:{normalized_relative}")
            self.invalidate_cache_prefix(f"plugin_archive_meta:v1:{normalized_relative}")

    # -------------------------------------------------------------------
    # Audit log helpers
    # -------------------------------------------------------------------

    def write_audit(
        self,
        *,
        actor_type: str = "system",
        actor_id: str = "",
        action: str,
        target_type: str = "",
        target_id: str = "",
        ip: str = "",
        user_agent: str = "",
        detail: str = "",
    ):
        try:
            db = self.get_db()
            db.execute(
                """INSERT INTO audit_log
                   (actor_type, actor_id, action, target_type, target_id, ip, user_agent, detail, created_at)
                   VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?)""",
                (actor_type, actor_id, action, target_type, target_id, ip, user_agent, detail, now_iso()),
            )
            db.commit()
            db.close()
        except Exception as exc:
            print(f"[audit_log] write failed: {exc}")

    def get_audit_log(
        self,
        *,
        action: str | None = None,
        actor: str | None = None,
        target: str | None = None,
        since: str | None = None,
        until: str | None = None,
        limit: int = 100,
        offset: int = 0,
    ) -> list[dict[str, Any]]:
        db = None
        try:
            db = self.get_db()
            where, params = self._audit_log_filter(
                action=action, actor=actor, target=target, since=since, until=until,
            )

            rows = db.execute(
                f"SELECT * FROM audit_log WHERE {where} ORDER BY id DESC LIMIT ? OFFSET ?",
                [*params, limit, offset],
            ).fetchall()
            return [dict(r) for r in rows]
        except Exception:
            return []
        finally:
            if db is not None:
                db.close()

    @staticmethod
    def _audit_log_filter(
        *,
        action: str | None = None,
        actor: str | None = None,
        target: str | None = None,
        since: str | None = None,
        until: str | None = None,
    ) -> tuple[str, list[Any]]:
        conditions: list[str] = []
        params: list[Any] = []
        if action:
            conditions.append("action = ?")
            params.append(action)
        if actor:
            conditions.append("(actor_id LIKE ? OR actor_type LIKE ?)")
            params.extend([f"%{actor}%", f"%{actor}%"])
        if target:
            conditions.append("(target_id LIKE ? OR target_type LIKE ?)")
            params.extend([f"%{target}%", f"%{target}%"])
        if since:
            conditions.append("created_at >= ?")
            params.append(since)
        if until:
            conditions.append("created_at <= ?")
            params.append(until)
        return " AND ".join(conditions) if conditions else "1=1", params

    def get_audit_log_page(
        self,
        *,
        action: str | None = None,
        actor: str | None = None,
        target: str | None = None,
        since: str | None = None,
        until: str | None = None,
        limit: int = 100,
        offset: int = 0,
    ) -> dict[str, Any]:
        db = None
        try:
            db = self.get_db()
            where, params = self._audit_log_filter(
                action=action, actor=actor, target=target, since=since, until=until,
            )
            db.execute("BEGIN")
            total_row = db.execute(
                f"SELECT COUNT(*) AS total FROM audit_log WHERE {where}",
                params,
            ).fetchone()
            rows = db.execute(
                f"SELECT * FROM audit_log WHERE {where} ORDER BY id DESC LIMIT ? OFFSET ?",
                [*params, limit, offset],
            ).fetchall()
            return {
                "entries": [dict(row) for row in rows],
                "total": int(total_row["total"]) if total_row else 0,
            }
        except Exception:
            return {"entries": [], "total": 0}
        finally:
            if db is not None:
                db.close()

    # -------------------------------------------------------------------
    # Index state helpers
    # -------------------------------------------------------------------

    def get_all_index_states(self) -> dict[str, dict[str, Any]]:
        """Return all index_state rows keyed by scope."""
        return self.index_states.get_all()

    # -------------------------------------------------------------------
    # Cache cleanup
    # -------------------------------------------------------------------

    def cleanup_expired_cache(self) -> int:
        """Delete expired cache_entry rows. Returns count deleted."""
        try:
            db = self.get_db()
            cursor = db.execute(
                "DELETE FROM cache_entry WHERE expires_at <= ?", (now_ts(),)
            )
            deleted = cursor.rowcount
            db.commit()
            db.close()
            return deleted
        except Exception as exc:
            print(f"[cache] cleanup failed: {exc}")
            return 0

    # -------------------------------------------------------------------
    # DB status helpers
    # -------------------------------------------------------------------

    def backup_db(self, dest_path: Path) -> bool:
        """Create a transactionally consistent, integrity-checked backup."""
        source_key = os.path.normcase(os.path.abspath(str(self._db_path)))
        destination_key = os.path.normcase(os.path.abspath(str(dest_path)))
        if source_key == destination_key:
            print("[db] backup failed: destination must differ from source")
            return False

        temp_path = dest_path.with_name(
            f".{dest_path.name}.{os.getpid()}.{id(self):x}.tmp"
        )
        source: sqlite3.Connection | None = None
        target: sqlite3.Connection | None = None
        try:
            dest_path.parent.mkdir(parents=True, exist_ok=True)
            temp_path.unlink(missing_ok=True)
            source = self.get_db()
            target = sqlite3.connect(str(temp_path), timeout=15)
            source.backup(target)
            target.commit()
            check = target.execute("PRAGMA quick_check").fetchone()
            if not check or str(check[0]).lower() != "ok":
                raise sqlite3.DatabaseError(
                    f"backup integrity check failed: {check[0] if check else 'no result'}"
                )
            target.close()
            target = None
            source.close()
            source = None
            os.replace(temp_path, dest_path)
            return True
        except Exception as exc:
            print(f"[db] backup failed: {exc}")
            return False
        finally:
            if target is not None:
                target.close()
            if source is not None:
                source.close()
            try:
                temp_path.unlink(missing_ok=True)
            except OSError:
                pass

    def get_db_status(self) -> dict[str, Any]:
        """Return database status information for admin dashboard."""
        status: dict[str, Any] = {}
        try:
            db = self.get_db()
            status["db_path"] = str(self._db_path)
            try:
                status["db_size_bytes"] = self._db_path.stat().st_size
            except OSError:
                status["db_size_bytes"] = 0

            row = db.execute("SELECT COUNT(*) AS cnt FROM cache_entry").fetchone()
            status["cache_entry_count"] = row["cnt"] if row else 0

            row = db.execute(
                "SELECT COUNT(*) AS cnt FROM cache_entry WHERE expires_at <= ?", (now_ts(),)
            ).fetchone()
            status["expired_cache_entry_count"] = row["cnt"] if row else 0

            row = db.execute("SELECT COUNT(*) AS cnt FROM plugin_index WHERE is_deleted = 0").fetchone()
            status["plugin_index_count"] = row["cnt"] if row else 0

            row = db.execute("SELECT COUNT(*) AS cnt FROM package_index WHERE is_deleted = 0").fetchone()
            status["package_index_count"] = row["cnt"] if row else 0

            row = db.execute("SELECT COUNT(*) AS cnt FROM release_index WHERE is_deleted = 0").fetchone()
            status["release_index_count"] = row["cnt"] if row else 0

            row = db.execute("SELECT COUNT(*) AS cnt FROM update_index WHERE is_deleted = 0").fetchone()
            status["update_index_count"] = row["cnt"] if row else 0

            row = db.execute("SELECT COUNT(*) AS cnt FROM tool_index WHERE is_deleted = 0").fetchone()
            status["tool_index_count"] = row["cnt"] if row else 0

            db.close()
            status["plugin_index_state"] = self.index_states.get("plugins")
            status["index_states"] = self.index_states.get_all()
        except Exception as exc:
            status["error"] = str(exc)
        return status


# ---------------------------------------------------------------------------
# Cache key constants and TTL values
# ---------------------------------------------------------------------------

APP_RELEASES_CACHE_KEY = "app_releases:v1"
APP_RELEASES_CACHE_TTL_SECONDS = 300      # 5 min
PLUGIN_INFO_CACHE_TTL_SECONDS = 86400     # 24 h
MARKDOWN_RENDER_CACHE_TTL_SECONDS = 3600     # 1 h
