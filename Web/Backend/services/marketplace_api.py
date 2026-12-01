"""Typed use-case facades consumed by marketplace HTTP routes."""

from __future__ import annotations

import json
import logging
import sqlite3
from dataclasses import dataclass
from pathlib import Path, PurePosixPath
from typing import Any, BinaryIO, Callable

from werkzeug.exceptions import HTTPException

from catalog_view_models import (
    ALLOWED_CATALOG_SORTS,
    ALLOWED_CATALOG_SORT_ORDERS,
    build_plugin_detail_api_result,
    build_plugin_search_api_result,
    build_plugin_update_metadata_api_result,
    collect_catalog_categories,
    normalize_catalog_sort_name,
)
from db_cache import CacheManager
from marketplace_services import MarketplaceDataService
from package_publish import (
    extract_package_version,
    persist_plugin_metadata,
    update_latest_release_file,
    validate_api_publish_request,
)
from plugin_marketplace import reconcile_plugin_package_history
from services.app_download_replicas import (
    configured_app_download_replica_root,
    find_app_download_replica,
    is_app_download_replica_path,
    register_app_download_replica,
)
from services.app_latest_version_cache import set_latest_version_cache
from services.app_package_lookup import AppPackageIndexUnavailable, find_app_installer_path, find_app_update_path
from services.app_publication import set_published_app_version
from services.artifact_delivery import ArtifactDeliveryService
from services.changelog_publication import ChangelogSource, record_changelog_publication
from services.plugin_index import (
    PluginCatalogUnavailable,
    PluginPublicationConflict,
    has_plugin_catalog_snapshot,
    refresh_plugin_index,
)
from services.plugin_publication_recovery import (
    PluginPublicationJournal,
    PluginPublicationRecoveryError,
    require_plugin_publication_clear,
)
from services.public_storage import is_public_storage_root_file
from services.release_catalog import is_release_catalog_path, publish_release_catalog_file
from services.request_context import RequestContext
from services.setup_download import DownloadAssistantInvalid, SETUP_RELATIVE_PATH, record_download_assistant
from services.update_catalog import is_direct_update_catalog_path, publish_update_catalog_file
from storage_paths import (
    is_safe_id,
    is_safe_version,
    normalize_relative_path,
    resolve_legacy_update_file,
    resolve_storage_file,
    sanitize_filename,
)
from storage_uploads import PluginFileTransaction, UploadWorkflowError, publish_plugin_files, store_legacy_upload
from update_retention import parse_update_filename


_logger = logging.getLogger(__name__)


def _desktop_artifact_version(relative_path: str) -> tuple[str, str] | None:
    from app_releases import extract_release_version

    parts = PurePosixPath(relative_path).parts
    if len(parts) == 2 and parts[0] == "Update":
        parsed = parse_update_filename(parts[1])
        if parsed:
            return "update", parsed["version"]
    if len(parts) == 1 and relative_path.lower().endswith(".exe") and is_public_storage_root_file(relative_path):
        version = extract_release_version(relative_path)
        if version:
            return "installer", version
    return None


class MarketplaceQueryError(ValueError):
    pass


@dataclass(frozen=True)
class PublishPackageCommand:
    package: Any
    plugin_id: str
    version: str
    name: str
    description: str
    author: str
    category: str
    requires_version: str
    changelog: str
    icon: Any = None


class MarketplaceCatalogService:
    def __init__(
        self,
        data: MarketplaceDataService,
        cache: CacheManager,
        *,
        storage_getter: Callable[[], Path],
        render_markdown: Callable[..., Any],
    ):
        self._data = data
        self._cache = cache
        self._storage_getter = storage_getter
        self._render_markdown = render_markdown

    def search(
        self,
        request_context: RequestContext,
        *,
        keyword: str,
        category: str,
        author: str,
        sort_by: str,
        sort_order: str,
        page: int,
        page_size: int,
    ) -> dict[str, Any]:
        normalized_sort = normalize_catalog_sort_name(sort_by)
        if normalized_sort not in ALLOWED_CATALOG_SORTS:
            raise MarketplaceQueryError("Invalid SortBy parameter")
        if sort_order not in ALLOWED_CATALOG_SORT_ORDERS:
            raise MarketplaceQueryError("Invalid SortOrder parameter")
        return build_plugin_search_api_result(
            self._data.get_request_plugin_catalog(request_context),
            keyword=keyword,
            category=category,
            author=author,
            sort_by=normalized_sort,
            sort_order=sort_order,
            page=page,
            page_size=page_size,
            icon_url_builder=self.icon_url,
        )

    def categories(self, request_context: RequestContext) -> list[str]:
        return collect_catalog_categories(
            self._data.get_request_plugin_catalog(request_context)
        )

    def detail(
        self,
        plugin_id: str,
        *,
        view: str = "full",
        archive_page: int = 1,
        archive_page_size: int = 20,
    ) -> dict[str, Any] | None:
        visible_archive_page = archive_page if view == "compact" else None
        info = self._data.get_plugin_info(
            plugin_id, archive_page=visible_archive_page, archive_page_size=archive_page_size,
        )
        if not info:
            return None
        if view == "update":
            return build_plugin_update_metadata_api_result(info)
        return build_plugin_detail_api_result(
            info,
            icon_url_builder=self.icon_url,
            render_markdown=self._render_markdown,
            include_raw_documents=view != "compact",
            archive_page=visible_archive_page,
            archive_page_size=archive_page_size,
        )

    def latest_versions(self, plugin_ids: list[str]) -> dict[str, str]:
        from services.app_latest_version_cache import read_plugin_latest_versions

        return read_plugin_latest_versions(self._storage_getter(), plugin_ids, self._cache)

    @staticmethod
    def icon_url(plugin_id: str) -> str:
        return f"/plugins/{plugin_id}/icon"


class MarketplaceStorageService:
    def __init__(self, storage_getter: Callable[[], Path]):
        self._storage_getter = storage_getter

    @property
    def root(self) -> Path:
        return self._storage_getter()

    @staticmethod
    def is_safe_id(value: str) -> bool:
        return is_safe_id(value)

    @staticmethod
    def is_safe_version(value: str) -> bool:
        return is_safe_version(value)

    def legacy_path(self, filepath: str) -> tuple[Path, bool]:
        path = self.root / filepath
        if filepath.partition("/")[0].casefold() == "update" and not path.exists():
            legacy_update = resolve_legacy_update_file(self.root, filepath)
            if legacy_update is not None:
                return legacy_update, True
        return path, False


class MarketplacePackageService:
    def __init__(
        self,
        data: MarketplaceDataService,
        cache: CacheManager,
        storage: MarketplaceStorageService,
        *,
        max_upload_size_bytes: int,
        config_getter: Callable[[], dict[str, Any]],
    ):
        self._data = data
        self._cache = cache
        self._storage = storage
        self._max_upload_size_bytes = max_upload_size_bytes
        self._config_getter = config_getter

    def resolve_download(self, plugin_id: str, version: str) -> Path | None:
        self.ensure_download_ready(plugin_id)
        filename = f"{plugin_id}-{version}.cvxp"
        current = self._storage.root / "Plugins" / plugin_id / filename
        if current.exists():
            return current
        history = self._storage.root / "History" / "Plugins" / plugin_id / filename
        return history if history.exists() else None

    def ensure_download_ready(self, plugin_id: str) -> None:
        require_plugin_publication_clear(self._cache, self._storage.root, plugin_id)

    def record_download(
        self,
        plugin_id: str,
        version: str,
        *,
        client_ip: str | None,
        client_version: str,
    ) -> None:
        self._data.record_download(
            plugin_id,
            version,
            client_ip=client_ip,
            client_version=client_version,
        )

    def publish(
        self,
        command: PublishPackageCommand,
        request_context: RequestContext,
    ) -> dict[str, str]:
        storage = self._storage.root
        upload_request = validate_api_publish_request(
            command.package,
            command.plugin_id,
            command.version,
            sanitize_filename=sanitize_filename,
            validate_plugin_id=is_safe_id,
            validate_version=is_safe_version,
        )
        plugin_id = upload_request.plugin_id
        version = upload_request.version
        expected_latest = version

        def prepare_sidecars(plugin_dir: Path, staged: Path) -> None:
            nonlocal expected_latest
            expected_latest = update_latest_release_file(
                staged, version, read_text_file=lambda _: self._read_latest_marker(plugin_dir / "LATEST_RELEASE"),
                version_tuple=self._version_tuple,
            )
            if expected_latest == version:
                persist_plugin_metadata(
                    staged,
                    plugin_id=plugin_id,
                    version=version,
                    name=command.name or plugin_id,
                    description=command.description,
                    author=command.author,
                    category=command.category,
                    requires_version=command.requires_version,
                    changelog_text=command.changelog,
                    icon_file=command.icon,
                    manifest_loader=lambda _: self._load_manifest(plugin_dir / "manifest.json"),
                )

        def commit(files: PluginFileTransaction) -> None:
            keep_latest = int(self._config_getter().get("plugin_package_keep_count", 3) or 3)
            reconcile_plugin_package_history(
                file_storage, plugin_id, keep_latest=keep_latest,
                move_package=files.move_package, remove_duplicate=files.remove_duplicate,
            )
            refresh_plugin_index(
                self._cache, storage, plugin_id, publication_version=version, expected_latest_version=expected_latest,
                publication_transaction_id=journal.transaction_id,
            )

        try:
            if not has_plugin_catalog_snapshot(self._cache, storage):
                raise PluginCatalogUnavailable("Plugin catalog has not been initialized")
            file_storage = storage.resolve()
            journal = PluginPublicationJournal.begin(self._cache, storage, plugin_id)
            publish_plugin_files(
                file_storage, plugin_id, upload_request.safe_filename, command.package.stream,
                self._max_upload_size_bytes, prepare_sidecars=prepare_sidecars, commit=commit, journal=journal,
            )
        except PluginPublicationConflict as exc:
            raise UploadWorkflowError(str(exc), 409) from exc
        except (PluginCatalogUnavailable, PluginPublicationRecoveryError, OSError, sqlite3.Error) as exc:
            _logger.warning("Unable to publish plugin %s %s", plugin_id, version, exc_info=True)
            raise UploadWorkflowError("Plugin publication is temporarily unavailable", 503) from exc

        self._cache.refresh_related_caches(
            plugin_id=plugin_id,
            relative_path=f"Plugins/{plugin_id}",
        )
        from services.storage_events import audit_plugin_index_refresh

        audit_plugin_index_refresh(self._cache, plugin_id, request_context.actor)
        return {"pluginId": plugin_id, "version": version}

    def legacy_upload(
        self,
        raw_filepath: str,
        stream: BinaryIO,
        authorize_upload: Callable[[str], None],
        request_context_factory: Callable[[], RequestContext],
    ) -> None:
        configured_storage = self._storage.root
        storage = configured_storage.resolve()
        committed_plugin_id = None

        def publish_latest_version(version: str) -> None:
            try:
                relative_path = find_app_installer_path(self._cache, version)
                if relative_path is None:
                    raise UploadWorkflowError("Upload the installer before publishing this version", 409)
                installer = resolve_storage_file(storage, relative_path)
                metadata = installer.stat()
                if metadata.st_size <= 0:
                    raise UploadWorkflowError("The installer is empty", 409)

                config = self._config_getter()
                if is_app_download_replica_path(relative_path) and configured_app_download_replica_root(config) is not None:
                    replica = find_app_download_replica(self._cache, configured_storage, config, relative_path)
                    if (
                        replica is None
                        or replica.size != metadata.st_size
                        or replica.source_modified_ns != metadata.st_mtime_ns
                    ):
                        if not register_app_download_replica(
                            self._cache, configured_storage, config, relative_path, installer, metadata.st_size,
                        ):
                            raise AppPackageIndexUnavailable(relative_path)

                set_published_app_version(self._cache, configured_storage, version)
            except (AppPackageIndexUnavailable, OSError, sqlite3.Error, ValueError) as exc:
                _logger.warning("Unable to publish application version %s", version, exc_info=True)
                raise UploadWorkflowError("Release publication is temporarily unavailable", 503) from exc
            except HTTPException as exc:
                raise UploadWorkflowError("The indexed installer is unavailable", 409) from exc
            set_latest_version_cache(configured_storage, version)

        def publish_download_assistant(size: int) -> None:
            try:
                record_download_assistant(self._cache, configured_storage, size)
            except DownloadAssistantInvalid as exc:
                raise UploadWorkflowError("Invalid download assistant", 409) from exc
            except (OSError, sqlite3.Error) as exc:
                _logger.warning("Unable to record download assistant publication", exc_info=True)
                raise UploadWorkflowError("Download assistant publication is temporarily unavailable", 503) from exc

        def publish_changelog(source: ChangelogSource) -> None:
            try:
                record_changelog_publication(self._cache, configured_storage, source)
            except sqlite3.Error as exc:
                _logger.warning("Unable to record the application changelog", exc_info=True)
                raise UploadWorkflowError("Changelog publication is temporarily unavailable", 503) from exc

        def publish_plugin_version(plugin_id: str, version: str) -> None:
            nonlocal committed_plugin_id
            try:
                refresh_plugin_index(self._cache, configured_storage, plugin_id, publication_version=version)
            except PluginPublicationConflict as exc:
                raise UploadWorkflowError(str(exc), 409) from exc
            except (PluginCatalogUnavailable, OSError, sqlite3.Error) as exc:
                _logger.warning("Unable to publish plugin %s %s", plugin_id, version, exc_info=True)
                raise UploadWorkflowError("Plugin publication is temporarily unavailable", 503) from exc
            committed_plugin_id = plugin_id

        def ensure_plugin_writable(plugin_id: str) -> None:
            try:
                self.ensure_download_ready(plugin_id)
            except PluginPublicationRecoveryError as exc:
                raise UploadWorkflowError(str(exc), 503) from exc

        def on_upload_complete(normalized_path: str):
            if normalized_path.partition("/")[0] != "Plugins":
                return
            from services.storage_events import on_storage_change

            on_storage_change(
                self._cache,
                configured_storage,
                normalized_path,
                actor=request_context_factory().actor,
            )

        uploaded = store_legacy_upload(
            storage=storage,
            raw_filepath=raw_filepath,
            stream=stream,
            max_size=self._max_upload_size_bytes,
            normalize_relative_path=normalize_relative_path,
            authorize_upload=authorize_upload,
            validate_plugin_id=is_safe_id,
            extract_package_version=lambda filename, plugin_id: extract_package_version(
                filename,
                plugin_id,
                sanitize_filename=sanitize_filename,
                validate_version=is_safe_version,
            ),
            is_release_catalog_path=is_release_catalog_path,
            reconcile_plugin_package_history=self._data.reconcile_plugin_package_history,
            refresh_related_caches=self._cache.refresh_related_caches,
            on_upload_complete=on_upload_complete,
            publish_latest_version=publish_latest_version,
            publish_download_assistant=publish_download_assistant,
            publish_changelog=publish_changelog,
            publish_plugin_version=publish_plugin_version,
            ensure_plugin_writable=ensure_plugin_writable,
        )
        if committed_plugin_id is not None:
            from services.storage_events import audit_plugin_index_refresh

            audit_plugin_index_refresh(self._cache, committed_plugin_id, request_context_factory().actor)

        if uploaded.normalized_path.startswith("Tool/"):
            from services.artifact_index import require_tool_catalog_refresh

            register_cvws = uploaded.normalized_path.startswith("Tool/CVWindowsService/")
            try:
                require_tool_catalog_refresh(self._cache, configured_storage, register_cvws=register_cvws)
            except (OSError, sqlite3.Error) as exc:
                _logger.warning("Unable to register uploaded tool file: %s", uploaded.normalized_path, exc_info=True)
                raise UploadWorkflowError("Tool catalog is temporarily unavailable", 503) from exc
            if register_cvws:
                self._cache.invalidate_cache_prefix("cvws_releases:")

        registered_release_path = None
        if is_release_catalog_path(uploaded.normalized_path):
            try:
                keep_latest = int(self._config_getter().get("app_release_keep_count", 5) or 5)
                registered_release_path = publish_release_catalog_file(
                    self._cache, configured_storage, uploaded.normalized_path, uploaded.bytes_written,
                    keep_latest=keep_latest,
                )
            except (OSError, sqlite3.Error, ValueError) as exc:
                _logger.warning("Unable to register uploaded release file: %s", uploaded.normalized_path, exc_info=True)
                raise UploadWorkflowError("Release catalog is temporarily unavailable", 503) from exc

        if is_direct_update_catalog_path(uploaded.normalized_path):
            try:
                publish_update_catalog_file(
                    self._cache, configured_storage, uploaded.normalized_path, uploaded.bytes_written,
                )
            except (OSError, sqlite3.Error, ValueError) as exc:
                _logger.warning("Unable to register uploaded update file: %s", uploaded.normalized_path, exc_info=True)
                raise UploadWorkflowError("Update catalog is temporarily unavailable", 503) from exc

        desktop_artifact = _desktop_artifact_version(uploaded.normalized_path)
        if desktop_artifact is None:
            return

        artifact_type, version = desktop_artifact
        try:
            if artifact_type == "installer":
                indexed_path = find_app_installer_path(self._cache, version)
            else:
                indexed_path = find_app_update_path(self._cache, version)
            if indexed_path is None:
                raise AppPackageIndexUnavailable(uploaded.normalized_path)
            if registered_release_path is not None and Path(indexed_path) != Path(registered_release_path):
                raise AppPackageIndexUnavailable(registered_release_path)
            indexed_target = resolve_storage_file(storage, indexed_path)
            if indexed_target.stat().st_size != uploaded.bytes_written:
                raise AppPackageIndexUnavailable(uploaded.normalized_path)

            config = self._config_getter()
            if (
                is_app_download_replica_path(uploaded.normalized_path)
                and is_app_download_replica_path(indexed_path)
                and configured_app_download_replica_root(config) is not None
            ):
                if indexed_target != uploaded.target or not register_app_download_replica(
                    self._cache, configured_storage, config, indexed_path, indexed_target, uploaded.bytes_written,
                ):
                    raise AppPackageIndexUnavailable(uploaded.normalized_path)
        except (AppPackageIndexUnavailable, HTTPException, OSError, sqlite3.Error, ValueError) as exc:
            _logger.warning("Uploaded application artifact did not become ready: %s", uploaded.normalized_path, exc_info=True)
            raise UploadWorkflowError("Application artifact index is temporarily unavailable", 503) from exc

    @staticmethod
    def _read_latest_marker(path: Path) -> str | None:
        try:
            version = path.read_text(encoding="utf-8").strip()
        except FileNotFoundError:
            return None
        except UnicodeDecodeError as exc:
            raise UploadWorkflowError("The existing plugin release marker is invalid", 409) from exc
        if not is_safe_version(version):
            raise UploadWorkflowError("The existing plugin release marker is invalid", 409)
        return version

    @staticmethod
    def _load_manifest(path: Path) -> dict[str, Any]:
        try:
            manifest = json.loads(path.read_text(encoding="utf-8"))
        except FileNotFoundError:
            return {}
        except (json.JSONDecodeError, UnicodeDecodeError) as exc:
            raise UploadWorkflowError("The existing plugin manifest is invalid", 409) from exc
        if not isinstance(manifest, dict):
            raise UploadWorkflowError("The existing plugin manifest is invalid", 409)
        return manifest

    @staticmethod
    def _version_tuple(version: str) -> tuple[int, ...]:
        return tuple(int(part) for part in version.split(".") if part.isdigit())


@dataclass(frozen=True)
class MarketplaceApiServices:
    catalog: MarketplaceCatalogService
    packages: MarketplacePackageService
    storage: MarketplaceStorageService
    delivery: ArtifactDeliveryService
