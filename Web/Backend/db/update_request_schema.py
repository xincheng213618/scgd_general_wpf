"""Additive schema for the update service's request history."""

from db.schema_version import _add_column_if_missing


def create_update_request_schema(db):
    db.execute("""
        CREATE TABLE IF NOT EXISTS update_request_log (
            id INTEGER PRIMARY KEY,
            requested_at TEXT NOT NULL,
            day TEXT NOT NULL,
            source_hint TEXT,
            device_id TEXT,
            machine_name TEXT,
            component_type TEXT NOT NULL,
            component_id TEXT,
            request_kind TEXT NOT NULL,
            client_version TEXT,
            target_version TEXT,
            status INTEGER NOT NULL,
            report_ip TEXT,
            report_location TEXT
        )
    """)
    _add_column_if_missing(db, "update_request_log", "report_ip TEXT")
    _add_column_if_missing(db, "update_request_log", "report_location TEXT")
    db.execute("CREATE INDEX IF NOT EXISTS idx_update_request_day ON update_request_log(day)")
    db.execute("CREATE INDEX IF NOT EXISTS idx_update_request_time ON update_request_log(requested_at DESC, id DESC)")
    for column in ("device_id", "source_hint", "component_type"):
        db.execute(f"CREATE INDEX IF NOT EXISTS idx_update_request_{column} "
                   f"ON update_request_log ({column}, requested_at DESC, id DESC)")
