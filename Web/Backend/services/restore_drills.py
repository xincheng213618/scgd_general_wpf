"""Restore one named server snapshot into a disposable private database, never the live DB."""
from __future__ import annotations

import os
import re
import shutil
import sqlite3
import tempfile
import threading
import time
from contextlib import closing
from datetime import datetime
from pathlib import Path

from db.repositories.restore_drills import record_drill
from db.schema_version import CURRENT_SCHEMA_VERSION, ensure_schema_version, read_schema_version
from db.update_history_schema import create_update_history_schema
from db.update_request_schema import create_update_request_schema
from db_cache import CacheManager, now_iso
from services.account_security_cleanup import BACKUP_SECURITY_SCRUB_VERSION, TRANSIENT_SECURITY_TABLES
from services.admin_data_retention import MANUAL_BACKUP_NAME_PATTERN, backup_file_stamp, snapshot_copy_issue
from services.database_backup import reserve_snapshot_copy
from services.request_context import RequestContext

_DRILL_LOCK = threading.Lock()
_TIMEOUT_SECONDS = 120
_CHECKS = ("copy", "integrity", "schema", "privacy", "read_write", "cleanup")


class SnapshotChanged(Exception):
    """The selected file is gone, no longer a plain snapshot, or has been modified."""


class _CheckFailed(Exception):
    """Only messages explicitly suitable for operators are returned or persisted."""


def _check_time(deadline: float) -> None:
    if time.monotonic() > deadline:
        raise _CheckFailed("演练超过时间限制，请在维护窗口离线检查此备份。")


def _check_source(path: Path, stamp: str) -> os.stat_result:
    try:
        info = path.lstat()
        if (snapshot_copy_issue(path, info) or path.resolve(strict=True).parent != path.parent
                or backup_file_stamp(info) != stamp):
            raise SnapshotChanged()
        return info
    except OSError as exc:
        raise SnapshotChanged() from exc


def _copy_snapshot(source: Path, stamp: str, destination: Path, deadline: float) -> None:
    with reserve_snapshot_copy():
        before = _check_source(source, stamp)
        if shutil.disk_usage(destination.parent).free < before.st_size + 32 * 1024 * 1024:
            raise _CheckFailed("数据盘空间不足，需要能容纳一份副本并预留至少 32 MiB。")
        try:
            stream = source.open("rb")
        except FileNotFoundError as exc:
            raise SnapshotChanged() from exc
        with stream, destination.open("xb") as output:
            if not os.path.samestat(before, os.fstat(stream.fileno())):
                raise SnapshotChanged()
            remaining = before.st_size
            while remaining:
                _check_time(deadline)
                chunk = stream.read(min(1024 * 1024, remaining))
                if not chunk:
                    raise SnapshotChanged()
                output.write(chunk)
                remaining -= len(chunk)
        _check_source(source, stamp)


def _check_schema(db: sqlite3.Connection) -> int:
    """Compare with an empty installation. Do not backfill absent business tables to get a pass."""
    actual = {row[0] for row in db.execute("SELECT name FROM sqlite_master WHERE type='table'")}
    with closing(sqlite3.connect(":memory:")) as reference:
        reference.row_factory = sqlite3.Row
        reference.execute("PRAGMA foreign_keys=ON")
        CacheManager.initialize_schema(reference)
        tables = [row[0] for row in reference.execute(
            "SELECT name FROM sqlite_master WHERE type='table' AND name NOT GLOB 'sqlite_*' ORDER BY name"
        )]
        for table in tables:
            if table not in actual:
                raise _CheckFailed(f"副本缺少后台所需的表 {table}。")
            columns = "SELECT name FROM pragma_table_info(?)"
            available = {row[0] for row in db.execute(columns, (table,))}
            for (column,) in reference.execute(columns, (table,)):
                if column not in available:
                    raise _CheckFailed(f"副本缺少后台所需的字段 {table}.{column}。")
        return len(tables)


def _validate_database(path: Path, checks: dict[str, str], report: dict, deadline: float) -> None:
    # Never open the source with SQLite. Run migrations and a durable write solely on the copy.
    if path.stat().st_size < 100:
        raise _CheckFailed("备份文件为空或不完整。")
    with closing(sqlite3.connect(path.as_uri() + "?mode=rw", uri=True, timeout=3)) as db:
        db.set_progress_handler(lambda: int(time.monotonic() > deadline), 10000)
        db.execute("PRAGMA trusted_schema=OFF")
        db.execute("PRAGMA foreign_keys=ON")
        if db.execute("PRAGMA integrity_check(1)").fetchone() != ("ok",):
            raise _CheckFailed("SQLite 完整性检查未通过。")
        if db.execute("PRAGMA foreign_key_check").fetchone():
            raise _CheckFailed("备份中存在失效的外键引用。")
        checks["integrity"] = "完整性和外键检查通过。"

        # Historical migrations address named columns, as in CacheManager.get_db().
        db.row_factory = sqlite3.Row
        version = read_schema_version(db)
        if type(version) is not int or not 0 < version < 2**31:
            raise _CheckFailed("未找到可识别的后台数据库版本。")
        report["source_version"] = version
        if version > CURRENT_SCHEMA_VERSION:
            raise _CheckFailed("备份来自更新的后台版本，请使用兼容的服务演练。")
        ensure_schema_version(db)
        # Before v33 these additive tables shipped independently of the schema version.
        if version < 33:
            create_update_history_schema(db)
            create_update_request_schema(db)
            db.commit()
        checked = _check_schema(db)
        if read_schema_version(db) != CURRENT_SCHEMA_VERSION or db.execute("PRAGMA foreign_key_check").fetchone():
            raise _CheckFailed("副本升级后结构或外键检查未通过。")
        checks["schema"] = f"副本 v{version} → v{CURRENT_SCHEMA_VERSION}，已核对 {checked} 张表及其必需字段。"

        marker = db.execute("SELECT value FROM schema_version WHERE key='backup_security_scrub'").fetchone()
        if not marker or type(marker[0]) is not int or marker[0] < BACKUP_SECURITY_SCRUB_VERSION:
            raise _CheckFailed("缺少账号安全清理标记，请重新创建已清理的备份。")
        for table in TRANSIENT_SECURITY_TABLES:
            if db.execute(f"SELECT 1 FROM {table} LIMIT 1").fetchone():
                raise _CheckFailed("快照仍有临时登录或恢复状态，请核对备份清理结果。")
        checks["privacy"] = "账号安全清理标记有效，临时认证表为空。"

        db.execute("CREATE TABLE cv_restore_write_probe (id INTEGER PRIMARY KEY)")
        db.execute("INSERT INTO cv_restore_write_probe VALUES (1)")
        db.commit()
    with closing(sqlite3.connect(path.as_uri() + "?mode=ro", uri=True, timeout=3)) as reopened:
        reopened.execute("PRAGMA trusted_schema=OFF")
        if reopened.execute("SELECT id FROM cv_restore_write_probe").fetchone() != (1,):
            raise _CheckFailed("重新打开副本后无法读回测试数据。")
    _check_time(deadline)
    checks["read_write"] = "副本已提交测试写入，关闭并重新打开后读回成功。"


def run_restore_drill(cache: CacheManager, context: RequestContext, payload: object) -> dict:
    if not isinstance(payload, dict) or payload.keys() != {"name", "stamp"}:
        raise ValueError("请从备份清单选择一份快照。")
    name, stamp = payload["name"], payload["stamp"]
    if (not isinstance(name, str) or not name.isascii() or not MANUAL_BACKUP_NAME_PATTERN.fullmatch(name)
            or not isinstance(stamp, str) or not re.fullmatch("[0-9a-f]{64}", stamp)):
        raise ValueError("快照标识无效。")
    try:
        datetime.strptime(name, "marketplace_backup_%Y%m%d_%H%M%S.db")
    except ValueError:
        raise ValueError("快照名称中的日期无效。") from None

    if not _DRILL_LOCK.acquire(blocking=False):
        raise BlockingIOError("已有恢复演练在执行，请稍后刷新。")
    try:
        root = cache.db_path.parent.resolve(strict=True)
        source = root / name
        if source == cache.db_path.resolve():
            raise SnapshotChanged()
        _check_source(source, stamp)
        started = time.monotonic()
        deadline = started + _TIMEOUT_SECONDS
        report = {"backup_name": name, "file_stamp": stamp, "source_version": None,
                  "target_version": CURRENT_SCHEMA_VERSION}
        checks: dict[str, str] = {}
        failure = None
        directory = None
        cleanup_failed = False
        try:
            with tempfile.TemporaryDirectory(prefix=".cv-restore-", dir=root) as directory:
                try:
                    local = Path(directory) / "restored.db"
                    _copy_snapshot(source, stamp, local, deadline)
                    checks["copy"] = "快照已复制至独立临时目录。"
                    _validate_database(local, checks, report, deadline)
                except BlockingIOError:
                    raise
                except _CheckFailed as exc:
                    failure = str(exc)
                except (sqlite3.Error, OSError, ValueError, OverflowError, LookupError, TypeError):
                    failure = ("演练超过时间限制，请在维护窗口离线检查。" if time.monotonic() > deadline
                               else "本项检查失败，请核对快照完整性、版本兼容性及磁盘状态。")
            checks["cleanup"] = "已移除演练副本。"
        except BlockingIOError:
            raise
        except OSError:
            if directory is None:
                failure = "无法创建隔离目录，请检查数据盘空间和权限。"
            else:
                cleanup_failed = True
                if "copy" not in checks and not failure:
                    failure = "未能取得稳定的快照副本，请刷新备份清单后再试。"
        failed_stage = next((key for key in _CHECKS if key not in checks), None)
        report.update(
            status="failed" if failure or cleanup_failed else "passed", checked_at=now_iso(),
            duration_ms=max(0, int((time.monotonic() - started) * 1000)), checks=[],
        )
        for stage in _CHECKS:
            if stage == "cleanup" and cleanup_failed:
                status, detail = "failed", "临时目录清理失败，请管理员检查数据目录中残留的演练副本。"
            elif stage in checks:
                status, detail = "passed", checks[stage]
            elif stage == failed_stage and failure:
                status, detail = "failed", failure
            else:
                status, detail = "skipped", "前序检查未通过。"
            report["checks"].append({"stage": stage, "status": status, "detail": detail})
        return record_drill(cache, context, report)
    finally:
        _DRILL_LOCK.release()
