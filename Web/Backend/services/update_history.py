"""Fields accepted from desktop update downloads and completed installations."""

from __future__ import annotations

import hashlib
import hmac
import ipaddress
import re
from datetime import datetime, timezone
from typing import NamedTuple


COMPONENT_TYPES = ("app", "plugin")
MAX_MACHINE_LENGTH = 255
MAX_BATCH_EVENTS = 50
MAX_INSTALL_COMPONENTS = 200
_DEVICE_KEY = re.compile(r"[0-9a-f]{64}")
_EVENT_ID = re.compile(r"[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}")
_TIMESTAMP = re.compile(
    r"(?P<seconds>[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2})"
    r"(?:\.(?P<fraction>[0-9]{1,7}))?(?P<offset>Z|[+-](?:[01][0-9]|2[0-3]):[0-5][0-9])"
)


class UpdateEvent(NamedTuple):
    event_id: str
    component_type: str
    component_id: str
    from_version: str | None
    to_version: str
    updated_at: str


class UpdateSubmission(NamedTuple):
    machine_name: str
    events: list[UpdateEvent]


class InstalledUpdateSubmission(NamedTuple):
    machine_name: str
    operation_id: str
    completed_at: str
    components: list[UpdateEvent]


def update_device_id(key: str) -> str | None:
    if _DEVICE_KEY.fullmatch(key) is None:
        return None
    return hashlib.sha256(key.encode("utf-8")).hexdigest()


def is_update_device_id(value: object) -> bool:
    return isinstance(value, str) and _DEVICE_KEY.fullmatch(value) is not None


def normalize_update_ip(value: object) -> str | None:
    if not isinstance(value, str) or len(value) > 45 or "%" in value:
        return None
    try:
        address = ipaddress.ip_address(value)
    except ValueError:
        return None
    if isinstance(address, ipaddress.IPv6Address) and address.ipv4_mapped:
        address = address.ipv4_mapped
    return str(address)


def submission_source_id(remote_address: str | None, secret: str | bytes) -> str:
    try:
        address = ipaddress.ip_address(remote_address or "")
        if isinstance(address, ipaddress.IPv6Address):
            address = address.ipv4_mapped or ipaddress.IPv6Network((address, 64), strict=False).network_address
        network = address.packed
    except ValueError:
        network = b"unknown"
    key = secret.encode("utf-8") if isinstance(secret, str) else secret
    return hmac.digest(key, b"update-history-source:" + network, "sha256").hex()


def _checked_text(value: object, name: str, limit: int) -> str:
    if not isinstance(value, str) or not 1 <= len(value) <= limit or not value.isprintable() or not value.strip():
        raise ValueError(f"{name} must be a nonempty string of at most {limit} characters")
    return value.strip()


def normalize_update_timestamp(value: object, *, field: str) -> str:
    message = f"{field} must be an ISO 8601 timestamp with a timezone"
    match = _TIMESTAMP.fullmatch(value) if isinstance(value, str) else None
    if match is None:
        raise ValueError(message)
    offset = "+00:00" if match["offset"] == "Z" else match["offset"]
    try:
        timestamp = datetime.fromisoformat(match["seconds"] + offset).astimezone(timezone.utc)
    except (ValueError, OverflowError) as exc:
        raise ValueError(message) from exc
    # Retain the seventh fractional digit emitted by DateTimeOffset. A fixed
    # UTC representation keeps byte order and chronological order aligned.
    fraction = (match["fraction"] or "").ljust(7, "0")
    seconds = timestamp.replace(tzinfo=None).isoformat(timespec="seconds")
    return f"{seconds}.{fraction}Z"


def _parse_event(value: object) -> UpdateEvent:
    if not isinstance(value, dict):
        raise ValueError("Each event must be an object")
    event_id = value.get("eventId")
    if not isinstance(event_id, str) or _EVENT_ID.fullmatch(event_id) is None:
        raise ValueError("eventId must be a UUID")
    component_type = value.get("componentType")
    if component_type not in COMPONENT_TYPES:
        raise ValueError("componentType must be app or plugin")
    component_id = _checked_text(value.get("componentId"), "componentId", 128)
    if component_type == "app" and component_id != "ColorVision":
        raise ValueError("App componentId must be ColorVision")
    previous = value.get("fromVersion")
    from_version = None if previous is None or previous == "" else _checked_text(previous, "fromVersion", 128)
    to_version = _checked_text(value.get("toVersion"), "toVersion", 128)
    return UpdateEvent(
        event_id.lower(), component_type, component_id, from_version, to_version,
        normalize_update_timestamp(value.get("updatedAt"), field="updatedAt"),
    )


def parse_update_submission(value: object) -> UpdateSubmission:
    if not isinstance(value, dict):
        raise ValueError("A JSON object is required")
    machine_name = _checked_text(value.get("machineName"), "machineName", MAX_MACHINE_LENGTH)
    events = value.get("events")
    if not isinstance(events, list) or not 1 <= len(events) <= MAX_BATCH_EVENTS:
        raise ValueError(f"events must contain between 1 and {MAX_BATCH_EVENTS} entries")
    return UpdateSubmission(machine_name, [_parse_event(event) for event in events])


def parse_installed_update_submission(value: dict) -> InstalledUpdateSubmission:
    machine_name = _checked_text(value.get("machineName"), "machineName", MAX_MACHINE_LENGTH)
    operation_id = value.get("operationId")
    if not isinstance(operation_id, str) or _EVENT_ID.fullmatch(operation_id) is None:
        raise ValueError("operationId must be a UUID")
    if "events" in value:
        raise ValueError("An installation must send components without download events")
    entries = value.get("components")
    if not isinstance(entries, list) or not 1 <= len(entries) <= MAX_INSTALL_COMPONENTS:
        raise ValueError(f"components must contain between 1 and {MAX_INSTALL_COMPONENTS} entries")
    components = [_parse_event(entry) for entry in entries]
    completed_at = components[0].updated_at
    if any(component.updated_at != completed_at for component in components):
        raise ValueError("All installation components must have the same completion time")
    if len({(part.component_type, part.component_id.casefold()) for part in components}) != len(components):
        raise ValueError("Installation component IDs must be unique")
    if len({part.event_id for part in components}) != len(components):
        raise ValueError("Installation component event IDs must be unique")
    return InstalledUpdateSubmission(machine_name, operation_id.lower(), completed_at, components)
