"""Build and verify a NAS Web runtime ZIP from an isolated source snapshot."""

from __future__ import annotations

import argparse
from collections.abc import Mapping
import hashlib
import json
from datetime import datetime, timezone
from email.message import Message
from email.parser import BytesParser
from os import stat_result
from pathlib import Path, PurePosixPath
import re
import shutil
import stat
import subprocess
import sys
import tempfile
from time import perf_counter
from urllib.request import urlopen
from zipfile import ZIP_DEFLATED, ZipFile, ZipInfo


BACKEND_REQUIREMENTS = 'Backend/requirements.txt'
BACKEND_LOCK = 'Backend/requirements-package.txt'
FRONTEND_PREFIX = 'Web/Frontend/'
BACKEND_PREFIX = 'Web/Backend/'
FRONTEND_ROOT_FILES = {
    'package.json', 'package-lock.json', 'index.html', 'eslint.config.js', 'vite.config.ts',
    'tsconfig.json', 'tsconfig.app.json', 'tsconfig.node.json',
}
FRONTEND_SOURCE_DIRS = {'src', 'public', 'tests', 'scripts'}
BACKEND_SOURCE_DIRS = {'db', 'ports', 'routes', 'services'}
BACKEND_SOURCE_REQUIREMENTS = {'requirements.txt', 'requirements-package.txt', 'requirements.lock.txt'}
GEOIP_SOURCE_FILES = {'geoip/LICENSE.md', 'geoip/source.json'}
GEOIP_DATABASE_NAMES = ('ip2region_v4.xdb', 'ip2region_v6.xdb')
IP2REGION_SOURCE_URL = 'https://raw.githubusercontent.com/lionsoul2014/ip2region'
OBJECT_ID = re.compile(r'(?:[0-9a-f]{40}|[0-9a-f]{64})\Z')
WINDOWS_RESERVED = re.compile(r'(?i)(?:con|prn|aux|nul|com[1-9]|lpt[1-9])(?:\..*)?\Z')
PINNED_REQUIREMENT = re.compile(r'[A-Za-z0-9][A-Za-z0-9._-]*==[A-Za-z0-9][A-Za-z0-9.!+_-]*\Z')
BACKEND_PYTHON_VERSION = '3.10'

# Pip's wheel target flags do not change the environment used for PEP 508
# dependency markers. Validate the lock against the Windows runtime explicitly.
BACKEND_MARKER_ENVIRONMENT = {
    'implementation_name': 'cpython', 'implementation_version': f'{BACKEND_PYTHON_VERSION}.0',
    'os_name': 'nt', 'platform_machine': 'AMD64', 'platform_release': '', 'platform_system': 'Windows',
    'platform_version': '', 'platform_python_implementation': 'CPython',
    'python_version': BACKEND_PYTHON_VERSION, 'python_full_version': f'{BACKEND_PYTHON_VERSION}.0', 'sys_platform': 'win32',
}


def arguments() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--git')
    parser.add_argument('--npm', required=True)
    parser.add_argument('--source-path', type=Path, required=True)
    parser.add_argument('--revision')
    parser.add_argument('--source-commit')
    parser.add_argument('--output-directory', type=Path, required=True)
    parser.add_argument('--python-requirements-lock', type=Path)
    parser.add_argument('--keep-staging', action='store_true')
    return parser.parse_args()


def git_output(options: argparse.Namespace, *command: str) -> bytes:
    return subprocess.run(
        [options.git, '-C', str(options.source_path), *command], check=True, stdout=subprocess.PIPE,
    ).stdout


def resolve_source(options: argparse.Namespace) -> tuple[str, str, int]:
    root = Path(git_output(options, 'rev-parse', '--show-toplevel').decode('utf-8').strip()).resolve()
    if root != options.source_path:
        raise ValueError('--source-path must be the Git worktree root.')

    revision = git_output(options, 'rev-parse', '--verify', '--end-of-options', f'{options.revision}^{{object}}').decode('ascii').strip()
    source_tree = git_output(options, 'rev-parse', '--verify', '--end-of-options', f'{revision}^{{tree}}').decode('ascii').strip()
    if not OBJECT_ID.fullmatch(source_tree):
        raise ValueError('Unable to identify the Git source tree.')

    if source_tree == revision and not options.source_commit:
        raise ValueError('A Git tree input requires -SourceCommit to identify its base commit.')
    commit = git_output(options, 'rev-parse', '--verify', '--end-of-options', f'{options.source_commit or revision}^{{commit}}').decode('ascii').strip()
    if not OBJECT_ID.fullmatch(commit) or (source_tree != revision and options.source_commit and commit != revision):
        raise ValueError('The source commit does not match the selected revision.')
    stamp = int(git_output(options, 'show', '-s', '--format=%ct', commit).decode('ascii').strip())
    return commit, source_tree, stamp


def safe_archive_path(path: str) -> None:
    parts = path.split('/')
    if any(not piece or piece in ('.', '..') or piece.endswith((' ', '.'))
           or WINDOWS_RESERVED.fullmatch(piece) or re.search(r'[<>:"\\|?*\x00-\x1f]', piece) for piece in parts):
        raise ValueError(f'Invalid Windows archive path: {path!r}')


def should_export(path: str, *, directory: bool = False) -> bool:
    if path.startswith(BACKEND_PREFIX):
        parts = path[len(BACKEND_PREFIX):].split('/')
        if any(part.startswith(('.', 'test_', 'tests')) or part == '__pycache__' for part in parts):
            return False
        if directory:
            return parts[0] in BACKEND_SOURCE_DIRS or parts == ['geoip']
        if path[len(BACKEND_PREFIX):] in GEOIP_SOURCE_FILES:
            return True
        if len(parts) == 1 and parts[0] in BACKEND_SOURCE_REQUIREMENTS:
            return True
        return (len(parts) == 1 or parts[0] in BACKEND_SOURCE_DIRS) and parts[-1].endswith('.py')

    if path.startswith(FRONTEND_PREFIX):
        parts = path[len(FRONTEND_PREFIX):].split('/')
        if parts[0] in FRONTEND_SOURCE_DIRS:
            return not any(part.startswith('.') or part == 'node_modules' for part in parts)
        return not directory and len(parts) == 1 and parts[0] in FRONTEND_ROOT_FILES
    return False


def require_source_files(sources: Mapping[str, object]) -> None:
    required = {f'{FRONTEND_PREFIX}{filename}' for filename in ('package.json', 'package-lock.json', 'index.html')}
    required.update(f'{BACKEND_PREFIX}{filename}' for filename in ('app.py', 'app_setup.py', 'config_loader.py', 'requirements.txt'))
    if missing := required - sources.keys():
        raise ValueError(f'Missing required Web sources: {", ".join(sorted(missing))}')


def is_link(metadata: stat_result) -> bool:
    return stat.S_ISLNK(metadata.st_mode) or bool(getattr(metadata, 'st_file_attributes', 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT)


def directory_sources(root: Path) -> dict[str, Path]:
    web = root / 'Web'
    if is_link(web.lstat()) or not web.is_dir():
        raise ValueError('Web must be a regular source directory.')

    sources: dict[str, Path] = {}
    seen: set[str] = set()
    pending = [root / BACKEND_PREFIX, root / FRONTEND_PREFIX]
    while pending:
        parent = pending.pop()
        if is_link(parent.lstat()) or not parent.is_dir():
            raise ValueError(f'Selected source directory is not a regular directory: {parent.name!r}')
        for entry in parent.iterdir():
            name = entry.relative_to(root).as_posix()
            allowed_file = should_export(name)
            allowed_directory = should_export(name, directory=True)
            if not allowed_file and not allowed_directory:
                continue
            safe_archive_path(name)
            metadata = entry.lstat()
            if is_link(metadata) or name.casefold() in seen:
                raise ValueError(f'Selected source is a link or conflicting path: {name!r}')
            seen.add(name.casefold())
            if allowed_directory and stat.S_ISDIR(metadata.st_mode):
                pending.append(entry)
            elif allowed_file and stat.S_ISREG(metadata.st_mode):
                sources[name] = entry
            else:
                raise ValueError(f'Selected source has an unexpected type: {name!r}')
    require_source_files(sources)
    return dict(sorted(sources.items()))


def export_directory_sources(root: Path, stage: Path) -> str:
    hashes = {}
    for name, source in directory_sources(root).items():
        data = source.read_bytes()
        output = stage / name
        output.parent.mkdir(parents=True, exist_ok=True)
        output.write_bytes(data)
        hashes[name] = hashlib.sha256(data).hexdigest()
    return hashlib.sha256(json_bytes(hashes)).hexdigest()


def tracked_sources(options: argparse.Namespace, source_tree: str) -> dict[str, str]:
    tree_list = git_output(options, 'ls-tree', '-r', '-z', source_tree, '--', 'Web/Backend', 'Web/Frontend')
    sources: dict[str, str] = {}
    seen: set[str] = set()
    for entry in tree_list.split(b'\0'):
        if not entry:
            continue
        metadata, raw_path = entry.split(b'\t', 1)
        path = raw_path.decode('utf-8')
        if not should_export(path):
            continue
        safe_archive_path(path)
        mode, kind, blob = metadata.decode('ascii').split()
        if path.casefold() in seen or mode not in {'100644', '100755'} or kind != 'blob':
            raise ValueError(f'Selected source is not a unique regular file: {path!r}')
        seen.add(path.casefold())
        sources[path] = blob
    require_source_files(sources)
    return dict(sorted(sources.items()))


def export_sources(options: argparse.Namespace, source_tree: str, stage: Path) -> None:
    sources = tracked_sources(options, source_tree)
    pending = list(sources)
    archive_path = stage / 'sources.zip'
    while pending:
        # Keep individual git.exe invocations below Windows' command-line limit.
        batch: list[str] = []
        command_size = 0
        while pending and command_size < 16_000:
            path = pending.pop(0)
            batch.append(path)
            command_size += len(path) + 4
        git_output(options, '-c', 'core.autocrlf=false', '-c', 'core.eol=lf', 'archive', '--format=zip',
                   f'--output={archive_path}', source_tree, '--', *batch)
        with ZipFile(archive_path) as archive:
            entries = [entry for entry in archive.infolist() if not entry.is_dir()]
            if len(entries) != len(batch) or {entry.filename for entry in entries} != set(batch):
                raise ValueError('Git archive exported an unexpected source set.')
            for entry in entries:
                data = archive.read(entry)
                blob = sources[entry.filename]
                digest = hashlib.new('sha1' if len(blob) == 40 else 'sha256')
                digest.update(f'blob {len(data)}\0'.encode('ascii'))
                digest.update(data)
                if digest.hexdigest() != blob:
                    raise ValueError(f'Git archive contents differ from the selected tree: {entry.filename!r}')
                output = stage / PurePosixPath(entry.filename)
                output.parent.mkdir(parents=True, exist_ok=True)
                output.write_bytes(data)
        archive_path.unlink()


def use_backend_lock(options: argparse.Namespace, backend: Path) -> bool:
    candidates = [backend / 'requirements-package.txt', backend / 'requirements.lock.txt']
    tracked_locks = [path for path in candidates if path.is_file()]
    lock = options.python_requirements_lock
    if lock is None:
        if len(tracked_locks) > 1:
            raise ValueError('The source tree contains two backend requirements locks.')
        lock = next(iter(tracked_locks), None)
    if lock is None:
        return False

    text = lock.read_text(encoding='utf-8-sig')
    lines = [line.split('#', 1)[0].strip() for line in text.splitlines()]
    pins = [line for line in lines if line]
    if not pins or any(not PINNED_REQUIREMENT.fullmatch(line) for line in pins):
        raise ValueError('The backend lock must contain exact name==version pins and optional comments.')
    normalized = {normalize_package_name(line.split('==', 1)[0]) for line in pins}
    if len(normalized) != len(pins):
        raise ValueError('The backend lock contains duplicate package pins.')
    (backend / 'requirements-package.txt').write_bytes(('\n'.join(pins) + '\n').encode('utf-8'))
    (backend / 'requirements.lock.txt').unlink(missing_ok=True)
    return True


def normalize_package_name(name: str) -> str:
    return re.sub(r'[-_.]+', '-', name).casefold()


def verify_locked_dependencies(wheels: Mapping[str, Message]) -> None:
    from pip._vendor.packaging.requirements import Requirement

    pending = [(name, '') for name in wheels]
    checked: set[tuple[str, str]] = set()
    while pending:
        name, extra = pending.pop()
        if (name, extra) in checked:
            continue
        checked.add((name, extra))
        for value in wheels[name].get_all('Requires-Dist', []):
            requirement = Requirement(value)
            if requirement.marker and not requirement.marker.evaluate({**BACKEND_MARKER_ENVIRONMENT, 'extra': extra}):
                continue
            if requirement.url:
                raise ValueError(f'Backend wheel {name!r} has a direct dependency reference: {requirement.name!r}')
            dependency = normalize_package_name(requirement.name)
            if dependency not in wheels:
                raise ValueError(f'Backend wheel {name!r} requires {requirement}; no matching package is locked.')
            version = wheels[dependency]['Version']
            if not requirement.specifier.contains(version, prereleases=True):
                raise ValueError(f'Backend wheel {name!r} requires {requirement}; the lock pins {dependency}=={version}.')
            pending.extend((dependency, requested_extra) for requested_extra in requirement.extras)


def verify_wheelhouse(directory: Path, lock: Path) -> tuple[int, int]:
    expected = {}
    for line in lock.read_text(encoding='utf-8').splitlines():
        name, version = line.split('==', 1)
        expected[normalize_package_name(name)] = version

    found: dict[str, Message] = {}
    size = 0
    for wheel in sorted(directory.iterdir()):
        if wheel.suffix != '.whl' or not wheel.is_file() or wheel.is_symlink():
            raise ValueError(f'Unexpected entry in the backend wheelhouse: {wheel.name!r}')
        with ZipFile(wheel) as archive:
            metadata_paths = [entry for entry in archive.namelist() if entry.count('/') == 1 and entry.endswith('.dist-info/METADATA')]
            if len(metadata_paths) != 1:
                raise ValueError(f'Wheel must contain one distribution metadata file: {wheel.name!r}')
            metadata = BytesParser().parsebytes(archive.read(metadata_paths[0]), headersonly=True)
        name = normalize_package_name(metadata.get('Name', '').strip())
        version = metadata.get('Version', '').strip()
        if name in found or name not in expected or expected[name] != version:
            raise ValueError(f'Wheel does not match a unique backend lock pin: {wheel.name!r}')
        found[name] = metadata
        size += wheel.stat().st_size
    if missing := expected.keys() - found.keys():
        raise ValueError(f'Backend wheelhouse is missing locked packages: {", ".join(sorted(missing))}')
    verify_locked_dependencies(found)
    return len(found), size


def download_backend_wheels(backend: Path) -> tuple[int, int]:
    lock = backend / 'requirements-package.txt'
    wheels = backend / 'wheels'
    wheels.mkdir()
    subprocess.run([
        sys.executable, '-m', 'pip', 'download', '--quiet', '--no-input', '--disable-pip-version-check',
        '--no-deps', '--only-binary=:all:', '--platform', 'win_amd64', '--implementation', 'cp',
        '--python-version', BACKEND_PYTHON_VERSION, '--abi', 'cp310',
        '--dest', str(wheels), '-r', str(lock),
    ], cwd=backend, check=True, stdout=sys.stderr)
    return verify_wheelhouse(wheels, lock)


def run_frontend(options: argparse.Namespace, frontend: Path) -> dict[str, float]:
    phases: dict[str, float] = {}
    for name, command in (
        ('frontendInstallSeconds', ['ci', '--no-audit', '--no-fund']),
        ('frontendTestSeconds', ['run', 'test']),
        ('frontendBuildSeconds', ['run', 'build']),
    ):
        started = perf_counter()
        subprocess.run([options.npm, *command], cwd=frontend, check=True, stdout=sys.stderr)
        phases[name] = round(perf_counter() - started, 3)
    return phases


def package_files(backend: Path, dist: Path) -> dict[str, Path]:
    files: dict[str, Path] = {}
    folded: set[str] = set()
    for prefix, root in (('Backend', backend), ('Frontend/dist', dist)):
        for entry in root.rglob('*'):
            metadata = entry.lstat()
            if is_link(metadata):
                raise ValueError(f'The package cannot contain links: {entry.name!r}')
            if not entry.is_file():
                continue
            relative = entry.relative_to(root).as_posix()
            name = f'{prefix}/{relative}'
            safe_archive_path(name)
            if name.casefold() in folded:
                raise ValueError(f'Archive contains conflicting file names: {name!r}')
            if prefix == 'Frontend/dist' and any(part.startswith('.') for part in relative.split('/')) \
                    and relative not in {'.vite/manifest.json', '.vite/manifest.json.br', '.vite/manifest.json.gz'}:
                raise ValueError(f'Unexpected hidden frontend output: {relative!r}')
            folded.add(name.casefold())
            files[name] = entry
    if not {'Frontend/dist/index.html', 'Frontend/dist/.vite/manifest.json', BACKEND_REQUIREMENTS}.issubset(files):
        raise ValueError('Package is missing requirements, frontend index or Vite manifest.')
    return dict(sorted(files.items()))


def sha256_stream(stream) -> str:
    digest = hashlib.sha256()
    for block in iter(lambda: stream.read(1 << 20), b''):
        digest.update(block)
    return digest.hexdigest()


def sha256_file(path: Path) -> str:
    with path.open('rb') as stream:
        return sha256_stream(stream)


def stage_geoip_databases(backend: Path, source_root: Path) -> None:
    geoip = backend / 'geoip'
    manifest = geoip / 'source.json'
    if not manifest.exists():
        return
    if not (geoip / 'LICENSE.md').is_file():
        raise ValueError('The IP geolocation snapshot is missing its upstream license.')

    metadata = json.loads(manifest.read_text(encoding='utf-8'))
    commit = metadata.get('sourceCommit') if isinstance(metadata, dict) else None
    files = metadata.get('files') if isinstance(metadata, dict) else None
    if not isinstance(commit, str) or not re.fullmatch(r'[0-9a-f]{40}', commit) or not isinstance(files, dict) \
            or set(files) != set(GEOIP_DATABASE_NAMES):
        raise ValueError('Invalid IP geolocation snapshot source metadata.')

    for name in GEOIP_DATABASE_NAMES:
        entry = files[name]
        size = entry.get('bytes') if isinstance(entry, dict) else None
        sha256 = entry.get('sha256') if isinstance(entry, dict) else None
        if type(size) is not int or size <= 0 or not isinstance(sha256, str) or not re.fullmatch(r'[0-9a-f]{64}', sha256):
            raise ValueError(f'Invalid IP geolocation snapshot checksum for {name}.')

        destination = geoip / name
        cached = source_root / 'Web' / 'Backend' / 'geoip' / name
        if cached.is_file() and cached.resolve() == cached and not is_link(cached.lstat()) and cached.stat().st_size == size:
            shutil.copyfile(cached, destination)
            if sha256_file(destination) == sha256:
                continue

        url = f'{IP2REGION_SOURCE_URL}/{commit}/data/{name}'
        with urlopen(url, timeout=30) as response, destination.open('wb') as output:
            remaining = size
            while block := response.read(min(remaining + 1, 1 << 20)):
                if len(block) > remaining:
                    raise ValueError(f'Unexpected IP geolocation snapshot size for {name}.')
                output.write(block)
                remaining -= len(block)
        if remaining or sha256_file(destination) != sha256:
            raise ValueError(f'IP geolocation snapshot verification failed for {name}.')

        # Keep the verified copy for the local runtime when it uses the same snapshot.
        # Packaging a different Git revision or a read-only source must still work.
        try:
            local_manifest = cached.parent / manifest.name
            if not cached.exists() and cached.resolve() == cached and local_manifest.resolve() == local_manifest \
                    and json.loads(local_manifest.read_text(encoding='utf-8')) == metadata:
                publish_file(destination, cached)
        except (OSError, ValueError):
            pass


def json_bytes(value: object) -> bytes:
    return (json.dumps(value, sort_keys=True, ensure_ascii=False, indent=2) + '\n').encode('utf-8')


def write_zip(path: Path, manifest: bytes, files: dict[str, Path]) -> None:
    with ZipFile(path, mode='w', compression=ZIP_DEFLATED, compresslevel=6) as archive:
        for name, data in [('manifest.json', manifest), *((name, item.read_bytes()) for name, item in files.items())]:
            entry = ZipInfo(name, date_time=(1980, 1, 1, 0, 0, 0))
            entry.create_system = 3
            entry.external_attr = 0o100644 << 16
            archive.writestr(entry, data, compress_type=ZIP_DEFLATED, compresslevel=6)


def verify_zip(path: Path, manifest: bytes, hashes: dict[str, str]) -> None:
    with ZipFile(path) as archive:
        if archive.namelist() != ['manifest.json', *hashes] or archive.read('manifest.json') != manifest:
            raise ValueError('ZIP contents do not match the manifest.')
        for name, expected in hashes.items():
            with archive.open(name) as stream:
                if sha256_stream(stream) != expected:
                    raise ValueError(f'ZIP checksum verification failed: {name!r}')


def publish_file(source: Path, destination: Path) -> None:
    if destination.exists():
        if sha256_file(source) != sha256_file(destination):
            raise ValueError(f'An output with the same release ID already exists and differs: {destination.name}')
        return

    # Copy into a unique sibling first so the named artifact never appears partially written.
    with tempfile.NamedTemporaryFile(dir=destination.parent, prefix=f'.{destination.name}.', delete=False) as staged:
        temporary = Path(staged.name)
    try:
        shutil.copyfile(source, temporary)
        temporary.replace(destination)
    finally:
        temporary.unlink(missing_ok=True)


def build(options: argparse.Namespace) -> dict[str, object]:
    options.source_path = options.source_path.resolve(strict=True)
    if options.revision and not options.git:
        raise ValueError('A Git revision requires --git.')
    if options.source_commit and not options.revision:
        raise ValueError('--source-commit requires --revision.')
    temporary_root = Path(tempfile.gettempdir()).resolve(strict=True)
    stage = Path(tempfile.mkdtemp(prefix='ColorVision-WebPackage-', dir=temporary_root)).resolve(strict=True)
    try:
        if options.revision:
            commit, source_tree, stamp = resolve_source(options)
            export_sources(options, source_tree, stage)
            timestamp = datetime.fromtimestamp(stamp, timezone.utc).strftime('%Y%m%dT%H%M%SZ')
            release_prefix = f'{timestamp}-{commit[:12]}'
            source_metadata = {'commit': commit, 'sourceTree': source_tree}
            identity_source = {'sourceTree': source_tree}
            schema_version = 1
        else:
            source_sha256 = export_directory_sources(options.source_path, stage)
            release_prefix = f'snapshot-{source_sha256[:16]}'
            source_metadata = {'sourceKind': 'directory', 'sourceSha256': source_sha256}
            identity_source = source_metadata
            schema_version = 2
        backend, frontend = stage / 'Web' / 'Backend', stage / 'Web' / 'Frontend'
        if 'COLORVISION_WEB_DATA_DIR' not in (backend / 'config_loader.py').read_text(encoding='utf-8-sig'):
            raise ValueError('Web sources do not support the packaged backend runtime (COLORVISION_WEB_DATA_DIR).')
        stage_geoip_databases(backend, options.source_path)
        locked_requirements = use_backend_lock(options, backend)
        requirements_path = BACKEND_LOCK if locked_requirements else BACKEND_REQUIREMENTS
        wheel_count = wheel_bytes = 0
        wheel_started = perf_counter()
        if locked_requirements:
            wheel_count, wheel_bytes = download_backend_wheels(backend)
        wheel_seconds = round(perf_counter() - wheel_started, 3)
        phase_seconds = run_frontend(options, frontend)
        phase_seconds['backendWheelDownloadSeconds'] = wheel_seconds
        files = package_files(backend, frontend / 'dist')
        hashes = {name: sha256_file(path) for name, path in files.items()}
        identity = hashlib.sha256(json_bytes({**identity_source, 'files': hashes})).hexdigest()
        release_id = f'{release_prefix}-{identity[:16]}'
        manifest = json_bytes({
            'schemaVersion': schema_version,
            'releaseId': release_id,
            **source_metadata,
            'backendRequirementsSha256': hashes[requirements_path],
            'files': [{'path': name, 'sha256': sha256} for name, sha256 in hashes.items()],
        })
        zip_path = stage / 'release.zip'
        manifest_path = stage / 'manifest.json'
        manifest_path.write_bytes(manifest)
        write_zip(zip_path, manifest, files)
        verify_zip(zip_path, manifest, hashes)
        output = options.output_directory.resolve()
        output.mkdir(parents=True, exist_ok=True)
        target_zip = output / f'ColorVision-Web-{release_id}.zip'
        target_manifest = output / f'ColorVision-Web-{release_id}.manifest.json'
        publish_file(zip_path, target_zip)
        publish_file(manifest_path, target_manifest)
        result = {
            'releaseId': release_id, 'schemaVersion': schema_version, **source_metadata,
            'zipPath': str(target_zip), 'manifestPath': str(target_manifest), 'sha256': sha256_file(target_zip),
            'fileCount': len(files), 'bytes': target_zip.stat().st_size, 'phaseSeconds': phase_seconds,
            'backendRequirementsPath': requirements_path, 'wheelCount': wheel_count, 'wheelBytes': wheel_bytes,
        }
        if options.keep_staging:
            result['stagingPath'] = str(stage)
        return result
    finally:
        if not options.keep_staging and stage.parent == temporary_root and stage.name.startswith('ColorVision-WebPackage-'):
            shutil.rmtree(stage)


def main() -> int:
    try:
        print(json.dumps(build(arguments()), ensure_ascii=True))
        return 0
    except (OSError, ValueError, subprocess.CalledProcessError) as error:
        print(f'WEB_PACKAGE_ERROR: {error}', file=sys.stderr)
        return 1


if __name__ == '__main__':
    raise SystemExit(main())
