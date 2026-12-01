"""
Configuration loading for ColorVision Marketplace.

Loads config.json over DEFAULT_CONFIG and provides validation helpers.
"""

from __future__ import annotations

import json
import os
from pathlib import Path
from typing import Any

BASE_DIR = Path(__file__).resolve().parent

DEFAULT_CONFIG: dict[str, Any] = {
    "storage_path": str(BASE_DIR / "storage"),
    "app_download_replica_path": "",
    "host": "0.0.0.0",
    "port": 9998,
    "debug": False,
    "secret_key": "change-this-in-production",
    "app_release_keep_count": 5,
    "plugin_package_keep_count": 3,
    "transfer_upload_dir": "Transfer",
    "anonymous_transfer_upload_enabled": False,
    "anonymous_transfer_max_bytes": 2 * 1024 * 1024 * 1024,
    "access_analytics_enabled": True,
    "access_analytics_queue_size": 4096,
    "access_analytics_batch_size": 128,
    "access_analytics_flush_interval_seconds": 0.5,
    "access_analytics_retention_days": 90,
    "reporting_utc_offset_minutes": 480,
    "job_run_retention_days": 30,
    "audit_log_retention_days": 365,
    "admin_db_backup_keep_count": 10,
    "public_registration_enabled": True,
    "upload_auth": {"username": "admin", "password": "admin"},
}

DEFAULT_SECRET_KEY: str = DEFAULT_CONFIG["secret_key"]
DEFAULT_UPLOAD_AUTH: dict[str, str] = dict(DEFAULT_CONFIG["upload_auth"])

MAX_UPLOAD_SIZE_BYTES = 500 * 1024 * 1024  # 500 MB
MAX_FEEDBACK_FILES = 10
MAX_FEEDBACK_FIELD_LENGTH = 4000


def get_data_directory() -> Path:
    """Locate the configuration and database for this backend instance."""
    override = os.environ.get("COLORVISION_WEB_DATA_DIR")
    if override is None:
        return BASE_DIR
    directory = Path(override)
    if not directory.is_absolute() or not directory.is_dir():
        raise ValueError("COLORVISION_WEB_DATA_DIR must be an existing absolute directory")
    return directory


def load_config(data_directory: Path | None = None) -> dict[str, Any]:
    """Load configuration by merging config.json over DEFAULT_CONFIG."""
    config = dict(DEFAULT_CONFIG)
    config["upload_auth"] = dict(DEFAULT_UPLOAD_AUTH)
    data_directory = data_directory if data_directory is not None else get_data_directory()
    config_file = data_directory / "config.json"
    if "COLORVISION_WEB_DATA_DIR" in os.environ:
        if not config_file.is_file():
            raise FileNotFoundError("COLORVISION_WEB_DATA_DIR must contain config.json")
        config["storage_path"] = str(data_directory / "storage")
    if config_file.exists():
        with config_file.open(encoding="utf-8-sig") as f:
            loaded = json.load(f)
        if isinstance(loaded.get("upload_auth"), dict):
            config["upload_auth"].update(loaded["upload_auth"])
        for key, value in loaded.items():
            if key == "upload_auth":
                continue
            config[key] = value
    return config


def get_upload_auth(config: dict[str, Any]) -> tuple[str, str]:
    """Extract upload credentials from config."""
    auth_config = config.get("upload_auth") or {}
    if not isinstance(auth_config, dict):
        auth_config = {}
    username = str(auth_config.get("username", "")).strip()
    password = str(auth_config.get("password", ""))
    return username, password


def validate_runtime_config(
    config: dict[str, Any],
    *,
    default_secret_key: str = DEFAULT_SECRET_KEY,
    default_upload_auth: dict[str, str] | None = None,
) -> list[str]:
    """Check for insecure default configuration values. Returns list of issues."""
    if default_upload_auth is None:
        default_upload_auth = DEFAULT_UPLOAD_AUTH
    from runtime_health import validate_runtime_config as _validate
    return _validate(
        config,
        default_secret_key=default_secret_key,
        default_upload_auth=default_upload_auth,
    )
