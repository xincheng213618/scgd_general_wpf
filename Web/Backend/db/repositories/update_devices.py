"""Page identified devices across update activity and optional feedback."""

import json
from collections import Counter
from collections.abc import Collection
from contextlib import closing
from ipaddress import ip_address

from db.repositories.update_history import latest_update_source
from db.repositories.update_requests import latest_app_check_source
from services.update_history import is_update_device_id


# Receipts predating server timestamps only have the client's installation time.
_APP_INSTALLS = """
    SELECT receipt.device_id, receipt.operation_id,
           COALESCE(receipt.received_at, receipt.completed_at) AS recorded_at,
           receipt.received_at IS NULL AS use_completion_time,
           json_extract(part.value, '$.toVersion') AS version, receipt.report_ip, receipt.report_location
    FROM update_install_history AS receipt, json_each(receipt.components_json) AS part
    WHERE json_extract(part.value, '$.componentType') = 'app'
"""


def _request_time_as_utc(value: str) -> str:
    # The request writer saves UTC with zero or six fractional digits. Receipts
    # use seven digits and a Z suffix. Match that format for the same sort order.
    return f"""SUBSTR({value}, 1, 19) || '.' ||
        CASE WHEN SUBSTR({value}, 20, 1) = '.' THEN SUBSTR({value}, 21, 6) || '0'
             ELSE '0000000' END || 'Z'"""


def list_device_versions(get_db, *, device_ids: list[str], page: int, page_size: int, before: str | None = None) -> dict:
    """Keep every main app check and each unique installation, including repeated versions."""
    records = f"""
        WITH app_installs AS ({_APP_INSTALLS}),
        records AS (
            SELECT id, 'check' AS kind, {_request_time_as_utc("requested_at")} AS recordedAt,
                   'received' AS timeSource, client_version AS version, report_ip AS reportIp,
                   report_location AS reportLocation
            FROM update_request_log
            WHERE device_id IN (SELECT value FROM json_each(:ids)) AND component_type = 'app' AND request_kind = 'check'
            UNION ALL
            SELECT CASE WHEN :grouped THEN device_id || ':' || operation_id ELSE operation_id END, 'installed', recorded_at,
                   CASE WHEN use_completion_time THEN 'completed' ELSE 'received' END,
                   version, report_ip, report_location
            FROM app_installs WHERE device_id IN (SELECT value FROM json_each(:ids))
        )
    """
    where = "WHERE recordedAt <= :before" if before else ""
    params = {"ids": json.dumps(device_ids), "grouped": len(device_ids) > 1, "before": before,
              "limit": page_size, "offset": (page - 1) * page_size}
    with closing(get_db()) as db:
        db.execute("BEGIN")
        total = db.execute(f"{records} SELECT COUNT(*) FROM records {where}", params).fetchone()[0]
        rows = db.execute(f"""
            {records} SELECT * FROM records {where}
            ORDER BY recordedAt DESC, kind, id DESC LIMIT :limit OFFSET :offset
        """, params).fetchall()
    return {"items": [dict(row) for row in rows], "total": total, "page": page, "pageSize": page_size}


def _add_source(db, item):
    if "latestUpdateSource" not in item:
        source = latest_update_source(db, item["deviceId"])
        item["latestUpdateSource"] = source
        item["fallbackCheckSource"] = (
            latest_app_check_source(db, item["deviceId"]) if source and not source["reportIp"] else None
        )


def _machine_key(item) -> str:
    return (item["machineName"] or "").strip().casefold()


def _machine_ip_groups(db, items, anchor: str | None):
    """Group in activity order, using exactly the source displayed by the device list."""
    names = [_machine_key(item) for item in items]
    counts = Counter(names)
    if anchor:
        anchor_name = next((name for item, name in zip(items, names) if item["deviceId"] == anchor), None)
        if anchor_name is None:
            return []
    groups = {}
    for item, name in zip(items, names):
        if anchor and name != anchor_name:
            continue
        key = item["deviceId"]
        # Most names are unique. Avoid reading their timelines until they reach the requested page.
        if name and counts[name] > 1 and not item.get("feedbackOnly"):
            _add_source(db, item)
            source = item["fallbackCheckSource"] or item["latestUpdateSource"]
            if source and source["reportIp"]:
                try:
                    key = (name, ip_address(source["reportIp"]))
                except ValueError:
                    pass  # A historical placeholder is not a shared address.
        groups.setdefault(key, []).append(item)
    if anchor:
        return [members for members in groups.values() if any(item["deviceId"] == anchor for item in members)]
    return list(groups.values())


def _summarize_group(members, version_times):
    if len(members) == 1:
        return members[0]
    # Feedback activity can put an older client first. Pick the version by report/receipt
    # time, not by version number, so a later rollback is reflected in the summary.
    current = max(members, key=lambda item: version_times[item["deviceId"]])
    source = max(members, key=lambda item: item["latestUpdateSource"]["updatedAt"])
    summary = dict(current, deviceIds=[item["deviceId"] for item in members], latestUpdateSource=source["latestUpdateSource"],
                   fallbackCheckSource=source["fallbackCheckSource"])
    for field in ("requestCount", "downloadCount"):
        summary[field] = sum(item[field] for item in members)
    for field in ("lastRequestAt", "lastDownloadAt", "lastFeedbackAt"):
        if latest := max((item.get(field) or "" for item in members)):
            summary[field] = latest
    summary["latestDownload"] = max(
        (item["latestDownload"] for item in members if item["latestDownload"]),
        key=lambda download: download["updatedAt"], default=None,
    )
    return summary


def _device_groups(
    db, *, group_by_machine_ip: bool, feedback_devices: dict[str, tuple[str | None, str | None]] | None,
    machine: str = "", component_type: str = "", exact_machine_name: bool = False,
    display_names: dict[str, str] | None = None, limit: int = -1, offset: int = 0,
):
    name_matches = "INSTR(LOWER(machine_name), LOWER(:machine)) > 0"
    aliases = []
    filter_sql = "device_id > ''"
    # A grouped detail link may reference either route, including a previous representative.
    anchor = machine.lower() if group_by_machine_ip and not exact_machine_name and is_update_device_id(machine.lower()) else None
    if anchor:
        machine = ""
    if machine:
        if exact_machine_name:
            machine = machine.casefold()
            name_matches = "machine_casefold(machine_name) = :machine"
            filter_sql += " AND device_id IN (SELECT device_id FROM named_devices)"
        elif is_update_device_id(machine.lower()):
            machine = machine.lower()
            filter_sql += " AND device_id = :machine"
        else:
            aliases = [name for name, label in (display_names or {}).items() if machine.casefold() in label.casefold()]
            if aliases:
                name_matches = f"({name_matches} OR machine_casefold(machine_name) IN (SELECT value FROM json_each(:aliases)))"
            filter_sql += " AND device_id IN (SELECT device_id FROM named_devices)"
    device_filter_sql = filter_sql
    if component_type:
        filter_sql += " AND component_type = :component_type"

    parameters = {
        "machine": machine,
        "component_type": component_type,
        "page_size": limit,
        "offset": offset,
        "feedback": json.dumps(feedback_devices or {}),
        "aliases": json.dumps(aliases),
    }
    if (exact_machine_name and machine) or aliases:
        db.create_function(
            "machine_casefold", 1, lambda value: value.casefold() if isinstance(value, str) else None,
            deterministic=True,
        )
    rows = db.execute(
        f"""
        WITH feedback_devices AS (
            SELECT key AS device_id, json_extract(value, '$[0]') AS machine_name,
                   json_extract(value, '$[1]') AS received_at
            FROM json_each(:feedback)
        ),
        named_devices AS (
            SELECT device_id FROM update_request_log
            WHERE device_id > '' AND {name_matches}
            UNION
            SELECT device_id FROM update_history
            WHERE device_id > '' AND {name_matches}
            UNION
            SELECT device_id FROM update_install_history
            WHERE device_id > '' AND {name_matches}
            UNION
            SELECT device_id FROM feedback_devices WHERE {name_matches}
        ),
        activity AS (
            SELECT device_id, {_request_time_as_utc("MAX(requested_at)")} AS last_request_at,
                   NULL AS last_download_at, NULL AS last_install_at, COUNT(*) AS request_count, 0 AS download_count,
                   NULL AS last_feedback_at
            FROM update_request_log
            WHERE {filter_sql}
            GROUP BY device_id
            UNION ALL
            SELECT device_id, NULL, MAX(updated_at), NULL, 0, COUNT(*), NULL
            FROM update_history
            WHERE {filter_sql}
            GROUP BY device_id
            UNION ALL
            SELECT device_id, NULL, NULL, MAX(completed_at), 0, 0, NULL
            FROM update_install_history
            WHERE :component_type = '' AND {device_filter_sql}
            GROUP BY device_id
            UNION ALL
            SELECT device_id, NULL, NULL, NULL, 0, 0, received_at
            FROM feedback_devices
            WHERE :component_type = '' AND {device_filter_sql}
        ),
        devices AS (
            SELECT device_id, MAX(last_request_at) AS last_request_at, MAX(last_download_at) AS last_download_at,
                   SUM(request_count) AS request_count, SUM(download_count) AS download_count,
                   MAX(COALESCE(last_request_at, last_download_at, last_install_at)) IS NULL AS feedback_only,
                   MAX(COALESCE(last_request_at, last_download_at, last_install_at, last_feedback_at)) AS last_activity_at
            FROM activity
            GROUP BY device_id
        ),
        totals AS (SELECT COUNT(*) AS total FROM devices),
        page AS (
            SELECT * FROM devices
            ORDER BY last_activity_at DESC, device_id
            LIMIT :page_size OFFSET :offset
        )
        SELECT totals.total, page.device_id AS deviceId,
               page.feedback_only,
               (
                   SELECT machine_name FROM (
                       SELECT machine_name, {_request_time_as_utc("requested_at")} AS observed_at,
                              2 AS source_order
                       FROM (
                           SELECT machine_name, requested_at
                           FROM update_request_log
                           WHERE device_id = page.device_id AND TRIM(machine_name) <> ''
                           ORDER BY requested_at DESC, id DESC LIMIT 1
                       )
                       UNION ALL
                       SELECT machine_name, updated_at, 0
                       FROM (
                           SELECT machine_name, updated_at
                           FROM update_history
                           WHERE device_id = page.device_id AND TRIM(machine_name) <> ''
                           ORDER BY updated_at DESC, event_id DESC LIMIT 1
                       )
                       UNION ALL
                       SELECT machine_name, completed_at, 1
                       FROM (
                           SELECT machine_name, completed_at
                           FROM update_install_history
                           WHERE device_id = page.device_id AND TRIM(machine_name) <> ''
                           ORDER BY completed_at DESC, operation_id DESC LIMIT 1
                       )
                   )
                   ORDER BY observed_at DESC, source_order DESC LIMIT 1
               ) AS machineName,
               page.last_request_at AS lastRequestAt, page.last_download_at AS lastDownloadAt,
               page.request_count AS requestCount, page.download_count AS downloadCount
        FROM totals LEFT JOIN page ON 1 = 1
        ORDER BY page.last_activity_at DESC, page.device_id
        """,
        parameters,
    ).fetchall()

    items = [dict(row) for row in rows if row["deviceId"] is not None]
    for item in items:
        del item["total"]
        if item.pop("feedback_only"):
            item["feedbackOnly"] = True
        if feedback_devices and item["deviceId"] in feedback_devices:
            _, received_at = feedback_devices[item["deviceId"]]
            if received_at:
                item["lastFeedbackAt"] = received_at

    if group_by_machine_ip:
        groups = _machine_ip_groups(db, items, anchor)
        total = len(groups)
    else:
        groups = [[item] for item in items]
        total = rows[0]["total"]

    # A feedback name is a display fallback only. It must never merge two update histories.
    for item in items:
        if not item["machineName"] and feedback_devices and item["deviceId"] in feedback_devices:
            item["machineName"] = feedback_devices[item["deviceId"]][0]
    return groups, total


def _overview_counts(db, feedback_devices, groups=None) -> Counter[str]:
    if groups is None:
        groups, _ = _device_groups(db, group_by_machine_ip=True, feedback_devices=feedback_devices)
    return Counter(name for group in groups if (name := _machine_key(group[0])))


def device_machine_counts(get_db, feedback_devices: dict[str, tuple[str | None, str | None]]) -> Counter[str]:
    """Count current overview rows per name, before search and paging, without loading version details."""
    with closing(get_db()) as db:
        db.execute("BEGIN")
        return _overview_counts(db, feedback_devices)


def list_update_devices(
    get_db, *, machine: str, component_type: str, page: int, page_size: int, exact_machine_name: bool = False,
    include_update_source: bool = False, feedback_devices: dict[str, tuple[str | None, str | None]] | None = None,
    display_names: dict[str, str] | None = None, group_by_machine_ip: bool = False,
    legacy_names: Collection[str] = (),
) -> dict:
    offset = (page - 1) * page_size
    include_update_source = include_update_source or group_by_machine_ip
    with closing(get_db()) as db:
        db.execute("BEGIN")
        groups, total = _device_groups(
            db, machine=machine, component_type=component_type, exact_machine_name=exact_machine_name,
            feedback_devices=feedback_devices, display_names=display_names, group_by_machine_ip=group_by_machine_ip,
            limit=-1 if group_by_machine_ip else page_size, offset=0 if group_by_machine_ip else offset,
        )
        overview = groups if group_by_machine_ip and not machine and not component_type else None
        if group_by_machine_ip:
            groups = groups[offset:offset + page_size]

        # Only load the selected page's versions and downloads, in the same read transaction.
        selected = {item["deviceId"]: item for group in groups for item in group}
        version_times = {}
        details = db.execute(
            f"""
            WITH app_installs AS ({_APP_INSTALLS}),
                 page AS (SELECT value AS device_id FROM json_each(:ids))
            SELECT page.device_id, last_report.client_version AS lastReportedAppVersion,
                   {_request_time_as_utc("last_report.requested_at")} AS reported_at,
                   CASE WHEN :include_update_source THEN (
                       SELECT json_array(recorded_at, version) FROM app_installs
                       WHERE device_id = page.device_id
                         AND recorded_at > COALESCE({_request_time_as_utc("last_report.requested_at")}, '')
                       ORDER BY recorded_at DESC, operation_id DESC LIMIT 1
                   ) END AS newer_install,
                   latest_download.updated_at AS download_updated_at,
                   latest_download.from_version AS download_from_version,
                   latest_download.to_version AS download_to_version,
                   latest_download.component_type AS download_component_type,
                   latest_download.component_id AS download_component_id
            FROM page
            LEFT JOIN update_request_log AS last_report ON last_report.id = (
                SELECT id FROM update_request_log
                WHERE device_id = page.device_id AND TRIM(client_version) <> ''
                ORDER BY requested_at DESC, id DESC LIMIT 1
            )
            LEFT JOIN update_history AS latest_download
                ON latest_download.device_id = page.device_id
                AND latest_download.event_id = (
                    SELECT event_id FROM update_history
                    WHERE device_id = page.device_id AND component_type = :download_component
                    ORDER BY updated_at DESC, event_id DESC LIMIT 1
                )
            """,
            {"ids": json.dumps(list(selected)), "include_update_source": include_update_source,
             "download_component": component_type or "app"},
        )
        for row in details:
            item = selected[row["device_id"]]
            item["lastReportedAppVersion"] = row["lastReportedAppVersion"]
            item["latestDownload"] = {
                "updatedAt": row["download_updated_at"], "fromVersion": row["download_from_version"],
                "toVersion": row["download_to_version"], "componentType": row["download_component_type"],
                "componentId": row["download_component_id"],
            } if row["download_updated_at"] else None
            if include_update_source:
                _add_source(db, item)
                recorded_at, version = json.loads(row["newer_install"]) if row["newer_install"] else (None, None)
                item["installedAppVersionAfterReport"] = version
                version_times[item["deviceId"]] = recorded_at or row["reported_at"] or ""

        items = [_summarize_group(group, version_times) for group in groups]
        # A filter or direct device link must not turn a shared name into a unique match.
        counts = None
        for item in items:
            name = _machine_key(item)
            if name not in legacy_names:
                continue
            if counts is None:
                counts = _overview_counts(db, feedback_devices, overview)
            if counts[name] > 1:
                item["legacyCandidateCount"] = counts[name]

    return {"items": items, "total": total, "page": page, "pageSize": page_size}
