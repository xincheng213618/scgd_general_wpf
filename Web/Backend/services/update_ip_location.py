"""Resolve device update sources from the packaged offline IP database."""

from __future__ import annotations

import ipaddress
import logging
from contextlib import closing
from functools import lru_cache
from pathlib import Path


_DATA_DIRECTORY = Path(__file__).resolve().parents[1] / "geoip"
_LOGGER = logging.getLogger(__name__)


@lru_cache(maxsize=2)
def _database_index(version: int) -> tuple[str, bytes] | None:
    path = _DATA_DIRECTORY / f"ip2region_v{version}.xdb"
    try:
        from ip2region import util

        util.verify_from_file(str(path))
        return str(path), util.load_vector_index_from_file(str(path))
    except Exception:
        _LOGGER.warning("Offline IPv%s update IP location data is unavailable", version, exc_info=True)
        return None


def _format_location(region: str) -> str | None:
    fields = region.split("|")
    if len(fields) != 5:
        return None

    country, province, city, provider = (field.strip() for field in fields[:4])
    places = list(dict.fromkeys(place for place in (country, province, city) if place and place != "0"))
    if provider and provider != "0" and provider not in places:
        return " · ".join((" ".join(places), provider)) if places else provider
    return " ".join(places) or None


@lru_cache(maxsize=4096)
def _lookup_public_ip(address: ipaddress.IPv4Address | ipaddress.IPv6Address) -> str | None:
    database = _database_index(address.version)
    if database is None:
        return None

    try:
        from ip2region import searcher, util

        path, index = database
        version = util.IPv4 if address.version == 4 else util.IPv6
        with closing(searcher.new_with_vector_index(version, path, index)) as lookup:
            return _format_location(lookup.search(str(address)))
    except Exception:
        _LOGGER.debug("Could not resolve an update source in the offline IPv%s data", address.version, exc_info=True)
        return None


def lookup_update_ip_location(report_ip: str | None) -> str | None:
    """Return the location of a server-observed source address, if known."""
    if not report_ip:
        return None
    try:
        address = ipaddress.ip_address(report_ip)
    except ValueError:
        return None

    if isinstance(address, ipaddress.IPv6Address) and address.ipv4_mapped is not None:
        address = address.ipv4_mapped
    if not address.is_global or address.is_multicast or address.is_reserved:
        return None
    return _lookup_public_ip(address)
