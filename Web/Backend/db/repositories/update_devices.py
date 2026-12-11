"""Read a device summary from update activity."""

from contextlib import closing

from services.update_history import is_update_device_id


def _request_time_as_utc(value: str) -> str:
    # The request writer saves UTC with zero or six fractional digits. Receipts
    # use seven digits and a Z suffix. Match that format for the same sort order.
    return f"""SUBSTR({value}, 1, 19) || '.' ||
        CASE WHEN SUBSTR({value}, 20, 1) = '.' THEN SUBSTR({value}, 21, 6) || '0'
             ELSE '0000000' END || 'Z'"""


def list_update_devices(
    get_db, *, machine: str, component_type: str, page: int, page_size: int, exact_machine_name: bool = False,
) -> dict:
    name_matches = "INSTR(LOWER(machine_name), LOWER(:machine)) > 0"
    filter_sql = "device_id > ''"
    if machine:
        if exact_machine_name:
            machine = machine.casefold()
            name_matches = "machine_casefold(machine_name) = :machine"
            filter_sql += " AND device_id IN (SELECT device_id FROM named_devices)"
        elif is_update_device_id(machine.lower()):
            machine = machine.lower()
            filter_sql += " AND device_id = :machine"
        else:
            filter_sql += " AND device_id IN (SELECT device_id FROM named_devices)"
    device_filter_sql = filter_sql
    if component_type:
        filter_sql += " AND component_type = :component_type"

    parameters = {
        "machine": machine,
        "component_type": component_type,
        "download_component": component_type or "app",
        "page_size": page_size,
        "offset": (page - 1) * page_size,
    }
    with closing(get_db()) as db:
        if exact_machine_name and machine:
            db.create_function(
                "machine_casefold", 1, lambda value: value.casefold() if isinstance(value, str) else None,
                deterministic=True,
            )
        rows = db.execute(
            f"""
            WITH named_devices AS (
                SELECT device_id FROM update_request_log
                WHERE device_id > '' AND {name_matches}
                UNION
                SELECT device_id FROM update_history
                WHERE device_id > '' AND {name_matches}
                UNION
                SELECT device_id FROM update_install_history
                WHERE device_id > '' AND {name_matches}
            ),
            activity AS (
                SELECT device_id, {_request_time_as_utc("MAX(requested_at)")} AS last_request_at,
                       NULL AS last_download_at, NULL AS last_install_at, COUNT(*) AS request_count, 0 AS download_count
                FROM update_request_log
                WHERE {filter_sql}
                GROUP BY device_id
                UNION ALL
                SELECT device_id, NULL, MAX(updated_at), NULL, 0, COUNT(*)
                FROM update_history
                WHERE {filter_sql}
                GROUP BY device_id
                UNION ALL
                SELECT device_id, NULL, NULL, MAX(completed_at), 0, 0
                FROM update_install_history
                WHERE :component_type = '' AND {device_filter_sql}
                GROUP BY device_id
            ),
            devices AS (
                SELECT device_id, MAX(last_request_at) AS last_request_at, MAX(last_download_at) AS last_download_at,
                       SUM(request_count) AS request_count, SUM(download_count) AS download_count,
                       MAX(COALESCE(last_request_at, last_download_at, last_install_at)) AS last_activity_at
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
                   page.request_count AS requestCount, page.download_count AS downloadCount,
                   (
                       SELECT client_version FROM update_request_log
                       WHERE device_id = page.device_id AND TRIM(client_version) <> ''
                       ORDER BY requested_at DESC, id DESC LIMIT 1
                   ) AS lastReportedAppVersion,
                   latest_download.updated_at AS download_updated_at,
                   latest_download.from_version AS download_from_version,
                   latest_download.to_version AS download_to_version,
                   latest_download.component_type AS download_component_type,
                   latest_download.component_id AS download_component_id
            FROM totals LEFT JOIN page ON 1 = 1
            LEFT JOIN update_history AS latest_download
                ON latest_download.device_id = page.device_id
                AND latest_download.event_id = (
                    SELECT event_id FROM update_history
                    WHERE device_id = page.device_id AND component_type = :download_component
                    ORDER BY updated_at DESC, event_id DESC LIMIT 1
                )
            ORDER BY page.last_activity_at DESC, page.device_id
            """,
            parameters,
        ).fetchall()

    items = [dict(row) for row in rows if row["deviceId"] is not None]
    for item in items:
        del item["total"]
        latest_download = {
            "updatedAt": item.pop("download_updated_at"),
            "fromVersion": item.pop("download_from_version"),
            "toVersion": item.pop("download_to_version"),
            "componentType": item.pop("download_component_type"),
            "componentId": item.pop("download_component_id"),
        }
        item["latestDownload"] = latest_download if latest_download["updatedAt"] is not None else None
    return {"items": items, "total": rows[0]["total"], "page": page, "pageSize": page_size}
