from __future__ import annotations

from dataclasses import dataclass
from pathlib import Path
from typing import Any, Callable

from app_releases import (
    build_app_release_context,
    reconcile_app_release_history as reconcile_app_release_history_impl,
    scan_app_release_artifacts as scan_app_release_artifacts_impl,
)
from download_stats import get_download_counts, hash_ip, record_download
from plugin_marketplace import (
    reconcile_all_plugin_package_histories as reconcile_all_plugin_package_histories_impl,
    reconcile_plugin_package_history as reconcile_plugin_package_history_impl,
)
from storage_paths import resolve_storage_file as resolve_storage_file_impl
from services import changelog_catalog
from services.app_publication import get_published_app_version
from services.plugin_index import PluginCatalogUnavailable, get_plugin_catalog_from_index, get_plugin_detail_from_index
from services.request_context import RequestContext


@dataclass(frozen=True)
class MarketplaceCacheSettings:
    app_releases_cache_key: str
    app_releases_cache_ttl_seconds: int


class MarketplaceDataService:
    def __init__(
        self,
        *,
        storage_getter: Callable[[], Path],
        config_getter: Callable[[], dict[str, Any]],
        get_cache_entry: Callable[..., dict[str, Any] | None],
        set_cache_entry: Callable[..., None],
        refresh_related_caches: Callable[..., None],
        get_db: Callable[[], Any],
        cache_settings: MarketplaceCacheSettings,
        cache_manager: Any = None,
    ):
        self._storage_getter = storage_getter
        self._config_getter = config_getter
        self._get_cache_entry = get_cache_entry
        self._set_cache_entry = set_cache_entry
        self._refresh_related_caches = refresh_related_caches
        self._get_db = get_db
        self._cache = cache_settings
        self._cache_manager = cache_manager

    def _storage(self) -> Path:
        return self._storage_getter()

    def _latest_version(self) -> str:
        if self._cache_manager is None:
            return ""
        return get_published_app_version(self._cache_manager, self._storage()) or ""

    def _config(self) -> dict[str, Any]:
        return self._config_getter()

    def request_cached_value(
        self,
        cache_key: str,
        loader: Callable[[], Any],
        request_context: RequestContext | None = None,
    ) -> Any:
        if request_context is None:
            return loader()
        return request_context.values.get_or_load(cache_key, loader)

    def scan_app_release_artifacts(self) -> list[dict[str, Any]]:
        # Try release_index first (fast, no disk scan)
        if self._cache_manager is not None:
            try:
                from services.artifact_index import get_releases_from_index
                indexed = get_releases_from_index(self._cache_manager)
                if indexed is not None:
                    return indexed
            except Exception as exc:
                print(f"[release_index] scan fallback: {exc}")

        return scan_app_release_artifacts_impl(
            self._storage(),
            get_cache_entry=self._get_cache_entry,
            set_cache_entry=self._set_cache_entry,
            cache_key=self._cache.app_releases_cache_key,
            ttl_seconds=self._cache.app_releases_cache_ttl_seconds,
        )

    def get_app_release_context(self) -> dict[str, Any]:
        return build_app_release_context(self.scan_app_release_artifacts())

    def reconcile_app_release_history(self, keep_latest: int | None = None) -> list[dict[str, str]]:
        keep_count = int(keep_latest or self._config().get("app_release_keep_count", 5) or 5)
        if self._cache_manager is not None:
            from services.release_catalog import reconcile_release_catalog_history

            return reconcile_release_catalog_history(self._cache_manager, self._storage(), keep_latest=keep_count)
        return reconcile_app_release_history_impl(
            self._storage(),
            keep_latest=keep_count,
            on_changed=lambda _: self._refresh_related_caches(relative_path="History"),
        )

    def resolve_storage_file(self, relative_path: str) -> Path:
        return resolve_storage_file_impl(
            self._storage(),
            relative_path,
            legacy_update_fallback=True,
        )

    def storage_relative(self, path: Path) -> str:
        try:
            return path.relative_to(self._storage()).as_posix()
        except ValueError:
            return path.name

    def get_download_counts(self) -> dict[str, int]:
        return get_download_counts(self._get_db)

    def get_request_plugin_catalog(
        self,
        request_context: RequestContext | None = None,
    ) -> list[dict]:
        def _load():
            if self._cache_manager is None:
                raise PluginCatalogUnavailable("Plugin catalog is temporarily unavailable")
            indexed = get_plugin_catalog_from_index(
                self._cache_manager, None, summary_only=True, storage=self._storage(),
            )
            return indexed if indexed is not None else []

        return self.request_cached_value("plugin_catalog", _load, request_context)

    def get_plugin_info(
        self, plugin_id: str, *, archive_page: int | None = None, archive_page_size: int = 20,
    ) -> dict[str, Any] | None:
        if self._cache_manager is None:
            raise PluginCatalogUnavailable("Plugin metadata is temporarily unavailable")
        return get_plugin_detail_from_index(
            self._cache_manager, plugin_id, storage=self._storage(),
            archive_page=archive_page, archive_page_size=archive_page_size,
        )

    def reconcile_plugin_package_history(
        self,
        plugin_id: str,
        keep_latest: int | None = None,
    ) -> list[dict[str, str]]:
        keep_count = int(keep_latest or self._config().get("plugin_package_keep_count", 3) or 3)
        return reconcile_plugin_package_history_impl(
            self._storage(),
            plugin_id,
            keep_latest=keep_count,
            on_changed=lambda changed_plugin_id: self._refresh_related_caches(
                plugin_id=changed_plugin_id,
                relative_path=f"Plugins/{changed_plugin_id}",
            ),
        )

    def reconcile_all_plugin_package_histories(self) -> dict[str, list[dict[str, str]]]:
        keep_count = int(self._config().get("plugin_package_keep_count", 3) or 3)
        return reconcile_all_plugin_package_histories_impl(
            self._storage(),
            keep_latest=keep_count,
            on_changed=lambda changed_plugin_id: self._refresh_related_caches(
                plugin_id=changed_plugin_id,
                relative_path=f"Plugins/{changed_plugin_id}",
            ),
        )

    def record_download(
        self,
        plugin_id: str,
        version: str,
        *,
        client_ip: str | None,
        client_version: str,
    ):
        record_download(
            self._get_db,
            plugin_id=plugin_id,
            version=version,
            client_ip=client_ip,
            client_version=client_version,
        )

    @staticmethod
    def hash_ip(ip: str | None) -> str:
        return hash_ip(ip)

    def build_home_release_snapshot(self) -> dict[str, Any] | None:
        if self._cache_manager is None:
            return None
        from services.artifact_index import get_full_releases_from_index

        snapshot = get_full_releases_from_index(
            self._cache_manager, self._storage(), select_published_desktop=False,
        )
        if snapshot is None:
            return None
        context, _assistant = snapshot
        return {
            **context,
            "release_preview_fast": False,
            "archive_count_estimated": False,
            "archive_preview_note": "",
        }

    def build_release_app_info(self) -> dict[str, Any]:
        releases = self.scan_app_release_artifacts()
        return {
            "latest_version": self._latest_version(),
            **build_app_release_context(releases),
        }

    def build_compact_home_app_info(self) -> dict[str, Any] | None:
        """Read the compact home release model directly from a ready index."""
        if self._cache_manager is None:
            return None
        from services.artifact_index import get_compact_home_releases_from_index

        return get_compact_home_releases_from_index(self._cache_manager, storage=self._storage())

    def build_compact_release_page(self, **kwargs: Any) -> dict[str, Any] | None:
        """Read independently paged desktop/Android releases from SQLite."""
        if self._cache_manager is None:
            return None
        from services.artifact_index import get_compact_releases_from_index

        return get_compact_releases_from_index(self._cache_manager, storage=self._storage(), **kwargs)

    def build_home_app_info(self) -> dict[str, Any] | None:
        snapshot = self.build_home_release_snapshot()
        if snapshot is None:
            return None
        try:
            has_changelog, preview_html = changelog_catalog.read_changelog_preview(self._cache_manager, self._storage())
        except changelog_catalog.ChangelogCatalogUnavailable:
            has_changelog, preview_html = False, ""
        return {
            **snapshot,
            "has_changelog": has_changelog,
            "changelog_preview_html": preview_html,
        }

    def build_changelog_app_info(self) -> dict[str, Any]:
        return changelog_catalog.build_changelog_app_info(self._cache_manager, self._storage(), compact=False)

    def build_compact_changelog_app_info(self) -> dict[str, Any]:
        """Build only the fields consumed by the compact changelog page."""
        return changelog_catalog.build_changelog_app_info(self._cache_manager, self._storage(), compact=True)

    def build_paged_changelog_context(self, *, page: int, page_size: int) -> dict[str, Any]:
        """Build a bounded changelog page without changing the legacy compact response."""
        return changelog_catalog.build_changelog_page(self._cache_manager, self._storage(), page=page, page_size=page_size)

    def get_request_home_app_info(
        self,
        request_context: RequestContext | None = None,
    ) -> dict[str, Any] | None:
        return self.request_cached_value(
            "home_app_info", self.build_home_app_info, request_context
        )

    def get_request_compact_home_app_info(
        self,
        request_context: RequestContext | None = None,
    ) -> dict[str, Any] | None:
        return self.request_cached_value(
            "compact_home_app_info",
            self.build_compact_home_app_info,
            request_context,
        )

    def get_request_release_app_info(
        self,
        request_context: RequestContext | None = None,
    ) -> dict[str, Any]:
        return self.request_cached_value(
            "release_app_info", self.build_release_app_info, request_context
        )

    def get_request_compact_release_page(self, **kwargs: Any) -> dict[str, Any] | None:
        return self.build_compact_release_page(**kwargs)

    def get_request_changelog_app_info(
        self,
        request_context: RequestContext | None = None,
    ) -> dict[str, Any]:
        return self.request_cached_value(
            "changelog_app_info", self.build_changelog_app_info, request_context
        )

    def get_request_compact_changelog_app_info(
        self,
        request_context: RequestContext | None = None,
    ) -> dict[str, Any]:
        return self.request_cached_value(
            "compact_changelog_app_info",
            self.build_compact_changelog_app_info,
            request_context,
        )

    def get_request_paged_changelog_context(
        self,
        *,
        page: int,
        page_size: int,
    ) -> dict[str, Any]:
        return self.build_paged_changelog_context(page=page, page_size=page_size)

    def build_home_tool_preview(self) -> dict[str, Any]:
        from services.artifact_index import get_tool_index_snapshot

        snapshot = get_tool_index_snapshot(self._cache_manager, self._storage(), limit=8) if self._cache_manager else None
        rows = snapshot[0] if snapshot is not None else []
        items = [
            {
                "name": row["name"], "is_dir": row["is_dir"],
                "path": row["relative_path"], "relative_path": row["relative_path"],
                "modified": (row["modified_display"] or row["modified"] or "")[:19],
                "size": row["size"] or 0, "file_count": row["file_count"] or 0,
            }
            for row in rows
        ]
        dir_count = sum(1 for item in items if item["is_dir"])
        return {
            "items": items,
            "summary": {
                "item_count": len(items), "total_items": len(items),
                "dir_count": dir_count, "directory_count": dir_count,
                "file_count": len(items) - dir_count, "total_size": sum(item["size"] for item in items),
            },
        }

    def get_request_home_tool_preview(
        self,
        request_context: RequestContext | None = None,
    ) -> dict[str, Any]:
        return self.request_cached_value(
            "home_tool_preview", self.build_home_tool_preview, request_context
        )

    def get_app_info(self) -> dict[str, Any]:
        release_context = self.get_app_release_context()
        return {
            "latest_version": self._latest_version(),
            **changelog_catalog.read_changelog_content(self._cache_manager, self._storage()),
            **release_context,
        }

