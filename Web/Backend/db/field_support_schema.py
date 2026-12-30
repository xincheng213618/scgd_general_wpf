"""Admin records kept separately from uploaded feedback and the original sample library."""
import sqlite3


def create_regression_schema(db: sqlite3.Connection) -> None:
    db.executescript("""
        CREATE TABLE IF NOT EXISTS regression_samples (
            id                   TEXT PRIMARY KEY,
            feedback_id          TEXT NOT NULL,
            sample_ref           TEXT NOT NULL,
            algorithm            TEXT NOT NULL,
            expected             TEXT NOT NULL,
            fixed_version        TEXT NOT NULL,
            archived             INTEGER NOT NULL DEFAULT 0 CHECK (archived IN (0, 1)),
            revision             INTEGER NOT NULL CHECK (revision > 0),
            definition_revision  INTEGER NOT NULL CHECK (definition_revision BETWEEN 1 AND revision),
            updated_at           TEXT NOT NULL,
            UNIQUE(feedback_id, algorithm, sample_ref)
        );
        CREATE INDEX IF NOT EXISTS idx_regression_queue
            ON regression_samples(archived, updated_at DESC, id);
        CREATE INDEX IF NOT EXISTS idx_regression_algorithm
            ON regression_samples(archived, algorithm, updated_at DESC, id);
        CREATE TABLE IF NOT EXISTS regression_events (
            sample_id            TEXT NOT NULL REFERENCES regression_samples(id),
            revision             INTEGER NOT NULL,
            definition_revision  INTEGER NOT NULL,
            action               TEXT NOT NULL CHECK (action IN ('create','edit','archive','restore','result')),
            definition_json      TEXT,
            tested_version       TEXT,
            outcome              TEXT CHECK(outcome IN ('pass','fail','blocked')),
            observed             TEXT,
            actor_type           TEXT NOT NULL,
            actor_id             TEXT NOT NULL,
            recorded_at          TEXT NOT NULL,
            PRIMARY KEY (sample_id, revision)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS idx_regression_result
            ON regression_events(sample_id, definition_revision, revision DESC) WHERE action='result';
    """)


def create_restore_drill_schema(db: sqlite3.Connection) -> None:
    db.execute("""
        CREATE TABLE IF NOT EXISTS db_restore_drills (
            id               INTEGER PRIMARY KEY,
            backup_name      TEXT NOT NULL,
            file_stamp       TEXT NOT NULL,
            checked_at       TEXT NOT NULL,
            actor_type       TEXT NOT NULL,
            actor_id         TEXT NOT NULL,
            duration_ms      INTEGER NOT NULL,
            source_version   INTEGER,
            target_version   INTEGER NOT NULL,
            status           TEXT NOT NULL CHECK(status IN ('passed','failed')),
            checks_json      TEXT NOT NULL
        )
    """)
    db.execute("CREATE INDEX IF NOT EXISTS idx_db_drills_backup ON db_restore_drills(backup_name, id DESC)")
