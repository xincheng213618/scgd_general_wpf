import argparse
import hashlib
import json
import os
import re
import shutil
import subprocess
import zipfile
from dataclasses import dataclass, replace
from pathlib import Path
from typing import Any, Callable
from xml.etree import ElementTree

try:
    from .backend_client import (
        DEFAULT_CONNECT_TIMEOUT,
        DEFAULT_READ_TIMEOUT,
        DEFAULT_UPLOAD_FOLDER,
        DEFAULT_UPLOAD_RETRIES,
        RemoteUploadSettings,
        fetch_latest_version as backend_fetch_latest_version,
        preflight_remote_upload as backend_preflight_remote_upload,
        resolve_upload_base_url,
        resolve_upload_credentials,
        upload_content as backend_upload_content,
        upload_file as backend_upload_file,
    )
    from .service_host_runtime import (
        REQUIRED_SERVICE_HOST_RUNTIME_PATHS,
        installer_contains_relative_path,
        read_installer_source_paths,
        validate_service_host_runtime,
    )
    from .generate_shared_files import build_release_manifest
    from .native_runtime_integrity import ensure_desktop_tools, ensure_native_runtime_integrity
    from .build_update import FULL_RELEASE_ZIP_RE, build_update_packages, get_all_files, get_file_version
    from .desktop_delivery_paths import RETIRED_DESKTOP_OUTPUT_PATHS, installer_project_directory
    from .installer_shared_files import collect_installer_shared_files
    from .optional_camera_runtimes import OptionalCameraRuntime, load_optional_camera_runtimes, optional_camera_runtime_output_paths
    from .build_basic_templates import validate_runtime as validate_basic_template_runtime
    from .operations_watchdog_runtime import (
        REQUIRED_OPERATIONS_WATCHDOG_RUNTIME_PATHS,
        validate_operations_watchdog_runtime,
    )
    from .verify_release import ReleaseVerificationError, read_version, verify_release, verify_remote_size, verify_signature
except ImportError:
    from backend_client import (
        DEFAULT_CONNECT_TIMEOUT,
        DEFAULT_READ_TIMEOUT,
        DEFAULT_UPLOAD_FOLDER,
        DEFAULT_UPLOAD_RETRIES,
        RemoteUploadSettings,
        fetch_latest_version as backend_fetch_latest_version,
        preflight_remote_upload as backend_preflight_remote_upload,
        resolve_upload_base_url,
        resolve_upload_credentials,
        upload_content as backend_upload_content,
        upload_file as backend_upload_file,
    )
    from service_host_runtime import (
        REQUIRED_SERVICE_HOST_RUNTIME_PATHS,
        installer_contains_relative_path,
        read_installer_source_paths,
        validate_service_host_runtime,
    )
    from generate_shared_files import build_release_manifest
    from native_runtime_integrity import ensure_desktop_tools, ensure_native_runtime_integrity
    from build_update import FULL_RELEASE_ZIP_RE, build_update_packages, get_all_files, get_file_version
    from desktop_delivery_paths import RETIRED_DESKTOP_OUTPUT_PATHS, installer_project_directory
    from installer_shared_files import collect_installer_shared_files
    from optional_camera_runtimes import OptionalCameraRuntime, load_optional_camera_runtimes, optional_camera_runtime_output_paths
    from build_basic_templates import validate_runtime as validate_basic_template_runtime
    from operations_watchdog_runtime import (
        REQUIRED_OPERATIONS_WATCHDOG_RUNTIME_PATHS,
        validate_operations_watchdog_runtime,
    )
    from verify_release import ReleaseVerificationError, read_version, verify_release, verify_remote_size, verify_signature
from tqdm import tqdm

VERSION_RE = re.compile(r"(\d+\.\d+\.\d+\.\d+)")
INSTALLER_EXTENSIONS = {".exe", ".msi", ".zip", ".rar"}
DEFAULT_PROJECT_NAME = "ColorVision"
INCREMENTAL_RELEASE_PACKAGE_RE = re.compile(
    r"ColorVision-Update-\[(\d+)\.(\d+)\.(\d+)\.(\d+)\]\.cvx",
    re.IGNORECASE,
)

CVRAW_SYSTEM_INTEGRATION_ASSETS = (
    ("ColorVision.CvRawPropertyHandler.dll", "ColorVision.SystemIntegrations.CvRaw.Handler"),
    ("ColorVision.CvRaw.propdesc", "ColorVision.SystemIntegrations.CvRaw.Schema"),
)

CRITICAL_RUNTIME_PROJECT_OUTPUTS = (
    ("Native/ColorVision.CvRawPropertyHandler/bin/x64/Release/ColorVision.CvRawPropertyHandler.dll", "ColorVision.CvRawPropertyHandler.dll"),
    ("Native/ColorVision.CvRawPropertyHandler/ColorVision.CvRaw.propdesc", "ColorVision.CvRaw.propdesc"),
    ("Engine/ColorVision.Engine/bin/x64/Release/net10.0-windows/ColorVision.Engine.dll", "ColorVision.Engine.dll"),
    ("UI/ColorVision.Common/bin/x64/Release/net10.0-windows7.0/ColorVision.Common.dll", "ColorVision.Common.dll"),
    ("UI/ColorVision.UI/bin/x64/Release/net10.0-windows7.0/ColorVision.UI.dll", "ColorVision.UI.dll"),
    ("UI/ColorVision.Rbac/bin/x64/Release/net10.0-windows7.0/ColorVision.Rbac.dll", "ColorVision.Rbac.dll"),
    ("UI/ColorVision.Database/bin/x64/Release/net10.0-windows7.0/ColorVision.Database.dll", "ColorVision.Database.dll"),
    ("UI/ColorVision.Solution/bin/x64/Release/net10.0-windows7.0/ColorVision.Solution.dll", "ColorVision.Solution.dll"),
    ("UI/ColorVision.ImageEditor/bin/x64/Release/net10.0-windows7.0/ColorVision.ImageEditor.dll", "ColorVision.ImageEditor.dll"),
    ("UI/ColorVision.ImageTools/bin/x64/Release/net10.0-windows7.0/ColorVision.ImageTools.dll", "ColorVision.ImageTools.dll"),
    ("UI/ColorVision.Scheduler/bin/x64/Release/net10.0-windows7.0/ColorVision.Scheduler.dll", "ColorVision.Scheduler.dll"),
    ("UI/ColorVision.SocketProtocol/bin/x64/Release/net10.0-windows7.0/ColorVision.SocketProtocol.dll", "ColorVision.SocketProtocol.dll"),
    ("UI/ColorVision.UI.Desktop/bin/x64/Release/net10.0-windows7.0/ColorVision.UI.Desktop.dll", "ColorVision.UI.Desktop.dll"),
)


DEFAULT_READ_TIMEOUT = max(DEFAULT_READ_TIMEOUT, 1800)
DEFAULT_MSBUILD_CANDIDATES = (
    Path(r"C:\Program Files\Microsoft Visual Studio\18\Insiders\MSBuild\Current\Bin\amd64\MSBuild.exe"),
    Path(r"C:\Program Files\Microsoft Visual Studio\18\Insiders\MSBuild\Current\Bin\MSBuild.exe"),
    Path(r"C:\Program Files\Microsoft Visual Studio\2022\Preview\MSBuild\Current\Bin\amd64\MSBuild.exe"),
    Path(r"C:\Program Files\Microsoft Visual Studio\2022\Preview\MSBuild\Current\Bin\MSBuild.exe"),
)


@dataclass(frozen=True)
class ProjectConfig:
    name: str
    msbuild_path: Path
    solution_path: Path
    advanced_installer_path: Path
    aip_path: Path
    setup_files_dir: Path
    changelog_src: Path


def sha256_file(path: Path) -> str:
    digest = hashlib.sha256()
    with path.open("rb") as file_handle:
        while chunk := file_handle.read(1024 * 1024):
            digest.update(chunk)
    return digest.hexdigest()


def files_match(source: Path, destination: Path) -> bool:
    return (
        source.stat().st_size == destination.stat().st_size
        and sha256_file(source) == sha256_file(destination)
    )


def validate_runtime_copy_integrity(
    solution_root: str | Path,
    runtime_directory: str | Path,
    *,
    project_outputs: tuple[tuple[str, str], ...] = CRITICAL_RUNTIME_PROJECT_OUTPUTS,
    report: Callable[[str], None] = print,
) -> bool:
    solution_path = Path(solution_root)
    runtime_path = Path(runtime_directory)

    for project_relative_path, runtime_name in project_outputs:
        project_output = solution_path / project_relative_path
        runtime_output = runtime_path / runtime_name
        if not project_output.is_file() or not runtime_output.is_file():
            report(f"Runtime integrity input is missing: {project_output} -> {runtime_output}")
            return False
        if not files_match(project_output, runtime_output):
            report(f"Runtime file differs from its project output: {project_output} -> {runtime_output}")
            return False

    report(f"Verified {len(project_outputs)} runtime file copies against their project outputs.")
    return True


def ensure_runtime_copy_integrity(
    solution_root: str | Path,
    runtime_directory: str | Path,
    *,
    project_outputs: tuple[tuple[str, str], ...] = CRITICAL_RUNTIME_PROJECT_OUTPUTS,
    report: Callable[[str], None] = print,
) -> bool:
    solution_path = Path(solution_root)
    runtime_path = Path(runtime_directory)

    for project_relative_path, runtime_name in project_outputs:
        project_output = solution_path / project_relative_path
        runtime_output = runtime_path / runtime_name
        if not project_output.is_file():
            report(f"Runtime integrity project output is missing: {project_output}")
            return False
        if runtime_output.is_file() and files_match(project_output, runtime_output):
            continue

        try:
            runtime_output.parent.mkdir(parents=True, exist_ok=True)
            shutil.copy2(project_output, runtime_output)
        except OSError as exc:
            report(f"Could not repair runtime file copy: {project_output} -> {runtime_output}: {exc}")
            return False

        if not runtime_output.is_file() or not files_match(project_output, runtime_output):
            report(f"Runtime file still differs after repair: {project_output} -> {runtime_output}")
            return False
        report(f"Repaired runtime file copy: {project_output} -> {runtime_output}")

    return validate_runtime_copy_integrity(
        solution_path,
        runtime_path,
        project_outputs=project_outputs,
        report=report,
    )


def validate_installer_runtime_dlls(
    runtime_directory: str | Path,
    aip_path: str | Path,
    *,
    report: Callable[[str], None] = print,
) -> bool:
    runtime_path = Path(runtime_directory)
    if not runtime_path.is_dir():
        report(f"Release runtime directory does not exist: {runtime_path}")
        return False

    try:
        installer_source_paths = read_installer_source_paths(aip_path)
        validate_service_host_runtime(runtime_path)
        validate_operations_watchdog_runtime(runtime_path)
        optional_camera_paths = optional_camera_runtime_output_paths()
    except (ElementTree.ParseError, OSError, ValueError) as exc:
        report(f"Could not validate Advanced Installer runtime: {exc}")
        return False

    installer_sources = {
        source_path.rsplit("/", 1)[-1]
        for source_path in installer_source_paths
    }
    included_optional_runtimes = sorted(installer_sources & optional_camera_paths)
    if included_optional_runtimes:
        report("Advanced Installer includes on-demand camera DLLs: " + ", ".join(included_optional_runtimes))
        return False

    included_retired_paths = sorted(
        path for path in RETIRED_DESKTOP_OUTPUT_PATHS
        if installer_contains_relative_path(installer_source_paths, path)
    )
    if included_retired_paths:
        report("Advanced Installer includes retired desktop files: " + ", ".join(included_retired_paths))
        return False

    excluded_runtime_paths = optional_camera_paths | RETIRED_DESKTOP_OUTPUT_PATHS
    native_runtime_path = runtime_path / "runtimes" / "win-x64" / "native"
    runtime_dlls = [*runtime_path.glob("*.dll"), *native_runtime_path.glob("*.dll")]
    missing_dlls = sorted(
        file_path.name
        for file_path in runtime_dlls
        if (file_path.is_file()
            and file_path.relative_to(runtime_path).as_posix().casefold() not in excluded_runtime_paths
            and file_path.name.casefold() not in installer_sources)
    )
    if missing_dlls:
        report("Advanced Installer does not include runtime DLLs: " + ", ".join(missing_dlls))
        return False

    if (runtime_path / "System.Management.dll").is_file():
        desktop_management_paths = (
            "System.Management.dll",
            "runtimes/win/lib/net10.0/System.Management.dll",
        )
        # ServiceHost has its own copies. Validate the installed desktop paths.
        try:
            installed_paths = {path.casefold() for path in collect_installer_shared_files(aip_path, runtime_path)}
        except (ElementTree.ParseError, OSError) as exc:
            report(f"Could not validate desktop WMI runtime: {exc}")
            return False
        missing_management_paths = [
            path for path in desktop_management_paths if path.casefold() not in installed_paths
        ]
        if missing_management_paths:
            report("Advanced Installer does not include desktop WMI runtime files: " + ", ".join(missing_management_paths))
            return False

    missing_service_host_paths = [
        relative_path
        for relative_path in REQUIRED_SERVICE_HOST_RUNTIME_PATHS
        if not installer_contains_relative_path(installer_source_paths, relative_path)
    ]
    if missing_service_host_paths:
        report("Advanced Installer does not include ServiceHost runtime files: " + ", ".join(missing_service_host_paths))
        return False

    missing_operations_watchdog_paths = [
        relative_path
        for relative_path in REQUIRED_OPERATIONS_WATCHDOG_RUNTIME_PATHS
        if not installer_contains_relative_path(installer_source_paths, relative_path)
    ]
    if missing_operations_watchdog_paths:
        report("Advanced Installer does not include OperationsWatchdog runtime files: " + ", ".join(missing_operations_watchdog_paths))
        return False

    report("Verified root and win-x64 native runtime DLLs plus the complete ServiceHost and OperationsWatchdog runtimes in Advanced Installer.")
    return True


def validate_installer_shortcut_icons(aip_path: Path) -> None:
    for row in ElementTree.parse(aip_path).iterfind(".//ROW[@Shortcut]"):
        if row.get("Target") != "[#ColorVision.exe]" or row.get("Directory_") not in ("SHORTCUTDIR", "DesktopFolder"):
            continue
        if row.get("Icon_") or row.get("IconIndex") not in (None, "", "0"):
            raise ValueError(f"Shortcut {row.get('Shortcut')} in {aip_path} must use its target executable's default icon. Clear its custom icon in Advanced Installer.")


def ensure_installer_help_assets(solution_root: Path, runtime_directory: Path, installed_files: set[str]) -> None:
    desktop_project = solution_root / "UI" / "ColorVision.UI.Desktop"
    help_directory = desktop_project / "Assets" / "Help"
    copies = tuple(
        (path.relative_to(solution_root).as_posix(), path.relative_to(desktop_project).as_posix())
        for path in sorted(help_directory.rglob("*")) if path.is_file()
    )
    if not copies:
        raise ValueError(f"No desktop help assets found in {help_directory}")

    installed_paths = {path.casefold() for path in installed_files}
    missing_paths = [path for _, path in copies if path.casefold() not in installed_paths]
    if missing_paths:
        raise ValueError("Advanced Installer does not include desktop help assets: " + ", ".join(missing_paths))

    # PreserveNewest can keep an older version of a page with a newer timestamp.
    if not ensure_runtime_copy_integrity(solution_root, runtime_directory, project_outputs=copies):
        raise ValueError("Desktop help in the runtime directory is out of sync.")


def validate_cvraw_system_integration(aip_path: Path, runtime_directory: Path) -> None:
    root = ElementTree.parse(aip_path).getroot()
    msi_tables = "./COMPONENT[@cid='caphyon.advinst.msicomp."
    directories = msi_tables + "MsiDirsComponent']/ROW"
    components = msi_tables + "MsiCompsComponent']/ROW"
    files = msi_tables + "MsiFilesComponent']/ROW"
    registry = msi_tables + "MsiRegsComponent']/ROW"
    protected_directory = "ColorVisionSystemCvRaw_Dir"
    system_directory = "ColorVisionSystemComponents_Dir"
    for identifier, parent, name in (
        ("ProgramFiles64Folder", "TARGETDIR", "ProgramFiles64Folder"),
        (system_directory, "ProgramFiles64Folder", "ColorVision System Components"),
        (protected_directory, system_directory, "CvRaw"),
    ):
        directory = root.find(f"{directories}[@Directory='{identifier}']")
        if (
            directory is None or directory.get("Directory_Parent") != parent
            or directory.get("DefaultDir", "").split(":", 1)[0].rsplit("|", 1)[-1] != name
        ):
            raise ValueError(f"Advanced Installer does not map CVRAW to the protected x64 Program Files directory: {identifier}")

    service_host = (runtime_directory / "ServiceHost" / "ColorVisionServiceHost.dll").read_bytes()
    for name, resource in CVRAW_SYSTEM_INTEGRATION_ASSETS:
        component = root.find(f"{components}[@Component='{name}']")
        file = root.find(f"{files}[@File='{name}']")
        if (
            component is None or component.get("Directory_") != protected_directory
            or component.get("Condition", "").replace(" ", "") != "ALLUSERS=1"
            or component.get("Attributes") != "256" or component.get("KeyPath") != name
            or file is None or file.get("Component_") != name or file.get("FileName", "").rsplit("|", 1)[-1] != name
            or file.get("SelfReg") != ("true" if name.endswith(".dll") else "false")
        ):
            raise ValueError(f"Advanced Installer does not deliver {name} as a per-machine CVRAW system component.")

        runtime_asset = (runtime_directory / name).resolve()
        installer_source = aip_path.parent / file.get("SourcePath", "").replace("\\", "/")
        if installer_source.resolve() != runtime_asset:
            raise ValueError(f"Advanced Installer does not source {name} from the current release output.")

        # CLR embedded assets have a NUL-terminated metadata name and a length-prefixed payload.
        payload = runtime_asset.read_bytes()
        if (
            not payload or (resource.encode("ascii") + b"\0") not in service_host
            or (len(payload).to_bytes(4, "little") + payload) not in service_host
        ):
            raise ValueError(f"The release ServiceHost is missing the current embedded CVRAW asset: {name}")

    handler = CVRAW_SYSTEM_INTEGRATION_ASSETS[0][0]
    server = root.find(f"{registry}[@Registry='CvRawPropertyHandlerServer']")
    if server is None or server.get("Component_") != handler or server.get("Value") != f"[#{handler}]":
        raise ValueError("Advanced Installer does not register the protected CVRAW handler DLL.")


def rebuild_project(msbuild_path: Path, solution_path: Path, advanced_installer_path: Path, aip_path: Path, *, backend_url: str | None = None) -> bool:
    try:
        print("Syncing offline algorithm help before MSBuild...", flush=True)
        subprocess.run(["node", "docs/.vitepress/scripts/algorithm-help.mjs", "generate"], cwd=solution_path.parent, check=True)
    except (OSError, subprocess.CalledProcessError) as exc:
        print(f"Offline help sync failed: {exc}")
        print("Use Node.js 22+ and install site dependencies with npm ci. Run npm run docs:help to verify.")
        return False

    try:
        print(f"Running MSBuild: {msbuild_path} {solution_path}")
        subprocess.run(
            [
                str(msbuild_path),
                str(solution_path),
                "/m:1",
                "/nr:false",
                "/p:BuildInParallel=false",
                "/p:Configuration=Release",
                "/p:Platform=x64",
            ],
            check=True,
        )

        runtime_directory = solution_path.parent / "ColorVision" / "bin" / "x64" / "Release" / "net10.0-windows"
        if not ensure_runtime_copy_integrity(solution_path.parent, runtime_directory):
            return False
        try:
            ensure_native_runtime_integrity(solution_path.parent, runtime_directory, repair=True)
        except (OSError, ValueError) as exc:
            print(f"Native runtime integrity check failed: {exc}")
            return False
        if not validate_installer_runtime_dlls(runtime_directory, aip_path):
            return False

        try:
            validate_installer_shortcut_icons(aip_path)
            desktop_tools = ensure_desktop_tools(runtime_directory, backend_url=backend_url)
            installed_files = collect_installer_shared_files(aip_path, runtime_directory)
            missing_tools = desktop_tools.keys() - installed_files
            if missing_tools:
                raise ValueError("Advanced Installer does not include desktop tools: " + ", ".join(sorted(missing_tools)))
            validate_basic_template_runtime(runtime_directory, installed_files)
            ensure_installer_help_assets(solution_path.parent, runtime_directory, installed_files)
            validate_cvraw_system_integration(aip_path, runtime_directory)
        except (OSError, ValueError, ElementTree.ParseError) as exc:
            print(f"Installer delivery check failed: {exc}")
            return False

        print(f"Running Advanced Installer: {advanced_installer_path} /rebuild {aip_path}")
        subprocess.run([str(advanced_installer_path), "/rebuild", str(aip_path)], check=True)
        return True
    except FileNotFoundError as exc:
        print(f"Build tool not found: {exc}")
    except subprocess.CalledProcessError as exc:
        print(f"An error occurred while rebuilding the project: {exc}")
    return False


def get_installer_for_version(directory: str | Path, expected_version: str) -> Path | None:
    directory_path = Path(directory)
    if not directory_path.is_dir():
        return None

    normalized_version = extract_version_from_filename(expected_version)
    if not normalized_version:
        return None

    candidates = [
        path
        for path in directory_path.iterdir()
        if path.is_file()
        and path.suffix.lower() in INSTALLER_EXTENSIONS
        and extract_version_from_filename(path.name) == normalized_version
    ]
    if not candidates:
        return None

    if len(candidates) != 1:
        return None

    return candidates[0]


def extract_version_from_filename(filename: str | Path) -> str | None:
    version_match = VERSION_RE.search(Path(filename).name)
    return version_match.group(1) if version_match else None


def version_tuple(version_string: str) -> tuple[int, ...]:
    return tuple(map(int, version_string.split(".")))


def should_update_version(latest_version: str, current_version: str) -> bool:
    return version_tuple(latest_version) >= version_tuple(current_version)


def upload_file(
    file_path: str | Path,
    settings: RemoteUploadSettings,
    *,
    session: Any | None = None,
    progress_factory: Callable[..., Any] = tqdm,
) -> bool:
    return backend_upload_file(
        file_path,
        settings,
        session=session,
        progress_factory=progress_factory,
    )


def preflight_remote_upload(
    settings: RemoteUploadSettings,
    *,
    session: Any | None = None,
) -> bool:
    return backend_preflight_remote_upload(settings, session=session)


def publish_primary_release(
    latest_version: str,
    latest_file: str | Path,
    changelog_src: str | Path,
    remote_settings: RemoteUploadSettings,
    *,
    runtime_directory: Path,
    aip_path: Path,
    camera_runtimes: tuple[OptionalCameraRuntime, ...] = (),
    incremental_zip: Path | None = None,
    upload_func: Callable[[str | Path, RemoteUploadSettings], bool] = upload_file,
    upload_content_func: Callable[[str | bytes, str, RemoteUploadSettings], bool] = backend_upload_content,
) -> bool:
    latest_file = Path(latest_file)
    changelog_src = Path(changelog_src)

    if not changelog_src.is_file():
        print(f"Release changelog is missing: {changelog_src}")
        return False

    installer_files = {path.casefold() for path in collect_installer_shared_files(aip_path, runtime_directory)}
    delivered_files = [
        Path(path).relative_to(runtime_directory).as_posix()
        for path in get_all_files(runtime_directory)
        if Path(path).relative_to(runtime_directory).as_posix().casefold() in installer_files
    ]
    shared_manifest = build_release_manifest(runtime_directory, latest_version, delivered_files=delivered_files)

    current_version = backend_fetch_latest_version(remote_settings)
    if not should_update_version(latest_version, current_version):
        print(f"The current version ({current_version}) is up to date.")
        return False

    try:
        for runtime in camera_runtimes:
            runtime.validate_payload()
    except (OSError, ValueError) as exc:
        print(f"Optional camera runtime verification failed: {exc}")
        return False

    for runtime in camera_runtimes:
        print(f"Uploading optional camera runtime: {runtime.remote_folder}/{runtime.source_path.name}")
        if not upload_func(runtime.source_path, replace(remote_settings, folder_name=runtime.remote_folder)):
            print("Optional camera runtime upload failed; the primary release will not be published.")
            return False

    print(f"Uploading primary release package: {latest_file.name}")
    if not upload_func(latest_file, remote_settings):
        print("Primary release package upload failed; CHANGELOG.md and LATEST_RELEASE will not be updated.")
        return False

    if incremental_zip is not None:
        print(f"Uploading incremental release package: {incremental_zip.name}")
        if not upload_func(incremental_zip, replace(remote_settings, folder_name="ColorVision/Update")):
            print("Incremental release package upload failed; CHANGELOG.md and LATEST_RELEASE will not be updated.")
            return False

    try:
        base_url = remote_settings.base_url.rstrip("/")
        size = verify_remote_size(base_url, f"/api/app/releases/{latest_version}/download", latest_file)
        print(f"[pre-publish] installer download: {size}")
        if incremental_zip is not None:
            size = verify_remote_size(base_url, f"/api/app/updates/{latest_version}/download", incremental_zip)
            print(f"[pre-publish] update download: {size}")
    except (OSError, ReleaseVerificationError) as exc:
        print(f"Release downloads failed verification; LATEST_RELEASE will not be updated: {exc}")
        return False

    print(f"Uploading release changelog: {changelog_src.name}")
    if not upload_func(changelog_src, remote_settings):
        print("CHANGELOG.md upload failed; LATEST_RELEASE will not be updated.")
        return False

    manifest_settings = replace(remote_settings, folder_name=f"Tool/PluginKit/shared-files/{latest_version}")
    manifest_filename = f"{shared_manifest['framework']}-{shared_manifest['platform']}.json"
    print(f"Uploading versioned host shared manifest: {latest_version}/{manifest_filename}")
    if not upload_content_func(json.dumps(shared_manifest, ensure_ascii=False, indent=2), manifest_filename, manifest_settings):
        print("Shared manifest upload failed; LATEST_RELEASE will not be updated.")
        return False

    print("Uploading release marker: LATEST_RELEASE")
    if not upload_content_func(latest_version, "LATEST_RELEASE", remote_settings):
        print("LATEST_RELEASE upload failed.")
        return False

    print(f"Updated the release version to {latest_version}")
    print(f"Upload {latest_file}")
    return True


def resolve_msbuild_path() -> Path:
    configured_path = os.environ.get("COLORVISION_MSBUILD_PATH")
    if configured_path:
        return Path(configured_path)

    for candidate in DEFAULT_MSBUILD_CANDIDATES:
        if candidate.exists():
            return candidate

    return DEFAULT_MSBUILD_CANDIDATES[0]


def build_projects(base_path: Path) -> dict[str, ProjectConfig]:
    ai_project_dir = installer_project_directory()

    return {
        "ColorVision": ProjectConfig(
            name="ColorVision",
            msbuild_path=resolve_msbuild_path(),
            solution_path=base_path / "build.sln",
            advanced_installer_path=base_path.parent / "AdvancedInstaller v19.7.1" / "App" / "ProgramFiles" / "bin" / "x86" / "AdvancedInstaller.com",
            aip_path=ai_project_dir / "ColorVision.aip",
            setup_files_dir=ai_project_dir / "Setup Files",
            changelog_src=base_path / "CHANGELOG.md",
        )
    }


def list_release_files(
    directory: Path, filename_pattern: re.Pattern[str], published_version: tuple[int, ...]
) -> list[tuple[tuple[int, ...], Path]]:
    files = []
    try:
        for path in directory.iterdir():
            match = filename_pattern.fullmatch(path.name)
            if match is None or not path.is_file():
                continue
            version = tuple(map(int, match.groups()))
            if version <= published_version:
                files.append((version, path))
    except FileNotFoundError:
        return []
    except OSError as exc:
        print(f"[cleanup] Warning: could not list {directory}: {exc}")
        return []
    return files


def cleanup_local_release_artifacts(installer: Path, full_zip: Path, version: str) -> None:
    published_version = version_tuple(version)
    history = full_zip.parent
    baselines = set()
    removable_files = [installer]
    # Incremental releases select the earliest archive of the matching series.
    for archive_version, path in sorted(list_release_files(history, FULL_RELEASE_ZIP_RE, published_version)):
        series = archive_version[:3]
        if series in baselines:
            removable_files.append(path)
        else:
            baselines.add(series)

    updates = history / "update"
    removable_files.extend(path for _, path in list_release_files(updates, INCREMENTAL_RELEASE_PACKAGE_RE, published_version))
    for path in removable_files:
        try:
            path.unlink(missing_ok=True)
            print(f"[cleanup] Removed {path}")
        except OSError as exc:
            print(f"[cleanup] Warning: could not remove {path}: {exc}")


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="Build and publish the ColorVision installer")
    parser.add_argument("--project", default=DEFAULT_PROJECT_NAME, help="Project name to build")
    parser.add_argument("--upload-url", default=None, help="Backend base URL for remote uploads")
    parser.add_argument("--upload-folder", default=os.environ.get("COLORVISION_UPLOAD_FOLDER", DEFAULT_UPLOAD_FOLDER), help="Remote folder path used by the backend upload endpoint")
    parser.add_argument("--upload-user", default=None, help="Backend upload username (prefer env var or shared default)")
    parser.add_argument("--upload-password", default=None, help="Backend upload password (prefer env var or shared default)")
    parser.add_argument("--upload-use-system-proxy", action="store_true", help="Use the system proxy for backend upload checks and uploads")
    parser.add_argument("--connect-timeout", type=int, default=DEFAULT_CONNECT_TIMEOUT, help="HTTP connect timeout in seconds")
    parser.add_argument("--read-timeout", type=int, default=DEFAULT_READ_TIMEOUT, help="HTTP read timeout in seconds")
    parser.add_argument("--upload-retries", type=int, default=DEFAULT_UPLOAD_RETRIES, help="Number of remote upload attempts")
    parser.add_argument("--keep-local-artifacts", action="store_true", help="Preserve local release artifacts after verification")
    return parser.parse_args()


def main() -> int:
    args = parse_args()
    script_path = Path(__file__).resolve().parent
    base_path = script_path.parent
    projects = build_projects(base_path)

    if args.project not in projects:
        print(f"Unknown project: {args.project}")
        print(f"Available projects: {', '.join(sorted(projects))}")
        return 2

    project = projects[args.project]
    setup_files_dir = project.setup_files_dir
    if getattr(args, "upload_use_system_proxy", False):
        os.environ["COLORVISION_UPLOAD_USE_SYSTEM_PROXY"] = "1"

    upload_url = resolve_upload_base_url(args.upload_url)
    upload_username, upload_password = resolve_upload_credentials(
        args.upload_user,
        args.upload_password,
    )
    remote_settings = RemoteUploadSettings(
        base_url=upload_url,
        folder_name=args.upload_folder,
        username=upload_username,
        password=upload_password,
        enabled=True,
        connect_timeout=max(args.connect_timeout, 1),
        read_timeout=max(args.read_timeout, 1),
        max_retries=max(args.upload_retries, 1),
    )

    if not remote_settings.username or not remote_settings.password:
        print(
            "Remote upload requires Basic Auth credentials. "
            "Set COLORVISION_UPLOAD_USERNAME and COLORVISION_UPLOAD_PASSWORD."
        )
        return 2

    if not preflight_remote_upload(remote_settings):
        print("Remote upload preflight failed; aborting before build/upload.")
        return 2

    if not rebuild_project(
        project.msbuild_path,
        project.solution_path,
        project.advanced_installer_path,
        project.aip_path,
        backend_url=upload_url,
    ):
        return 1

    runtime_executable = (
        project.solution_path.parent
        / "ColorVision"
        / "bin"
        / "x64"
        / "Release"
        / "net10.0-windows"
        / "ColorVision.exe"
    )
    built_version = get_file_version(runtime_executable)
    if not built_version:
        print(f"Could not read FileVersion from the built executable: {runtime_executable}")
        return 1

    latest_version = extract_version_from_filename(built_version)
    if not latest_version:
        print(f"Built executable has an invalid FileVersion: {built_version!r}")
        return 1

    latest_file = get_installer_for_version(setup_files_dir, latest_version)
    print(setup_files_dir)
    print(f"Built FileVersion: {latest_version}")
    print(f"installer_file: {latest_file}")

    if not latest_file or not latest_file.exists():
        print(f"No installer file matches the built FileVersion {latest_version}.")
        return 1

    try:
        expected_version = read_version(base_path)
        if latest_version != expected_version:
            raise ReleaseVerificationError(f"Packaged version {latest_version} does not match VersionPrefix {expected_version}")
        print(f"[pre-publish] installer signature: {verify_signature(latest_file)}")
        camera_runtimes = load_optional_camera_runtimes()
        full_zip, incremental_zip = build_update_packages(latest_version, backend_url=upload_url)
    except (OSError, ValueError, ElementTree.ParseError, ReleaseVerificationError, subprocess.SubprocessError, zipfile.BadZipFile) as exc:
        print(f"Release preparation failed: {exc}")
        return 1

    if not publish_primary_release(
        latest_version,
        latest_file,
        project.changelog_src,
        remote_settings,
        runtime_directory=runtime_executable.parent,
        aip_path=project.aip_path,
        camera_runtimes=camera_runtimes,
        incremental_zip=incremental_zip,
    ):
        return 1
    result = verify_release(latest_version, full_zip, incremental_zip, base_url=remote_settings.base_url)
    if result == 0 and not args.keep_local_artifacts:
        cleanup_local_release_artifacts(latest_file, full_zip, latest_version)
    return result


if __name__ == "__main__":
    raise SystemExit(main())
