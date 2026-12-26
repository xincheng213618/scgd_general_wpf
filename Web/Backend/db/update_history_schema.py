"""Schema for desktop update downloads and completed installations."""

import sqlite3

from db.schema_version import _add_column_if_missing


def create_update_history_schema(db: sqlite3.Connection) -> None:
    db.executescript(
        """
        CREATE TABLE IF NOT EXISTS update_history (
            device_id      TEXT NOT NULL,
            event_id       TEXT NOT NULL,
            machine_name   TEXT NOT NULL,
            component_type TEXT NOT NULL CHECK (component_type IN ('app', 'plugin')),
            component_id   TEXT NOT NULL,
            from_version   TEXT,
            to_version     TEXT NOT NULL,
            updated_at     TEXT NOT NULL,
            PRIMARY KEY (device_id, event_id)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS idx_update_history_time
            ON update_history(updated_at DESC, device_id DESC, event_id DESC);
        CREATE INDEX IF NOT EXISTS idx_update_history_type_time
            ON update_history(component_type, updated_at DESC, device_id DESC, event_id DESC);
        CREATE INDEX IF NOT EXISTS idx_update_history_device_time
            ON update_history(device_id, updated_at DESC, event_id DESC);
        CREATE INDEX IF NOT EXISTS idx_update_history_machine
            ON update_history(machine_name COLLATE NOCASE, device_id);

        CREATE TABLE IF NOT EXISTS update_install_history (
            device_id       TEXT NOT NULL,
            operation_id    TEXT NOT NULL,
            machine_name    TEXT NOT NULL,
            completed_at    TEXT NOT NULL,
            received_at     TEXT,
            components_json TEXT NOT NULL,
            report_ip       TEXT,
            report_location TEXT,
            PRIMARY KEY (device_id, operation_id)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS idx_update_install_device_time
            ON update_install_history(device_id, completed_at DESC, operation_id DESC);
        CREATE INDEX IF NOT EXISTS idx_update_install_machine
            ON update_install_history(machine_name COLLATE NOCASE, device_id);

        CREATE TABLE IF NOT EXISTS update_history_submit_rate_limits (
            bucket        TEXT PRIMARY KEY,
            window_start  INTEGER NOT NULL,
            attempt_count INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_update_history_submit_window
            ON update_history_submit_rate_limits(window_start);
        """
    )
    _add_column_if_missing(db, "update_install_history", "received_at TEXT")
    _add_column_if_missing(db, "update_install_history", "report_ip TEXT")
    _add_column_if_missing(db, "update_install_history", "report_location TEXT")
