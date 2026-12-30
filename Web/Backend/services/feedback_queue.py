"""Searchable inbox fields and on-demand breakdowns from the metadata snapshot.

Only the admin queue can use the current handling values or authorized machine labels.
No attachment bodies, handling history or filesystem paths are indexed here.
"""
from __future__ import annotations

from collections import Counter, defaultdict
from dataclasses import dataclass
from datetime import datetime, timedelta, timezone
from typing import Any, Mapping, Sequence

Record = Mapping[str, Any]
FOCUS_FILTERS = ("week_open", "only_files", "has_files", "no_files", "no_handling", "unverified", "invalid", "repeated")


@dataclass(frozen=True, slots=True)
class FeedbackSearchText:
    message: str
    filenames: tuple[str, ...]
    conclusion: str
    fixed_version: str
    verification: str
    editor: str
    handling_valid: bool
    retest: str

    def match(self, item: Record, needle: str, *, internal: bool, display_name: str) -> str | None:
        for field in ("feedback_id", "user_name", "owner_username", "machine_name", "app_version"):
            if needle in item[field].casefold():
                return field
        if needle in self.message.casefold():
            return "message"
        if any(needle in name.casefold() for name in self.filenames):
            return "attachment"
        if internal:
            if needle in display_name.casefold():
                return "display_name"
            for field in ("conclusion", "fixed_version", "verification", "editor"):
                if needle in getattr(self, field).casefold():
                    return field
        return None

    @property
    def has_handling(self) -> bool:
        return bool(self.conclusion or self.fixed_version or self.verification)


@dataclass(frozen=True, slots=True)
class FeedbackQueueFilters:
    focus: str = ""
    sort: str = "newest"
    exact_machine: bool = False
    exact_version: bool = False
    show_display_names: bool = False
    same_description: str | None = None

    def __post_init__(self):
        if self.focus and self.focus not in FOCUS_FILTERS:
            raise ValueError("Unknown feedback focus filter")
        if self.sort not in ("newest", "oldest", "largest"):
            raise ValueError("Unknown feedback sort order")


@dataclass(frozen=True, slots=True)
class DescriptionGroup:
    records: tuple[Record, ...]
    resolved_count: int


def group_descriptions(records: Sequence[Record]) -> dict[str, DescriptionGroup]:
    """Map a stable ID to its group. Keep numbers, punctuation and case significant."""
    groups = defaultdict(list)
    id_counts = Counter(item["feedback_id"] for item in records)
    for item in records:
        if id_counts[item["feedback_id"]] != 1:
            continue
        description = " ".join(item["_search"].message.split())
        if description and item["metadata_valid"]:
            groups[description].append(item)
    by_id = {}
    for items in groups.values():
        if len(items) > 1:
            group = DescriptionGroup(tuple(items), sum(item["status"] == "resolved" for item in items))
            for item in items:
                by_id[item["feedback_id"]] = group
    return by_id


def focus_filters(item: Record, week_ago: datetime, repeated: bool):
    text: FeedbackSearchText = item["_search"]
    if repeated:
        yield "repeated"
    if item["status"] != "resolved" and item["created_at"] and datetime.fromisoformat(item["created_at"]) <= week_ago:
        yield "week_open"
    if item["attachment_count"]:
        yield "has_files"
        if not text.message.strip():
            yield "only_files"
    else:
        yield "no_files"
    if not text.handling_valid or not item["metadata_valid"]:
        yield "invalid"
    if text.handling_valid:
        if not text.has_handling:
            yield "no_handling"
        if item["status"] == "resolved" and not text.verification:
            yield "unverified"


def queue_breakdown(records: Sequence[Record], labels: dict[str, str], now: datetime) -> dict[str, Any]:
    """Count the filtered set before pagination. Machine names are not unique device IDs."""
    zone = timezone(timedelta(hours=8))
    today = now.astimezone(zone).date()
    stop = datetime.combine(today + timedelta(days=1), datetime.min.time(), tzinfo=zone)
    start = stop - timedelta(days=14)
    dates = {(today - timedelta(days=i)).isoformat(): 0 for i in reversed(range(14))}
    versions = Counter()
    machines = Counter()
    names = {}
    for item in records:
        if item["created_at"]:
            received = datetime.fromisoformat(item["created_at"])
            # Bound before converting to local time, including extreme legacy timestamps.
            if start <= received < stop:
                dates[received.astimezone(zone).date().isoformat()] += 1
        machine = item["machine_name"].strip()
        if machine and len(machine) <= 255 and machine.isprintable():
            key = machine.casefold()
            machines[key] += 1
            names.setdefault(key, machine)
        version = item["app_version"].strip()
        if version and len(version) <= 200 and version.isprintable():
            versions[version] += 1
    return {
        "daily": [{"date": day, "count": count} for day, count in dates.items()],
        "machines": [{"value": names[key], "label": labels.get(key), "count": count}
                     for key, count in machines.most_common(5)],
        "versions": [{"value": value, "count": count} for value, count in versions.most_common(5)],
        "machine_count": len(machines),
        "version_count": len(versions),
    }


def project_feedback_item(record: Record, needle: str, *, internal: bool, display_name: str,
                          same_description: DescriptionGroup | None = None) -> dict[str, Any]:
    """Never serialize the private search index into a list response."""
    item = {key: value for key, value in record.items() if key != "_search"}
    text: FeedbackSearchText = record["_search"]
    if internal:
        if same_description:
            item["same_description"] = {
                "other_count": len(same_description.records) - 1,
                "resolved_count": same_description.resolved_count - int(item["status"] == "resolved"),
            }
        if display_name:
            item["machine_display_name"] = display_name
        if text.handling_valid:
            item["handling_summary"] = {
                "recorded": text.has_handling,
                "fixed_version": text.fixed_version,
                "verification_recorded": bool(text.verification),
                "editor": text.editor,
            }
        else:
            item["handling_invalid"] = True
    if needle:
        field = text.match(item, needle, internal=internal, display_name=display_name)
        item["matched_field"] = field
        if field == "message" and needle not in item["message_preview"].casefold():
            # Case folding can expand a character. Map the hit back into the source text.
            pos = text.message.casefold().index(needle)
            index = 0
            while pos > 0:
                pos -= len(text.message[index].casefold())
                index += 1
            start = max(0, index - 35)
            stop = min(len(text.message), index + len(needle) + 80)
            item["message_preview"] = ("…" if start else "") + text.message[start:stop] + ("…" if stop < len(text.message) else "")
    return item
