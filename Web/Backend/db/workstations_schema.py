"""Operator-maintained workstation identities and immutable acceptance history."""

import sqlite3


def create_workstations_schema(db: sqlite3.Connection) -> None:
    db.executescript("""
        CREATE TABLE IF NOT EXISTS workstations (
            id                  TEXT PRIMARY KEY,
            customer            TEXT NOT NULL,
            project             TEXT NOT NULL,
            name                TEXT NOT NULL,
            name_key            TEXT NOT NULL,
            device_id           TEXT,
            bound_at            TEXT,
            notes               TEXT NOT NULL,
            archived            INTEGER NOT NULL DEFAULT 0 CHECK (archived IN (0, 1)),
            revision            INTEGER NOT NULL CHECK (revision > 0),
            baseline_revision   INTEGER,
            updated_at          TEXT NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS idx_workstations_name
            ON workstations(name_key) WHERE archived = 0;
        CREATE UNIQUE INDEX IF NOT EXISTS idx_workstations_device
            ON workstations(device_id) WHERE archived = 0 AND device_id IS NOT NULL;
        CREATE INDEX IF NOT EXISTS idx_workstations_list
            ON workstations(archived, updated_at DESC, id);

        CREATE TABLE IF NOT EXISTS workstation_revisions (
            workstation_id  TEXT NOT NULL REFERENCES workstations(id),
            revision        INTEGER NOT NULL,
            action          TEXT NOT NULL,
            profile_json    TEXT NOT NULL,
            baseline_json   TEXT,
            actor_type      TEXT NOT NULL,
            actor_id        TEXT NOT NULL,
            recorded_at     TEXT NOT NULL,
            PRIMARY KEY (workstation_id, revision)
        ) WITHOUT ROWID;
    """)
