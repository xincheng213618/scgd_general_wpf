[CmdletBinding(DefaultParameterSetName = 'Apply')]
param(
    [Parameter(Mandatory)][string]$Root,
    [Parameter(Mandatory, ParameterSetName = 'Apply')][string]$ZipPath,
    [Parameter(Mandatory, ParameterSetName = 'Apply')][ValidatePattern('^[0-9A-Fa-f]{64}\z')][string]$Sha256,
    [Parameter(Mandatory, ParameterSetName = 'Rollback')][switch]$Rollback,
    [Parameter(ParameterSetName = 'Apply')][switch]$StageOnly,
    [Parameter(ParameterSetName = 'Apply')][switch]$LegacyTakeover,
    [Parameter(Mandatory)][string]$TaskName,
    [Parameter(Mandatory)][string]$TaskPath,
    [Parameter(Mandatory)][ValidateRange(1, 65535)][int]$Port,
    [Parameter(Mandatory)][string]$PythonExe,
    [string]$DataDir,
    [string]$DocsDir,
    [string]$HistoryPath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$utf8 = New-Object Text.UTF8Encoding($false, $true)

function Assert-PlainItem {
    param([string]$Path, [switch]$Directory)
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer -ne $Directory.IsPresent -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unexpected file type or reparse point: $Path"
    }
    return $item
}

function Assert-SafePart {
    param([string]$Name)
    if (-not $Name -or $Name -match '[\x00-\x1f<>:"/\\|?*]|[ .]$|^(?:CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[1-9\u00b9\u00b2\u00b3]|LPT[1-9\u00b9\u00b2\u00b3])(?:\.|$)') {
        throw "Unsafe package path component: $Name"
    }
}

function Assert-ReleaseId {
    param($Value)
    if ($Value -isnot [string] -or $Value -cnotmatch '^[A-Za-z0-9][A-Za-z0-9._-]{0,127}\z') {
        throw 'Invalid releaseId.'
    }
    Assert-SafePart $Value
}

function Assert-PackagePath {
    param([string]$Path, [switch]$Directory)
    $parts = $Path.Split('/')
    foreach ($part in $parts) { Assert-SafePart $part }
    if (($Directory -and $Path -cin @('Backend', 'Frontend', 'Frontend/dist')) -or
        (-not $Directory -and $Path -ceq 'manifest.json')) { return }
    if ($Path.StartsWith('Backend/', [StringComparison]::Ordinal) -and
        $Path -notmatch '^Backend/(?:config\.json(?:/|$)|marketplace\.db(?:[-./]|$)|storage(?:/|$))') { return }
    if ($Path.StartsWith('Frontend/dist/', [StringComparison]::Ordinal)) { return }
    throw "Unexpected package path: $Path"
}

function Read-PackageManifest {
    param([IO.Stream]$Stream)
    $reader = New-Object IO.StreamReader($Stream, $utf8)
    try { $document = $reader.ReadToEnd() | ConvertFrom-Json } finally { $reader.Dispose() }
    Assert-ReleaseId $document.releaseId
    $commit = $null
    if ($document.schemaVersion -eq 1) {
        if ($document.commit -isnot [string] -or $document.commit -notmatch '^(?:[0-9A-Fa-f]{40}|[0-9A-Fa-f]{64})\z') {
            throw 'Invalid package commit.'
        }
        $commit = $document.commit.ToLowerInvariant()
    } elseif ($document.schemaVersion -eq 2) {
        if ($document.sourceKind -cne 'directory' -or $document.sourceSha256 -isnot [string] -or
            $document.sourceSha256 -cnotmatch '^[0-9a-f]{64}\z' -or
            $document.releaseId -cnotmatch ('^snapshot-' + $document.sourceSha256.Substring(0, 16) + '-[0-9a-f]{16}\z')) {
            throw 'Invalid source snapshot metadata.'
        }
    } else {
        throw 'Unsupported package manifest schema.'
    }
    if ($document.backendRequirementsSha256 -isnot [string] -or $document.backendRequirementsSha256 -notmatch '^[0-9A-Fa-f]{64}\z' -or
        $document.files -isnot [array]) {
        throw 'Invalid package manifest metadata.'
    }
    $files = [Collections.Generic.Dictionary[string,string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($file in $document.files) {
        if ($file.path -isnot [string] -or $file.path -ieq 'manifest.json' -or
            $file.sha256 -isnot [string] -or $file.sha256 -notmatch '^[0-9A-Fa-f]{64}\z') {
            throw 'Invalid package manifest file record.'
        }
        Assert-PackagePath $file.path
        if ($files.ContainsKey($file.path)) { throw "Duplicate manifest path: $($file.path)" }
        $files.Add($file.path, $file.sha256.ToLowerInvariant())
    }
    foreach ($required in @('Backend/app.py', 'Backend/requirements.txt', 'Frontend/dist/index.html')) {
        if ($required -cnotin $files.Keys) { throw "Required package file missing: $required" }
    }
    $requirements = if ('Backend/requirements-package.txt' -cin $files.Keys) { 'Backend/requirements-package.txt' } else { 'Backend/requirements.txt' }
    if ($files[$requirements] -ne $document.backendRequirementsSha256) { throw 'Requirements digest does not match the manifest file record.' }
    return [pscustomobject]@{
        Id = $document.releaseId
        Commit = $commit
        RequirementsHash = $document.backendRequirementsSha256.ToLowerInvariant()
        RequirementsFile = $requirements
        Files = $files
    }
}

function Read-Release {
    param([string]$Directory)
    $null = Assert-PlainItem $Directory -Directory
    $manifestFile = Join-Path $Directory 'manifest.json'
    $null = Assert-PlainItem $manifestFile
    $manifest = Read-PackageManifest ([IO.File]::OpenRead($manifestFile))
    if ($manifest.Id -cne [IO.Path]::GetFileName($Directory)) { throw 'Release directory and manifest IDs differ.' }
    return $manifest
}

function Assert-InstalledFiles {
    param([string]$Directory, $Manifest)
    $pending = [Collections.Generic.Stack[string]]::new()
    $pending.Push($Directory)
    $found = 0
    while ($pending.Count) {
        foreach ($item in Get-ChildItem -LiteralPath ($pending.Pop()) -Force) {
            if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Reparse point in release: $($item.FullName)" }
            if ($item.PSIsContainer) { $pending.Push($item.FullName); continue }
            $name = $item.FullName.Substring($Directory.Length + 1).Replace('\', '/')
            if ($name -ceq 'manifest.json') { continue }
            if (-not $Manifest.Files.ContainsKey($name) -or (Get-FileHash -LiteralPath $item.FullName).Hash -ne $Manifest.Files[$name]) {
                throw "Installed release file differs from manifest: $name"
            }
            $found++
        }
    }
    if ($found -ne $Manifest.Files.Count) { throw 'Installed release has missing files.' }
}

function Remove-PrivateStage {
    param([string]$Path, [string]$Parent)
    $full = [IO.Path]::GetFullPath($Path)
    if ([IO.Path]::GetDirectoryName($full) -ne [IO.Path]::GetFullPath($Parent) -or
        [IO.Path]::GetFileName($full) -notmatch '^\.stage-[0-9a-f]{32}$') {
        throw 'Refusing to remove an unexpected staging path.'
    }
    if (Test-Path -LiteralPath $full) {
        $null = Assert-PlainItem $full -Directory
        Remove-Item -LiteralPath $full -Recurse -Force
    }
}

function Publish-StageDirectory {
    param([string]$Path, [string]$Destination)
    $Path = [IO.Path]::GetFullPath($Path)
    $Destination = [IO.Path]::GetFullPath($Destination)
    if ([IO.Path]::GetDirectoryName($Path) -ne [IO.Path]::GetDirectoryName($Destination) -or
        [IO.Path]::GetFileName($Path) -notmatch '^\.stage-[0-9a-f]{32}\z') {
        throw 'Refusing to move an unexpected staging path.'
    }
    for ($attempt = 1; $attempt -le 8; $attempt++) {
        $null = Assert-PlainItem $Path -Directory
        if (Test-Path -LiteralPath $Destination) { throw "Destination already exists: $Destination" }
        try {
            [IO.Directory]::Move($Path, $Destination)
            return
        } catch {
            $cause = $_.Exception
            while ($cause.InnerException) { $cause = $cause.InnerException }
            if ($attempt -eq 8 -or ($cause -isnot [IO.IOException] -and $cause -isnot [UnauthorizedAccessException])) { throw }
            if (Test-Path -LiteralPath $Destination) { throw }
            Start-Sleep -Milliseconds 250
        }
    }
}

function Install-ReleaseFiles {
    param([string]$ArchivePath, [string]$ExpectedDigest, [string]$Releases)
    $null = Assert-PlainItem $ArchivePath
    $stream = [IO.File]::Open($ArchivePath, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::Read)
    $hasher = [Security.Cryptography.SHA256]::Create()
    $archive = $null
    $stage = Join-Path $Releases ('.stage-' + [Guid]::NewGuid().ToString('N'))
    try {
        $digest = [BitConverter]::ToString($hasher.ComputeHash($stream)).Replace('-', '')
        if ($digest -ne $ExpectedDigest) { throw 'Package SHA-256 does not match the trusted digest.' }
        $stream.Position = 0
        $archive = New-Object IO.Compression.ZipArchive($stream, [IO.Compression.ZipArchiveMode]::Read, $true)
        $entries = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
        foreach ($entry in $archive.Entries) {
            $isDirectory = $entry.FullName.EndsWith('/')
            $name = if ($isDirectory) { $entry.FullName.Substring(0, $entry.FullName.Length - 1) } else { $entry.FullName }
            Assert-PackagePath $name -Directory:$isDirectory
            if (($entry.ExternalAttributes -band 0x400) -or ((($entry.ExternalAttributes -shr 16) -band 0xF000) -eq 0xA000)) {
                throw "Archive contains a link: $name"
            }
            if ($isDirectory) { continue }
            if ($entries.ContainsKey($name)) { throw "Duplicate archive path: $name" }
            $entries.Add($name, $entry)
        }
        if ('manifest.json' -cnotin $entries.Keys) { throw 'Package manifest is missing.' }
        $manifestEntry = $entries['manifest.json']
        if ($manifestEntry.Length -gt 4MB) { throw 'Package manifest is too large.' }
        $manifest = Read-PackageManifest ($manifestEntry.Open())
        if ($entries.Count -ne $manifest.Files.Count + 1) { throw 'Archive file count differs from manifest.' }
        foreach ($name in $entries.Keys) {
            if ($name -cne 'manifest.json' -and $name -cnotin $manifest.Files.Keys) { throw "Archive contains an unlisted file: $name" }
        }

        $release = Join-Path $Releases $manifest.Id
        $null = [IO.Directory]::CreateDirectory($stage)
        foreach ($name in $entries.Keys) {
            $target = Join-Path $stage $name.Replace('/', '\')
            $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
            $inputStream = $entries[$name].Open()
            try {
                $outputStream = [IO.File]::Open($target, [IO.FileMode]::CreateNew)
                try { $inputStream.CopyTo($outputStream) } finally { $outputStream.Dispose() }
            } finally { $inputStream.Dispose() }
            if ($name -cne 'manifest.json' -and (Get-FileHash -LiteralPath $target).Hash -ne $manifest.Files[$name]) {
                throw "Package hash mismatch: $name"
            }
        }
        if (Test-Path -LiteralPath $release) {
            $installed = Read-Release $release
            if ((Get-FileHash -LiteralPath (Join-Path $release 'manifest.json')).Hash -ne
                (Get-FileHash -LiteralPath (Join-Path $stage 'manifest.json')).Hash) {
                throw "Release ID already belongs to a different package: $($manifest.Id)"
            }
            Assert-InstalledFiles $release $installed
        } else {
            Publish-StageDirectory $stage $release
        }
        return $manifest
    } finally {
        if ($archive) { $archive.Dispose() }
        $hasher.Dispose()
        $stream.Dispose()
        Remove-PrivateStage $stage $Releases
    }
}

function Invoke-PythonChecked {
    param([string[]]$Arguments, [int]$TimeoutSeconds = 30)
    $processResult = Invoke-WebNativeProcess -FilePath $PythonExe -ArgumentList $Arguments -TimeoutSeconds $TimeoutSeconds -Environment @{
        PYTHONPATH = ''
        PYTHONNOUSERSITE = '1'
        PYTHONDONTWRITEBYTECODE = '1'
    }
    if ($processResult.TimedOut -or $processResult.ExitCode -ne 0) {
        throw "Python step failed (timeout=$($processResult.TimedOut), exit=$($processResult.ExitCode))."
    }
    return $processResult.StdOut.Trim()
}

function Prepare-Dependencies {
    param($Manifest)
    $runtime = Invoke-PythonChecked @('-c', 'import sys,sysconfig; print(sys.version.split()[0], sysconfig.get_platform(), sys.implementation.cache_tag)')
    $releasePath = Join-Path $releases $Manifest.Id
    $requirements = Join-Path $releasePath $Manifest.RequirementsFile.Replace('/', '\')
    $target = Join-Path $dependencies $Manifest.RequirementsHash
    $marker = '.colorvision-requirements-sha256'
    $runtimeMarker = '.colorvision-python-runtime'
    if (Test-Path -LiteralPath $target) {
        $null = Assert-PlainItem $target -Directory
        $null = Assert-PlainItem (Join-Path $target $marker)
        $null = Assert-PlainItem (Join-Path $target $runtimeMarker)
        if ([IO.File]::ReadAllText((Join-Path $target $marker), $utf8) -ne $Manifest.RequirementsHash -or
            [IO.File]::ReadAllText((Join-Path $target $runtimeMarker), $utf8) -ne $runtime) {
            throw 'Dependency cache does not match the package and Python runtime.'
        }
        return
    }

    $wheelhouse = Join-Path $releasePath 'Backend\wheels'
    $hasWheels = Test-Path -LiteralPath $wheelhouse -PathType Container
    $hasLock = $Manifest.RequirementsFile -ceq 'Backend/requirements-package.txt'
    if ($hasLock -and -not $hasWheels) { throw 'The package is missing its offline Python wheelhouse.' }
    if ($hasWheels) {
        $null = Assert-PlainItem $wheelhouse -Directory
        if (-not (Get-ChildItem -LiteralPath $wheelhouse -File -Filter '*.whl' | Select-Object -First 1)) {
            throw 'The Python wheelhouse is empty.'
        }
    }
    if ($hasLock) {
        foreach ($line in [IO.File]::ReadAllLines($requirements, $utf8)) {
            $entry = $line.Trim()
            if ($entry -and -not $entry.StartsWith('#') -and
                $entry -notmatch '^[A-Za-z0-9_.-]+==[A-Za-z0-9_.!+-]+(?:\s+#.*)?\z') {
                throw 'The Python package lock must list pinned distributions, without direct references or pip flags.'
            }
        }
    }

    $stage = Join-Path $dependencies ('.stage-' + [Guid]::NewGuid().ToString('N'))
    try {
        $null = [IO.Directory]::CreateDirectory($stage)
        $pipArguments = @('-m', 'pip', '--isolated', 'install', '--disable-pip-version-check', '--no-input', '--target', $stage, '-r', $requirements)
        if ($hasWheels) { $pipArguments += @('--no-index', '--find-links', $wheelhouse, '--only-binary=:all:') }
        if ($hasLock) { $pipArguments += '--no-deps' }
        $null = Invoke-PythonChecked $pipArguments -TimeoutSeconds 600
        [IO.File]::WriteAllText((Join-Path $stage $marker), $Manifest.RequirementsHash, $utf8)
        [IO.File]::WriteAllText((Join-Path $stage $runtimeMarker), $runtime, $utf8)
        Publish-StageDirectory $stage $target
    } finally {
        Remove-PrivateStage $stage $dependencies
    }
}

function Test-CandidatePackage {
    param($Manifest)
    $source = Join-Path $releases $Manifest.Id
    $dependencyPath = Join-Path $dependencies $Manifest.RequirementsHash
    $code = @'
import json, os, re, shutil, sqlite3, sys, tempfile
from html.parser import HTMLParser
from importlib import import_module
from importlib.util import find_spec
from pathlib import Path
from urllib.parse import urljoin, urlsplit


class PackageProbeError(Exception):
    pass


class EntrypointAssets(HTMLParser):
    def __init__(self, route):
        super().__init__()
        self.route = route
        self.has_module = False
        self.files = set()

    def handle_starttag(self, tag, attrs):
        attributes = dict(attrs)
        if tag == 'script':
            reference = attributes.get('src')
            kind = 'script'
        elif tag == 'link':
            reference = attributes.get('href')
            rel = (attributes.get('rel') or '').lower().split()
            if 'modulepreload' in rel:
                kind = 'script'
            elif 'stylesheet' in rel:
                kind = 'style'
            elif 'preload' in rel and attributes.get('as') in ('script', 'style'):
                kind = attributes['as']
            else:
                return
        else:
            return
        if not reference:
            return
        target = urlsplit(urljoin(self.route, reference))
        if target.scheme or target.netloc or not target.path.startswith('/assets/'):
            return
        self.files.add((target.path, kind))
        if tag == 'script' and attributes.get('type') == 'module':
            self.has_module = True


def probe_public_frontend(client, dist, candidate):
    assets = set()
    for route in ('/', '/plugins', '/releases', '/tools', '/updates'):
        with client.get(route) as page:
            if page.status_code != 200 or page.mimetype != 'text/html':
                raise PackageProbeError(f'Invalid document for {route} (HTTP {page.status_code})')
            entrypoint = EntrypointAssets(route)
            entrypoint.feed(page.get_data(as_text=True))
        if not entrypoint.has_module:
            raise PackageProbeError(f'No local JavaScript module entrypoint for {route}')
        assets.update(entrypoint.files)

    mime_types = {
        'script': {'text/javascript', 'application/javascript', 'application/x-javascript'},
        'style': {'text/css'},
    }
    for path, kind in sorted(assets):
        with client.head(path) as file:
            if (file.status_code != 200 or file.mimetype not in mime_types[kind]
                    or not file.content_length):
                raise PackageProbeError(f'Invalid {kind} asset {path} (HTTP {file.status_code})')

    downloads_route = '/api/site/home/downloads'
    releases_route = '/api/site/releases'
    scripts = [path.read_bytes() for path in (dist / 'assets').glob('*.js')]
    uses_downloads = any(downloads_route.encode() in script for script in scripts)
    uses_releases = any(releases_route.encode() in script for script in scripts)
    if uses_downloads or uses_releases:
        if find_spec('services.setup_download') is not None:
            from services import setup_download
            if hasattr(setup_download, 'get_indexed_download_assistant'):
                from services.artifact_index import refresh_release_index
                index = refresh_release_index(candidate._cache, candidate.STORAGE)
                if index.get('skipped') or index.get('errors'):
                    raise PackageProbeError('Could not initialize the isolated release index')
                setup_download.verify_download_assistant(candidate._cache, candidate.STORAGE)
        if find_spec('services.app_publication') is not None:
            from services.app_publication import initialize_app_publication
            initialize_app_publication(candidate._cache, candidate.STORAGE)

    if uses_downloads:
        fields = {'latest_release', 'latest_android_release', 'download_assistant'}
        with client.get(downloads_route) as response:
            payload = response.get_json(silent=True)
            if response.status_code != 200 or not isinstance(payload, dict) or not fields <= payload.keys():
                raise PackageProbeError(f'Invalid home downloads response (HTTP {response.status_code})')

    if uses_releases:
        releases_url = releases_route + '?view=compact&page=1&page_size=25&android_page=1&android_page_size=25'
        array_fields = ('archive_visible_groups', 'archive_major_minor_options', 'archive_branch_options',
                        'archive_kind_options', 'archive_era_options')
        with client.get(releases_url) as response:
            payload = response.get_json(silent=True)
            app_info = payload.get('app_info') if isinstance(payload, dict) else None
            if (response.status_code != 200 or not isinstance(app_info, dict)
                    or not isinstance(app_info.get('latest_version'), str)
                    or 'download_assistant' not in payload
                    or any(not isinstance(payload.get(field), list) for field in array_fields)
                    or (payload.get('archive_page'), payload.get('android_page')) != (1, 1)
                    or (payload.get('archive_page_size'), payload.get('android_page_size')) != (25, 25)):
                raise PackageProbeError(f'Invalid compact release response (HTTP {response.status_code})')

    updates_route = '/api/site/updates'
    updates_reference = re.compile(rb'''([`"'])''' + re.escape(updates_route.encode()) + rb'\1')
    if find_spec('services.update_catalog') is not None and any(
        updates_reference.search(script) for script in scripts
    ):
        from services import update_catalog
        if hasattr(update_catalog, 'read_update_catalog'):
            from services.artifact_index import refresh_update_index
            index = refresh_update_index(candidate._cache, candidate.STORAGE)
            if index.get('skipped') or index.get('errors'):
                raise PackageProbeError('Could not initialize the isolated update catalog')
            fields = {'update_packages', 'other_update_files', 'other_update_items', 'update_summary', 'retention_note'}
            with client.get(updates_route) as response:
                payload = response.get_json(silent=True)
                if response.status_code != 200 or not isinstance(payload, dict) or not fields <= payload.keys():
                    raise PackageProbeError(f'Invalid update catalog response (HTTP {response.status_code})')

    if find_spec('services') is not None and find_spec('services.spectrum_release') is not None:
        from services import spectrum_release
        if hasattr(spectrum_release, 'get_indexed_spectrum_tool_card'):
            from services.artifact_index import refresh_tool_index
            index = refresh_tool_index(candidate._cache, candidate.STORAGE)
            if index.get('skipped') or index.get('errors'):
                raise PackageProbeError('Could not initialize the isolated tool catalog')
            with client.get('/api/site/tools') as response:
                payload = response.get_json(silent=True)
                if (response.status_code != 200 or not isinstance(payload, dict)
                        or not isinstance(payload.get('items'), list)
                        or not isinstance(payload.get('summary'), dict)
                        or not isinstance(payload.get('spectrum'), dict)):
                    raise PackageProbeError(f'Invalid tool catalog response (HTTP {response.status_code})')

    if find_spec('runtime_health') is not None:
        import runtime_health
        if hasattr(runtime_health, 'prepare_plugin_catalog'):
            try:
                runtime_health.prepare_plugin_catalog(candidate._cache, candidate.STORAGE)
            except (OSError, ValueError, RuntimeError, sqlite3.Error) as error:
                raise PackageProbeError(f'Could not initialize the isolated plugin catalog: {error}') from error
            with client.get('/api/plugins?SortBy=updated&SortOrder=desc&Page=1&PageSize=12') as response:
                payload = response.get_json(silent=True)
                if (response.status_code != 200 or not isinstance(payload, dict)
                        or payload.get('items') != [] or payload.get('categories') != []
                        or (payload.get('totalCount'), payload.get('page'), payload.get('pageSize')) != (0, 1, 12)):
                    raise PackageProbeError(f'Invalid plugin catalog response (HTTP {response.status_code})')

sys.dont_write_bytecode = True
with tempfile.TemporaryDirectory(prefix='cv-web-preflight-') as scratch:
    root = Path(scratch).resolve()
    source = Path(sys.argv[1])
    backend = root / 'Backend'
    frontend_dist = root / 'Frontend' / 'dist'
    shutil.copytree(source / 'Backend', backend, ignore=shutil.ignore_patterns('wheels', '__pycache__'))
    shutil.copytree(source / 'Frontend' / 'dist', frontend_dist)
    data = root / 'data'
    docs = root / 'docs'
    (data / 'storage').mkdir(parents=True)
    docs.mkdir()
    (data / 'config.json').write_text(json.dumps({
        'host': '127.0.0.1', 'scheduler_enabled': False, 'access_analytics_enabled': False,
    }), encoding='utf-8')
    os.environ['COLORVISION_WEB_DATA_DIR'] = str(data)
    os.environ['COLORVISION_WEB_DOCS_DIR'] = str(docs)
    os.environ['COLORVISION_WEB_RELEASE_ID'] = sys.argv[3]
    os.environ.pop('COLORVISION_ACTIVATION_HTTP_PRIVATE_KEY_FILE', None)
    sys.path[:0] = [str(backend), sys.argv[2]]
    previous_directory = Path.cwd()
    try:
        os.chdir(backend)
        import app as candidate
        try:
            if candidate.DB_PATH.resolve() != data / 'marketplace.db' or candidate.STORAGE.resolve() != data / 'storage':
                raise RuntimeError('Candidate backend did not use the isolated data directory')
            with candidate.app.test_client() as client:
                with client.get('/api/health') as health:
                    if (health.status_code != 200 or health.json.get('status') != 'ok'
                            or health.headers.get('X-ColorVision-Web-Release-Id') != sys.argv[3]
                            or health.headers.get('X-ColorVision-Web-Process-Id') != str(os.getpid())):
                        raise RuntimeError('Candidate backend did not pass isolated health')
                runtime_health = import_module('runtime_health') if find_spec('runtime_health') is not None else None
                public_readiness = callable(getattr(runtime_health, 'build_public_ready_payload', None))
                if not public_readiness:
                    with client.get('/api/ready') as ready:
                        if ready.status_code != 200 or ready.json.get('ready') is not True:
                            raise RuntimeError('Candidate backend did not pass isolated readiness')
                try:
                    probe_public_frontend(client, frontend_dist, candidate)
                    if public_readiness:
                        try:
                            runtime_health.prepare_public_catalogs(candidate._cache, candidate.STORAGE)
                        except (OSError, ValueError, RuntimeError, sqlite3.Error) as error:
                            raise PackageProbeError(f'Could not prepare isolated public readiness: {error}') from error
                        with client.get('/api/ready?scope=public') as ready:
                            payload = ready.get_json(silent=True)
                            if (ready.status_code != 200 or not isinstance(payload, dict)
                                    or payload.get('scope') != 'public' or payload.get('ready') is not True):
                                raise PackageProbeError(f'Invalid public readiness response (HTTP {ready.status_code})')
                            checks = payload.get('checks') or {}
                        if callable(getattr(runtime_health, 'probe_android_release_integrity', None)):
                            with client.get('/api/android/update') as android:
                                if android.status_code != 200 or android.get_json(silent=True) != {
                                    'schemaVersion': 1, 'available': False, 'release': None,
                                }:
                                    raise PackageProbeError(f'Invalid isolated Android manifest (HTTP {android.status_code})')
                        if callable(getattr(runtime_health, 'probe_changelog_catalog', None)):
                            with client.get('/api/site/changelog?view=compact&page=1&page_size=20') as changelog:
                                payload = changelog.get_json(silent=True)
                                if (changelog.status_code != 200 or not isinstance(payload, dict)
                                        or payload.get('changelog_page') != 1 or payload.get('changelog_total_entries') != 0
                                        or payload.get('app_info') != {'latest_version': '', 'changelog_html': ''}):
                                    raise PackageProbeError(f'Invalid isolated changelog catalog (HTTP {changelog.status_code})')
                            with client.get('/api/app/changelog') as raw_changelog:
                                if raw_changelog.status_code != 404:
                                    raise PackageProbeError(f'Invalid isolated empty changelog response (HTTP {raw_changelog.status_code})')
                        if callable(getattr(runtime_health, 'probe_home_overview', None)):
                            if not runtime_health.probe_home_overview(candidate._cache, candidate.STORAGE):
                                raise PackageProbeError('Missing isolated legacy home overview snapshot')
                            compact_fields = {'app_info', 'update_summary', 'tool_summary', 'recent_change_dashboard',
                                              'docs', 'download_assistant'}
                            full_fields = compact_fields | {'overview', 'overview_summary', 'overview_meta',
                                                            'filesystem_spotlight', 'recent_change_summary',
                                                            'update_packages', 'tool_items'}
                            storage = candidate.STORAGE
                            offline = storage.with_name('storage-offline')
                            storage.rename(offline)
                            try:
                                for url, fields in (('/api/site/home', full_fields),
                                                    ('/api/site/home?view=compact', compact_fields)):
                                    with client.get(url) as home:
                                        payload = home.get_json(silent=True)
                                        if (home.status_code != 200 or not isinstance(payload, dict)
                                                or payload.keys() != fields or payload['download_assistant'] is not None
                                                or not isinstance(payload['app_info'], dict)
                                                or not isinstance(payload['tool_summary'], dict)
                                                or payload['app_info'].get('current_count') != 0
                                                or payload['tool_summary'].get('file_count') != 0):
                                            raise PackageProbeError(f'Invalid isolated legacy home {url} (HTTP {home.status_code})')
                                        if url == '/api/site/home' and (
                                            not isinstance(payload['overview_meta'], dict)
                                            or payload['overview_meta'].get('cache_hit') is not True
                                            or not isinstance(payload['overview_summary'], dict)
                                            or payload['overview_summary'].get('top_level_file_count') != 0
                                        ):
                                            raise PackageProbeError('Legacy home did not retain the isolated overview snapshot')
                            finally:
                                offline.rename(storage)
                        if 'cvwindowsservice' in checks:
                            with client.get('/api/tool/cvwindowsservice/releases') as cvws:
                                if cvws.status_code != 200 or cvws.get_json(silent=True) != {
                                    'latestVersion': '', 'packages': [], 'count': 0,
                                }:
                                    raise PackageProbeError(f'Invalid isolated CVWindowsService catalog (HTTP {cvws.status_code})')
                except PackageProbeError as error:
                    print(f'WEB_PACKAGE_PREFLIGHT_ERROR: {error}')
        finally:
            candidate._helpers['access_recorder'].close()
    finally:
        os.chdir(previous_directory)
'@
    $output = Invoke-PythonChecked @('-I', '-S', '-c', $code, $source, $dependencyPath, $Manifest.Id) -TimeoutSeconds 60
    if ($output -cmatch '(?m)^WEB_PACKAGE_PREFLIGHT_ERROR: ([^\r\n]+)') {
        throw "Candidate package preflight failed: $($Matches[1])"
    }
}

function Read-ActiveRelease {
    if (-not (Test-Path -LiteralPath $activePath)) { return $null }
    $null = Assert-PlainItem $activePath
    $record = [IO.File]::ReadAllText($activePath, $utf8) | ConvertFrom-Json
    if ($record.schemaVersion -ne 1) { throw 'Invalid active release pointer.' }
    Assert-ReleaseId $record.releaseId
    if ($record.previousReleaseId) { Assert-ReleaseId $record.previousReleaseId }
    return $record
}

function Set-ActiveRelease {
    param($Record)
    if ($null -eq $Record) {
        if (Test-Path -LiteralPath $activePath) {
            $null = Assert-PlainItem $activePath
            [IO.File]::Delete($activePath)
        }
        return
    }
    $temporary = Join-Path $Root ('.active-' + [Guid]::NewGuid().ToString('N') + '.tmp')
    try {
        [IO.File]::WriteAllText($temporary, ($Record | ConvertTo-Json -Compress -Depth 4), $utf8)
        if (Test-Path -LiteralPath $activePath) {
            $null = Assert-PlainItem $activePath
            [IO.File]::Replace($temporary, $activePath, [System.Management.Automation.Language.NullString]::Value)
        } else {
            [IO.File]::Move($temporary, $activePath)
        }
    } finally {
        [IO.File]::Delete($temporary)
    }
}

function Initialize-ColorVisionWebTcpListenerLookup {
    if ('ColorVision.WebDeployment.TcpListeners' -as [type]) { return }
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ColorVision.WebDeployment
{
    public static class ReleaseProcess
    {
        private const uint Terminate = 0x0001;
        private const uint Synchronize = 0x00100000;
        private const uint WaitObject = 0;
        private const uint WaitTimeout = 258;

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern SafeWaitHandle OpenProcess(uint access, bool inherit, int processId);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool TerminateProcess(SafeWaitHandle handle, uint exitCode);

        public static SafeWaitHandle Pin(int processId)
        {
            var handle = OpenProcess(Terminate | Synchronize, false, processId);
            if (!handle.IsInvalid)
                return handle;
            var error = new Win32Exception(Marshal.GetLastWin32Error());
            handle.Dispose();
            throw error;
        }

        public static bool HasExited(SafeWaitHandle handle)
        {
            uint result = WaitForSingleObject(handle, 0);
            if (result == WaitObject)
                return true;
            if (result == WaitTimeout)
                return false;
            throw new Win32Exception(Marshal.GetLastWin32Error());
        }

        public static void Stop(SafeWaitHandle handle)
        {
            if (HasExited(handle) || TerminateProcess(handle, 1))
                return;
            var error = new Win32Exception(Marshal.GetLastWin32Error());
            if (!HasExited(handle))
                throw error;
        }
    }

    public static class TcpListeners
    {
        private const uint InsufficientBuffer = 122;
        private const int OwnerPidListenerTable = 3;
        private const int HeaderSize = sizeof(uint);

        [DllImport("iphlpapi.dll", ExactSpelling = true)]
        private static extern uint GetExtendedTcpTable(IntPtr table, ref int size,
            [MarshalAs(UnmanagedType.Bool)] bool order, AddressFamily family, int tableClass, uint reserved);

        public static int[] GetOwners(int port)
        {
            var owners = new HashSet<int>();
            // MIB_TCPROW_OWNER_PID and MIB_TCP6ROW_OWNER_PID. The layouts contain only DWORDs and byte arrays.
            ReadOwners(AddressFamily.InterNetwork, 24, 8, 20, port, owners);
            ReadOwners(AddressFamily.InterNetworkV6, 56, 20, 52, port, owners);
            var result = new int[owners.Count];
            owners.CopyTo(result);
            return result;
        }

        private static void ReadOwners(AddressFamily family, int rowSize, int portOffset, int ownerOffset,
            int port, HashSet<int> owners)
        {
            IntPtr table = IntPtr.Zero;
            int capacity = 0;
            try
            {
                for (int attempt = 0; attempt < 5; attempt++)
                {
                    int required = capacity;
                    uint status = GetExtendedTcpTable(table, ref required, false, family, OwnerPidListenerTable, 0);
                    if (status == InsufficientBuffer && required > capacity)
                    {
                        table = table == IntPtr.Zero ? Marshal.AllocHGlobal(required) : Marshal.ReAllocHGlobal(table, (IntPtr)required);
                        capacity = required;
                        continue;
                    }
                    if (status != 0)
                        throw new Win32Exception((int)status);

                    if (capacity < HeaderSize)
                        throw new InvalidOperationException("The TCP listener table header is missing.");
                    int count = Marshal.ReadInt32(table);
                    if (count < 0 || count > (capacity - HeaderSize) / rowSize)
                        throw new InvalidOperationException("The TCP listener table length is invalid.");

                    for (int i = 0, row = HeaderSize; i < count; i++, row += rowSize)
                    {
                        // The two low bytes of the port DWORD are in network byte order.
                        int offset = row + portOffset;
                        int localPort = (Marshal.ReadByte(table, offset) << 8) | Marshal.ReadByte(table, offset + 1);
                        if (localPort == port)
                        {
                            int owner = Marshal.ReadInt32(table, row + ownerOffset);
                            if (owner <= 0)
                                throw new InvalidOperationException("The TCP listener owner PID is invalid.");
                            owners.Add(owner);
                        }
                    }
                    return;
                }
                throw new InvalidOperationException("Could not read the changing TCP listener table.");
            }
            finally
            {
                if (table != IntPtr.Zero) Marshal.FreeHGlobal(table);
            }
        }
    }
}
'@
}

function Get-ListenerId {
    Initialize-ColorVisionWebTcpListenerLookup
    $owners = @([ColorVision.WebDeployment.TcpListeners]::GetOwners($Port))
    if ($owners.Count -gt 1) { throw "Port $Port has multiple listening processes." }
    if ($owners.Count -eq 1) { return [int]$owners[0] }
    return 0
}

function Assert-ReleaseProcess {
    param([int]$ProcessId, [string]$ReleaseId, [string]$LegacyEntry, [switch]$PassThru)
    $process = Get-CimInstance Win32_Process -Filter "ProcessId = $ProcessId"
    $appPath = if ($LegacyEntry) { $LegacyEntry } else { Join-Path (Join-Path $releases $ReleaseId) 'Backend\app.py' }
    $escapedApp = [Regex]::Escape($appPath)
    $commandPattern = '^\s*(?:"[^"\r\n]+"|\S+)\s+(?:"' + $escapedApp + '"|' + $escapedApp + ')\s+--port\s+' + $Port + '\s*\z'
    if (-not $process -or $process.ExecutablePath -ne $PythonExe -or
        $process.CommandLine -notmatch $commandPattern) {
        throw "Port $Port is not owned by the expected Web process ($appPath)."
    }
    if ($PassThru) { return $process }
}

function Test-ActivePublicFrontend {
    param([int]$ProcessId, [switch]$RequireTools, [switch]$RequirePlugins, [switch]$RequireAndroid, [switch]$RequireChangelog)
    $baseUrl = "http://127.0.0.1:$Port"
    $homeResponse = Invoke-WebRequest -Uri "$baseUrl/" -UseBasicParsing -TimeoutSec 3
    if ([string]$homeResponse.Headers['Content-Type'] -notlike 'text/html*') { throw 'The active homepage did not return HTML.' }

    $latest = Invoke-RestMethod -Uri "$baseUrl/api/app/latest-version" -TimeoutSec 3
    if ($latest.PSObject.Properties['version'].Value -isnot [string]) { throw 'Invalid active application version response.' }

    $downloads = Invoke-RestMethod -Uri "$baseUrl/api/site/home/downloads" -TimeoutSec 3
    foreach ($field in @('latest_release', 'latest_android_release', 'download_assistant')) {
        if (-not $downloads.PSObject.Properties[$field]) { throw 'Invalid active home downloads response.' }
    }

    $releasePage = Invoke-RestMethod -Uri "$baseUrl/api/site/releases?view=compact&page=1&page_size=25&android_page=1&android_page_size=25" -TimeoutSec 3
    if ($releasePage.archive_page -ne 1 -or $releasePage.android_page -ne 1 -or $releasePage.app_info.latest_version -isnot [string]) {
        throw 'Invalid active compact release response.'
    }

    $updates = Invoke-RestMethod -Uri "$baseUrl/api/site/updates" -TimeoutSec 3
    foreach ($field in @('update_packages', 'other_update_files', 'other_update_items', 'update_summary', 'retention_note')) {
        if (-not $updates.PSObject.Properties[$field]) { throw 'Invalid active incremental catalog response.' }
    }
    if ($RequireTools) {
        $tools = Invoke-RestMethod -Uri "$baseUrl/api/site/tools" -TimeoutSec 3
        if ($null -eq $tools -or -not $tools.PSObject.Properties['items'] -or
            -not $tools.PSObject.Properties['summary'] -or -not $tools.PSObject.Properties['spectrum'] -or
            $tools.items -isnot [array] -or $tools.summary -isnot [pscustomobject] -or
            $tools.spectrum -isnot [pscustomobject]) {
            throw 'Invalid active tool catalog response.'
        }
    }
    if ($RequirePlugins) {
        $plugins = Invoke-RestMethod -Uri "$baseUrl/api/plugins?SortBy=updated&SortOrder=desc&Page=1&PageSize=12" -TimeoutSec 3
        if ($null -eq $plugins -or -not $plugins.PSObject.Properties['items'] -or -not $plugins.PSObject.Properties['categories'] -or
            -not $plugins.PSObject.Properties['page'] -or -not $plugins.PSObject.Properties['pageSize'] -or
            $plugins.items -isnot [array] -or $plugins.categories -isnot [array] -or $plugins.page -ne 1 -or $plugins.pageSize -ne 12) {
            throw 'Invalid active plugin catalog response.'
        }
    }
    if ($RequireAndroid) {
        $android = Invoke-RestMethod -Uri "$baseUrl/api/android/update" -TimeoutSec 3
        if ($null -eq $android -or -not $android.PSObject.Properties['schemaVersion'] -or $android.schemaVersion -ne 1 -or
            -not $android.PSObject.Properties['release'] -or -not $android.PSObject.Properties['available'] -or
            $android.available -isnot [bool]) {
            throw 'Invalid active Android update manifest.'
        }
        if ($android.available) {
            $apk = $android.release
            foreach ($field in @('version', 'filename', 'size', 'sha256', 'downloadUrl')) {
                if ($null -eq $apk -or -not $apk.PSObject.Properties[$field]) { throw 'Invalid active Android update manifest.' }
            }
            if ($apk.version -isnot [string] -or $apk.version -cnotmatch '^[0-9]+(\.[0-9]+)*$' -or
                $apk.filename -cne "ColorVision-Android-$($apk.version).apk" -or
                ($apk.size -isnot [int] -and $apk.size -isnot [long]) -or $apk.size -lt 0 -or
                $apk.sha256 -cnotmatch '^[0-9a-f]{64}$' -or
                $apk.downloadUrl -cne "/api/android/update/$($apk.version)/download") {
                throw 'Invalid active Android update manifest.'
            }
        } elseif ($null -ne $android.release) {
            throw 'Invalid active Android update manifest.'
        }
    }
    if ($RequireChangelog) {
        $changelog = Invoke-RestMethod -Uri "$baseUrl/api/site/changelog?view=compact&page=1&page_size=20" -TimeoutSec 3
        if ($null -eq $changelog -or -not $changelog.PSObject.Properties['app_info'] -or $null -eq $changelog.app_info -or
            -not $changelog.PSObject.Properties['changelog_page'] -or $changelog.changelog_page -ne 1 -or
            -not $changelog.PSObject.Properties['changelog_page_size'] -or $changelog.changelog_page_size -ne 20 -or
            -not $changelog.PSObject.Properties['changelog_total_entries'] -or $changelog.changelog_total_entries -lt 0 -or
            -not $changelog.app_info.PSObject.Properties['latest_version'] -or $changelog.app_info.latest_version -isnot [string] -or
            -not $changelog.app_info.PSObject.Properties['changelog_html'] -or $changelog.app_info.changelog_html -isnot [string]) {
            throw 'Invalid active changelog catalog response.'
        }
    }
    if ((Get-ListenerId) -ne $ProcessId) { throw 'The listening process changed during public acceptance.' }
}

function Read-ReleaseStatus {
    param([string]$ReleaseId, [int]$ProcessId, [switch]$RequireReady, [switch]$Legacy, [switch]$RequirePublic,
        [switch]$RequireTools, [switch]$RequirePlugins, [switch]$RequireAndroid, [switch]$RequireChangelog, [switch]$UsePublicReadiness)
    if (-not $Legacy) {
        $health = Invoke-WebRequest -Uri "http://127.0.0.1:$Port/api/health" -UseBasicParsing -TimeoutSec 3
        $healthBody = $health.Content | ConvertFrom-Json
        if ([string]$health.Headers['X-ColorVision-Web-Release-Id'] -cne $ReleaseId -or
            [string]$health.Headers['X-ColorVision-Web-Process-Id'] -ne [string]$ProcessId -or $healthBody.status -ne 'ok') {
            throw 'Health response did not identify the expected release and listener.'
        }
    }
    if ($RequireReady) {
        $readyPath = if ($UsePublicReadiness) { '/api/ready?scope=public' } else { '/api/ready' }
        $ready = Invoke-RestMethod -Uri "http://127.0.0.1:$Port$readyPath" -TimeoutSec 3
        if ($UsePublicReadiness) {
            $scope = if ($null -ne $ready) { $ready.PSObject.Properties['scope'] }
            $readyFlag = if ($null -ne $ready) { $ready.PSObject.Properties['ready'] }
            if (-not $scope -or $scope.Value -isnot [string] -or $scope.Value -cne 'public' -or
                -not $readyFlag -or $readyFlag.Value -isnot [bool]) {
                throw 'Web release did not return a valid public readiness response.'
            }
        }
        if ($ready.ready -ne $true -or (Get-ListenerId) -ne $ProcessId) { throw 'Web release is not ready.' }
    }
    if ($RequirePublic) {
        Test-ActivePublicFrontend $ProcessId -RequireTools:$RequireTools -RequirePlugins:$RequirePlugins `
            -RequireAndroid:$RequireAndroid -RequireChangelog:$RequireChangelog
    }
}

function Test-ReleaseTaskStopped {
    $state = (Get-ScheduledTask -TaskName $TaskName -TaskPath $TaskPath).State
    if ($state -in ('Ready', 'Disabled')) { return $true }
    if ($state -in ('Running', 'Queued')) { return $false }
    throw "Unexpected state for scheduled task $TaskPath$TaskName ($state)."
}

function Get-StoppingReleaseListener {
    param([int]$OriginalProcessId)
    $listener = Get-ListenerId
    if ($listener -and $listener -ne $OriginalProcessId) { throw "The owner of port $Port changed during shutdown." }
    return $listener
}

function Stop-ReleaseTask {
    param([string]$ReleaseId, [string]$LegacyEntry)
    $original = Get-ListenerId
    $handle = $null
    try {
        if ($original) {
            if (-not $ReleaseId -and -not $LegacyEntry) { throw "Refusing to stop an unmanaged listener on port $Port." }
            $process = Assert-ReleaseProcess $original $ReleaseId $LegacyEntry -PassThru
            try { $handle = [ColorVision.WebDeployment.ReleaseProcess]::Pin($original) }
            catch { if (Get-StoppingReleaseListener $original) { throw } }
        }

        if (-not (Test-ReleaseTaskStopped)) { Stop-ScheduledTask -TaskName $TaskName -TaskPath $TaskPath }
        $clock = [Diagnostics.Stopwatch]::StartNew()
        do {
            $taskStopped = Test-ReleaseTaskStopped
            $owner = Get-StoppingReleaseListener $original
            $processExited = -not $handle -or [ColorVision.WebDeployment.ReleaseProcess]::HasExited($handle)
            if (-not $owner -and $processExited) {
                if ($taskStopped) { return }
                break
            }
            if ($taskStopped -and -not $processExited) { break }
            Start-Sleep -Milliseconds 200
        } while ($clock.ElapsedMilliseconds -lt 6000)

        if ($handle -and -not [ColorVision.WebDeployment.ReleaseProcess]::HasExited($handle)) {
            $null = Get-StoppingReleaseListener $original
            try { $verified = Assert-ReleaseProcess $original $ReleaseId $LegacyEntry -PassThru }
            catch { if (-not [ColorVision.WebDeployment.ReleaseProcess]::HasExited($handle)) { throw } }
            if (-not [ColorVision.WebDeployment.ReleaseProcess]::HasExited($handle)) {
                if (-not $process.CreationDate -or $verified.CreationDate -ne $process.CreationDate) {
                    throw "The original process on port $Port could not be revalidated."
                }
                [ColorVision.WebDeployment.ReleaseProcess]::Stop($handle)
            }
        }

        $clock.Restart()
        do {
            $taskStopped = Test-ReleaseTaskStopped
            $owner = Get-StoppingReleaseListener $original
            $processExited = -not $handle -or [ColorVision.WebDeployment.ReleaseProcess]::HasExited($handle)
            if ($taskStopped -and -not $owner -and $processExited) { return }
            Start-Sleep -Milliseconds 200
        } while ($clock.ElapsedMilliseconds -lt 5000)
        if ($owner -or -not $processExited) { throw "The previous Web process on port $Port did not stop." }
        throw "Scheduled task $TaskPath$TaskName did not stop."
    } finally {
        if ($handle) { $handle.Dispose() }
    }
}

function Start-ReleaseTask {
    param([string]$ReleaseId, [string]$LegacyEntry, [switch]$RequirePublic, [switch]$CatalogsPrepared,
        [switch]$RequireTools, [switch]$RequirePlugins, [switch]$RequireAndroid, [switch]$RequireChangelog, [switch]$UsePublicReadiness)
    if (Get-ListenerId) { throw "Port $Port is already listening." }
    $started = Get-Date
    Start-ScheduledTask -TaskName $TaskName -TaskPath $TaskPath
    $deadline = $started.AddSeconds(60)
    $nextTaskCheck = $started.AddSeconds(4)
    $lastError = 'No listener appeared.'
    $publicFailures = 0
    do {
        $owner = Get-ListenerId
        if ($owner) {
            Assert-ReleaseProcess $owner $ReleaseId $LegacyEntry
            $serviceReady = $false
            try {
                Read-ReleaseStatus $ReleaseId $owner -RequireReady -Legacy:([bool]$LegacyEntry) -UsePublicReadiness:$UsePublicReadiness
                $serviceReady = $true
            }
            catch { $lastError = $_.Exception.Message }
            if ($serviceReady) {
                if (-not $RequirePublic) { return $owner }
                try {
                    Test-ActivePublicFrontend $owner -RequireTools:$RequireTools -RequirePlugins:$RequirePlugins `
                        -RequireAndroid:$RequireAndroid -RequireChangelog:$RequireChangelog
                    return $owner
                }
                catch {
                    $lastError = $_.Exception.Message
                    $publicFailures++
                    if ($CatalogsPrepared -and $publicFailures -ge 3) {
                        throw "Web release $ReleaseId failed public acceptance after catalog preparation: $lastError"
                    }
                }
            }
        } elseif ((Get-Date) -ge $nextTaskCheck) {
            $task = Get-ScheduledTask -TaskName $TaskName -TaskPath $TaskPath
            $info = Get-ScheduledTaskInfo -TaskName $TaskName -TaskPath $TaskPath
            if ($task.State -eq 'Ready' -and $info.LastRunTime -ge $started.AddSeconds(-1)) {
                throw "Web release $ReleaseId exited before listening on port $Port (task result $($info.LastTaskResult))."
            }
            $nextTaskCheck = (Get-Date).AddSeconds(2)
        }
        Start-Sleep -Milliseconds 250
    } while ((Get-Date) -lt $deadline)
    throw "Web release $ReleaseId did not become ready: $lastError"
}

function Get-LegacyTaskAction {
    param($Task)
    $actions = @($Task.Actions)
    if ($actions.Count -ne 1 -or $actions[0].Execute.Trim('"') -ine $PythonExe -or
        $actions[0].WorkingDirectory -ine $DataDir -or
        $actions[0].Arguments -notmatch ('^\s*(?:"(?<entry>[^"\r\n]+)"|(?<entry>\S+))\s+--port\s+' + $Port + '\s*\z')) {
        throw 'The existing task does not match the legacy Web launcher.'
    }
    $entry = $Matches.entry
    $entryPath = if ([IO.Path]::IsPathRooted($entry)) { $entry } else { Join-Path $DataDir $entry }
    if ([IO.Path]::GetFullPath($entryPath) -ine (Join-Path $DataDir 'app.py')) {
        throw 'The existing task does not run the legacy Backend app.py.'
    }
    return [pscustomobject]@{
        entry = $entry
        execute = $actions[0].Execute
        arguments = $actions[0].Arguments
        workingDirectory = $actions[0].WorkingDirectory
    }
}

function New-PackageTaskAction {
    $launcher = (Assert-PlainItem (Join-Path $Root 'Start-WebPackage.ps1')).FullName
    $docs = (Assert-PlainItem $DocsDir -Directory).FullName
    $argument = '-NoLogo -NoProfile -NonInteractive -File "{0}" -Root "{1}" -Port {2} -PythonExe "{3}" -DataDir "{4}" -DocsDir "{5}"' -f
        $launcher, $Root, $Port, $PythonExe, $DataDir, $docs
    return New-ScheduledTaskAction -Execute (Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe') -Argument $argument -WorkingDirectory $Root
}

function Save-LegacyTaskAction {
    param($Action)
    $name = 'legacy-action-' + [DateTime]::UtcNow.ToString('yyyyMMddHHmmssfff') + '.json'
    $file = [IO.File]::Open((Join-Path $Root $name), [IO.FileMode]::CreateNew)
    try {
        $bytes = $utf8.GetBytes(($Action | ConvertTo-Json -Depth 4))
        $file.Write($bytes, 0, $bytes.Length)
    } finally { $file.Dispose() }
}

function Get-DatabaseSchema {
    param([string]$BackupPath)
    $database = Join-Path $DataDir 'marketplace.db'
    $null = Assert-PlainItem $database
    $code = @'
import sqlite3, sys
from pathlib import Path
from contextlib import closing
with closing(sqlite3.connect(Path(sys.argv[1]).as_uri() + '?mode=ro', uri=True, timeout=15)) as source:
    if len(sys.argv) > 2:
        with closing(sqlite3.connect(sys.argv[2], timeout=15)) as target:
            source.backup(target)
            if target.execute('PRAGMA quick_check').fetchone() != ('ok',):
                raise RuntimeError('SQLite backup is not valid')
            probe = target
            table = probe.execute("SELECT 1 FROM sqlite_master WHERE name='schema_version'").fetchone()
            row = probe.execute("SELECT value FROM schema_version WHERE key='version'").fetchone() if table else None
    else:
        table = source.execute("SELECT 1 FROM sqlite_master WHERE name='schema_version'").fetchone()
        row = source.execute("SELECT value FROM schema_version WHERE key='version'").fetchone() if table else None
    print(row[0] if row else 'unknown')
'@
    $arguments = @('-c', $code, $database)
    if ($BackupPath) { $arguments += $BackupPath }
    return Invoke-PythonChecked $arguments -TimeoutSeconds 120
}

function Assert-CompatibleSchema {
    param($Manifest, [string]$CurrentSchema)
    if ($CurrentSchema -eq 'unknown') { return }
    $schemaFile = Join-Path (Join-Path $releases $Manifest.Id) 'Backend\db\schema_version.py'
    $null = Assert-PlainItem $schemaFile
    $match = [Regex]::Match([IO.File]::ReadAllText($schemaFile, $utf8), '(?m)^CURRENT_SCHEMA_VERSION\s*=\s*(\d+)\s*$')
    if (-not $match.Success -or [int]$match.Groups[1].Value -lt [int]$CurrentSchema) {
        throw "Release $($Manifest.Id) cannot start on database schema $CurrentSchema."
    }
}

function Test-PendingPluginPublicationRecovery {
    $database = Join-Path $DataDir 'marketplace.db'
    $null = Assert-PlainItem $database
    $code = @'
import sqlite3, sys
from contextlib import closing
from pathlib import Path

with closing(sqlite3.connect(Path(sys.argv[1]).as_uri() + '?mode=ro', uri=True, timeout=15)) as db:
    table = db.execute("SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = 'plugin_publication_recovery'").fetchone()
    pending = table is not None and db.execute("SELECT 1 FROM plugin_publication_recovery WHERE state = 'pending' LIMIT 1").fetchone() is not None
    print(int(pending))
'@
    $status = Invoke-PythonChecked @('-I', '-S', '-c', $code, $database)
    if ($status -cnotin @('0', '1')) { throw 'Could not determine pending plugin publication recovery from SQLite.' }
    return $status -ceq '1'
}

function Test-PluginPublicationRecoverySupport {
    param($Manifest)
    $relativePath = 'Backend/services/plugin_publication_recovery.py'
    if (-not $Manifest -or $relativePath -cnotin $Manifest.Files.Keys) { return $false }
    $module = Join-Path (Join-Path $releases $Manifest.Id) $relativePath
    if (-not (Test-Path -LiteralPath $module -PathType Leaf)) { return $false }
    $null = Assert-PlainItem $module
    return $true
}

function Assert-PluginPublicationRecoveryCompatibility {
    param($Manifest, [bool]$Pending)
    if ($Pending -and -not (Test-PluginPublicationRecoverySupport $Manifest)) {
        $target = if ($Manifest) { "Web release $($Manifest.Id)" } else { 'the legacy Web task' }
        throw "Cannot activate $target while plugin publication filesystem recovery is pending. Start a recovery-capable Web release first."
    }
}

function Get-CandidatePublicCatalogs {
    param($Manifest, [ValidateSet('probe', 'prepare', 'prepare-plugin-data', 'capabilities', 'verify-legacy-changelog', 'verify-legacy-cvws')][string]$Mode = 'probe',
        [string]$BackupSchema, [switch]$FreshTarget)
    $source = Join-Path (Join-Path $releases $Manifest.Id) 'Backend'
    $dependencyPath = Join-Path $dependencies $Manifest.RequirementsHash
    $code = @'
import json, os, sqlite3, sys
from contextlib import closing
from importlib.util import find_spec
from pathlib import Path

sys.dont_write_bytecode = True
sys.path[:0] = [sys.argv[1], sys.argv[2]]
os.chdir(sys.argv[1])
if find_spec('runtime_health') is None:
    print(json.dumps({'supported': False, 'tools_supported': False, 'plugin_requirements_supported': False,
                      'plugin_catalog_supported': False, 'public_readiness_supported': False}))
    raise SystemExit(0)

import runtime_health
mode = sys.argv[4]
public_readiness_supported = callable(getattr(runtime_health, 'build_public_ready_payload', None))
if mode == 'capabilities':
    print(json.dumps({'public_readiness_supported': public_readiness_supported}))
    raise SystemExit(0)
if not hasattr(runtime_health, 'prepare_public_catalogs'):
    print(json.dumps({'supported': False, 'tools_supported': False, 'plugin_requirements_supported': False,
                      'plugin_catalog_supported': False, 'public_readiness_supported': public_readiness_supported}))
    raise SystemExit(0)

from config_loader import load_config
from db.schema_version import CURRENT_SCHEMA_VERSION, read_schema_version
from db_cache import CacheManager

data = Path(sys.argv[3])
os.environ['COLORVISION_WEB_DATA_DIR'] = str(data)
storage = Path(load_config(data)['storage_path'])
cache = CacheManager(data / 'marketplace.db')
metadata_probes = {
    field: probe for field, probe in (
        ('android_ready', getattr(runtime_health, 'probe_android_release_integrity', None)),
        ('changelog_ready', getattr(runtime_health, 'probe_changelog_catalog', None)),
        ('home_overview_ready', getattr(runtime_health, 'probe_home_overview', None)),
    ) if callable(probe)
}
result = {'supported': True, 'can_prepare': False, 'tools_supported': False, 'plugin_requirements_supported': False,
          'plugin_catalog_supported': hasattr(runtime_health, 'prepare_plugin_catalog'),
          'public_readiness_supported': public_readiness_supported}
result.update(dict.fromkeys(metadata_probes, False))
try:
    requirements = None
    if find_spec('services') is not None:
        if find_spec('services.spectrum_release') is not None:
            from services import spectrum_release
            result['tools_supported'] = hasattr(spectrum_release, 'get_indexed_spectrum_tool_card')
        if find_spec('services.plugin_package_requirements') is not None:
            from services import plugin_package_requirements as requirements
            result['plugin_requirements_supported'] = all(callable(getattr(requirements, name, None)) for name in (
                'backfill_package_requirements', 'has_pending_package_requirements',
            ))

    if mode == 'verify-legacy-changelog':
        with closing(cache.get_read_db()) as db:
            if read_schema_version(db) != CURRENT_SCHEMA_VERSION:
                raise ValueError('Changelog verification requires the candidate SQLite schema')
        from services.changelog_publication import refresh_changelog_catalog
        refresh_changelog_catalog(cache, storage)
        if not metadata_probes['changelog_ready'](cache, storage):
            raise RuntimeError('The changelog catalog is not ready')
        result.update(ready=True, changelog_ready=True)
    elif mode == 'verify-legacy-cvws':
        with closing(cache.get_read_db()) as db:
            if read_schema_version(db) != CURRENT_SCHEMA_VERSION:
                raise ValueError('CVWindowsService verification requires the candidate SQLite schema')
        from services.artifact_index import refresh_tool_index
        from services.cvws_catalog import has_cvws_catalog
        outcome = refresh_tool_index(cache, storage, only_if_changed=True)
        if outcome['errors'] or outcome.get('skipped') or not has_cvws_catalog(cache, storage):
            raise RuntimeError('; '.join(outcome['errors']) or 'The CVWindowsService catalog could not be refreshed')
        result.update(ready=True)
    elif mode == 'prepare-plugin-data':
        if not (result['plugin_requirements_supported'] or result['plugin_catalog_supported']):
            raise RuntimeError('Candidate does not support plugin data preparation')
        with closing(cache.get_read_db()) as db:
            schema = read_schema_version(db)
            tables = {row[0] for row in db.execute("SELECT name FROM sqlite_schema WHERE type = 'table'")}
        result['plugin_requirements_deferred'] = False
        result['public_catalogs_prepared'] = False
        if schema is None and not tables and sys.argv[5:] == ['unknown', 'fresh-target']:
            if result['plugin_catalog_supported']:
                cache.init_db()
                result['public_catalogs_prepared'] = runtime_health.prepare_public_catalogs(cache, storage)['ready']
            result.update(ready=True, plugin_requirements_backfilled=0)
        elif isinstance(schema, int) and schema < CURRENT_SCHEMA_VERSION and str(schema) == sys.argv[5]:
            # The candidate's regular startup owns forward migration. No shared data is written here.
            result.update(ready=True, plugin_requirements_backfilled=0, plugin_requirements_deferred=True)
        else:
            if schema != CURRENT_SCHEMA_VERSION or str(schema) != sys.argv[5]:
                raise ValueError(f'Expected candidate and verified backup schema {CURRENT_SCHEMA_VERSION}, '
                                 f'found live schema {schema} and backup schema {sys.argv[5]}')
            if result['plugin_requirements_supported'] and 'plugin_package_requirements' not in tables:
                cache.init_db()
            if result['plugin_catalog_supported']:
                runtime_health.prepare_plugin_catalog(cache, storage)
            count = 0
            if result['plugin_requirements_supported'] and requirements.has_pending_package_requirements(cache, storage):
                count = requirements.backfill_package_requirements(cache, storage)
                if requirements.has_pending_package_requirements(cache, storage):
                    raise RuntimeError(f'Indexed plugin package requirements are still pending after preparing {count} '
                                       'package(s). Check artifact storage availability and package indexing.')
            if result['plugin_catalog_supported']:
                catalogs = runtime_health.probe_public_catalogs(cache, storage)
                if 'error' in catalogs:
                    raise RuntimeError(f"Could not inspect the public catalogs: {catalogs['error']}")
                result['public_catalogs_prepared'] = catalogs['ready'] and all(
                    probe(cache, storage) for probe in metadata_probes.values()
                )
            result.update(ready=True, plugin_requirements_backfilled=count)
    else:
        with closing(cache.get_read_db()) as db:
            result['can_prepare'] = read_schema_version(db) == CURRENT_SCHEMA_VERSION
        if mode == 'prepare':
            result.update(runtime_health.prepare_public_catalogs(cache, storage))
        else:
            result.update(runtime_health.probe_public_catalogs(cache, storage))
        if result['ready']:
            result.update({field: probe(cache, storage) for field, probe in metadata_probes.items()})
except (OSError, ValueError, RuntimeError, sqlite3.Error) as error:
    result.update(ready=False, error=str(error))
print(json.dumps(result))
'@
    $arguments = @('-I', '-S', '-c', $code, $source, $dependencyPath, $DataDir, $Mode)
    if ($Mode -eq 'prepare-plugin-data') {
        $arguments += @($BackupSchema, $(if ($FreshTarget) { 'fresh-target' } else { 'existing-target' }))
    }
    $timeout = if ($Mode -eq 'verify-legacy-changelog') { 5 } else { 120 }
    $json = Invoke-PythonChecked $arguments -TimeoutSeconds $timeout
    return $json | ConvertFrom-Json
}

function Invoke-CandidatePluginDataPreparation {
    param($Manifest, [string]$BackupSchema, [switch]$FreshTarget, [Collections.IDictionary]$Timings)
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    try {
        $pluginData = Get-CandidatePublicCatalogs $Manifest -Mode 'prepare-plugin-data' -BackupSchema $BackupSchema -FreshTarget:$FreshTarget
        if (-not $pluginData.ready) { throw "Could not prepare plugin data: $($pluginData.error)" }
        return $pluginData
    } finally { $Timings.plugin_requirements_prepare = $elapsed.ElapsedMilliseconds }
}

$total = [Diagnostics.Stopwatch]::StartNew()
$phase = [Diagnostics.Stopwatch]::StartNew()
$lock = $null
$existing = $null
$candidate = $null
$switchStarted = $false
$schemaBefore = $null
$legacyAction = $null
$result = [ordered]@{
    timestamp = [DateTimeOffset]::UtcNow.ToString('o')
    status = 'failed'
    module = 'Web'
    server = $env:COMPUTERNAME
    source = 'zip_package'
    operation = if ($Rollback) { 'rollback' } elseif ($StageOnly) { 'stage' } else { 'install' }
    previous_commit = $null
    deployed_commit = $null
    previous_release_id = $null
    release_id = $null
    old_pid = $null
    new_pid = $null
    health = $null
    ready = $false
    backup_path = $null
    recovery = @()
    timings_ms = [ordered]@{}
}
try {
    if ($LegacyTakeover -and ($StageOnly -or -not $DocsDir)) { throw 'Legacy takeover requires activation and DocsDir.' }
    Import-Module (Join-Path $PSScriptRoot 'NativeProcess.psm1') -Force
    Add-Type -AssemblyName System.IO.Compression
    $Root = [IO.Path]::GetFullPath($Root)
    $null = [IO.Directory]::CreateDirectory($Root)
    $Root = (Assert-PlainItem $Root -Directory).FullName
    $PythonExe = (Assert-PlainItem $PythonExe).FullName
    $DataDir = if ($DataDir) { [IO.Path]::GetFullPath($DataDir) } else { Join-Path $Root 'data' }
    $activePath = Join-Path $Root 'active.json'
    $lockPath = Join-Path $Root '.deploy.lock'
    if (Test-Path -LiteralPath $lockPath) { $null = Assert-PlainItem $lockPath }
    $lock = [IO.File]::Open($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
    $releases = Join-Path $Root 'releases'
    $dependencies = Join-Path $Root 'dependencies'
    foreach ($directory in @($releases, $dependencies)) {
        $null = [IO.Directory]::CreateDirectory($directory)
        $null = Assert-PlainItem $directory -Directory
    }

    $existing = Read-ActiveRelease
    if ($LegacyTakeover -and $existing) { throw 'Legacy takeover requires a target without an active package.' }
    $previous = $null
    if ($existing) {
        $previous = Read-Release (Join-Path $releases $existing.releaseId)
        if ($existing.backendRequirementsSha256 -ne $previous.RequirementsHash) { throw 'Active release requirements digest differs from the manifest.' }
        $result.previous_commit = $previous.Commit
        $result.previous_release_id = $previous.Id
    }
    if ($Rollback) {
        if (-not $existing -or -not $existing.previousReleaseId) { throw 'No previous Web release is recorded.' }
        $previousDirectory = Join-Path $releases $existing.previousReleaseId
        $candidate = Read-Release $previousDirectory
        Assert-InstalledFiles $previousDirectory $candidate
    } else {
        $candidate = Install-ReleaseFiles ([IO.Path]::GetFullPath($ZipPath)) $Sha256 $releases
    }
    $result.release_id = $candidate.Id
    $result.deployed_commit = $candidate.Commit
    $result.timings_ms.package = $phase.ElapsedMilliseconds
    $phase.Restart()
    Prepare-Dependencies $candidate
    $result.timings_ms.dependencies = $phase.ElapsedMilliseconds
    $phase.Restart()
    if (-not $Rollback) {
        try { Test-CandidatePackage $candidate }
        finally { $result.timings_ms.preflight = $phase.ElapsedMilliseconds }
        $phase.Restart()
    }

    if ($StageOnly) {
        $result.status = 'staged'
    } else {
        $null = Assert-PlainItem $DataDir -Directory
        $null = Assert-PlainItem (Join-Path $DataDir 'config.json')
        $null = Assert-PlainItem (Join-Path $DataDir 'marketplace.db')
        $pendingPluginRecovery = Test-PendingPluginPublicationRecovery
        Assert-PluginPublicationRecoveryCompatibility $candidate $pendingPluginRecovery
        $task = Get-ScheduledTask -TaskName $TaskName -TaskPath $TaskPath
        $oldListener = Get-ListenerId
        if ($LegacyTakeover) {
            if (-not $oldListener) { throw 'The legacy Web service is not listening.' }
            $legacyAction = Get-LegacyTaskAction $task
            Assert-ReleaseProcess $oldListener '' $legacyAction.entry
            Read-ReleaseStatus '' $oldListener -RequireReady -Legacy
            $packageAction = New-PackageTaskAction
            $result.old_pid = $oldListener
        } elseif ($oldListener) {
            if (-not $existing) { throw "Refusing to stop an unmanaged listener on port $Port." }
            Assert-ReleaseProcess $oldListener $existing.releaseId
            $result.old_pid = $oldListener
        }
        $alreadyHealthy = $false
        $catalogs = Get-CandidatePublicCatalogs $candidate
        $requirePublic = [bool]$catalogs.supported
        $requireTools = [bool]$catalogs.tools_supported
        $requirePlugins = [bool]$catalogs.plugin_catalog_supported
        $cvwsWasInitialized = $catalogs.PSObject.Properties['checks'] -and
            $catalogs.checks.PSObject.Properties['cvwindowsservice'] -and $catalogs.checks.cvwindowsservice.ready
        $androidReadiness = $catalogs.PSObject.Properties['android_ready']
        $requireAndroid = $null -ne $androidReadiness
        $changelogReadiness = $catalogs.PSObject.Properties['changelog_ready']
        $requireChangelog = $null -ne $changelogReadiness
        $homeOverviewReadiness = $catalogs.PSObject.Properties['home_overview_ready']
        $requireHomeOverview = $null -ne $homeOverviewReadiness
        $usePublicReadiness = [bool]$catalogs.public_readiness_supported
        $catalogError = $catalogs.PSObject.Properties['error']
        if ($catalogError -and $catalogError.Value) { throw "Could not inspect the public catalogs: $($catalogError.Value)" }
        if ($existing -and $oldListener -and $existing.releaseId -ceq $candidate.Id -and -not $Rollback) {
            try {
                Read-ReleaseStatus $candidate.Id $oldListener -RequireReady -RequirePublic:$requirePublic `
                    -RequireTools:$requireTools -RequirePlugins:$requirePlugins -RequireAndroid:$requireAndroid `
                    -RequireChangelog:$requireChangelog -UsePublicReadiness:$usePublicReadiness
                $alreadyHealthy = $true
            } catch {
                Write-Verbose 'The current release did not pass readiness. Restarting it.'
            }
        }
        if ($alreadyHealthy) {
            $result.new_pid = $oldListener
            $result.health = 'ok'
            $result.ready = $true
            $result.status = 'already_current'
        } else {
            $backups = Join-Path $Root 'backups'
            $null = [IO.Directory]::CreateDirectory($backups)
            $null = Assert-PlainItem $backups -Directory
            $backup = Join-Path $backups ([DateTime]::UtcNow.ToString('yyyyMMdd-HHmmss') + '-' + [Guid]::NewGuid().ToString('N') + '.db')
            $schemaBefore = Get-DatabaseSchema $backup
            $result.backup_path = $backup
            Assert-CompatibleSchema $candidate $schemaBefore
            $result.timings_ms.backup = $phase.ElapsedMilliseconds
            $phase.Restart()
            if ($catalogs.ready -and $catalogs.can_prepare -and
                (($requireAndroid -and -not $androidReadiness.Value) -or ($requireChangelog -and -not $changelogReadiness.Value) -or
                    ($requireHomeOverview -and -not $homeOverviewReadiness.Value -and -not $pendingPluginRecovery))) {
                $catalogPrepareStarted = $phase.ElapsedMilliseconds
                $prepared = Get-CandidatePublicCatalogs $candidate -Mode 'prepare'
                $result.timings_ms.catalog_prepare = $phase.ElapsedMilliseconds - $catalogPrepareStarted
                if (-not $prepared.ready) { throw "Could not prepare release metadata: $($prepared.error)" }
                if (($requireAndroid -and -not $prepared.android_ready) -or ($requireChangelog -and -not $prepared.changelog_ready) -or
                    ($requireHomeOverview -and -not $prepared.home_overview_ready)) {
                    throw 'Release metadata did not become ready.'
                }
                $catalogs = $prepared
            }
            $pluginData = $null
            $requiresPluginPreparation = $catalogs.plugin_requirements_supported -or $requirePlugins
            # An outgoing recovery-capable process can start a publication after the first probe.
            $deferPluginPreparation = $pendingPluginRecovery -or (Test-PluginPublicationRecoverySupport $previous)
            if ($requiresPluginPreparation -and -not $deferPluginPreparation) {
                $pluginData = Invoke-CandidatePluginDataPreparation $candidate $schemaBefore -Timings $result.timings_ms `
                    -FreshTarget:(-not $existing -and -not $oldListener)
            }
            if ($legacyAction) {
                if ($schemaBefore -eq 'unknown') { throw 'Legacy takeover requires a known SQLite schema for recovery.' }
                Save-LegacyTaskAction $legacyAction
            }
            $phase.Restart()

            $switchStarted = $true
            Stop-ReleaseTask $(if ($existing) { $existing.releaseId }) $(if ($legacyAction) { $legacyAction.entry })
            $stopCompleted = $phase.ElapsedMilliseconds
            $result.timings_ms.switch_stop = $stopCompleted
            $pendingPluginRecovery = Test-PendingPluginPublicationRecovery
            Assert-PluginPublicationRecoveryCompatibility $candidate $pendingPluginRecovery
            if ($requiresPluginPreparation -and $deferPluginPreparation -and -not $pendingPluginRecovery) {
                $pluginData = Invoke-CandidatePluginDataPreparation $candidate $schemaBefore -Timings $result.timings_ms `
                    -FreshTarget:(-not $existing -and -not $oldListener)
            }
            if ($pluginData -and $pluginData.plugin_requirements_deferred) { $result.plugin_requirements_deferred = $true }
            $catalogsPrepared = $requirePublic -and $catalogs.ready -and (-not $requireAndroid -or $catalogs.android_ready) -and
                (-not $requireChangelog -or $catalogs.changelog_ready) -and (-not $requireHomeOverview -or $catalogs.home_overview_ready)
            if ($pluginData -and $pluginData.public_catalogs_prepared) { $catalogsPrepared = $true }
            if (-not $pendingPluginRecovery -and $requirePublic -and $catalogs.can_prepare -and -not $catalogsPrepared) {
                $catalogPrepareStarted = $phase.ElapsedMilliseconds
                $prepared = Get-CandidatePublicCatalogs $candidate -Mode 'prepare'
                $result.timings_ms.catalog_prepare = $phase.ElapsedMilliseconds - $catalogPrepareStarted
                if (-not $prepared.ready) { throw "Could not prepare the public catalogs: $($prepared.error)" }
                if ($requireHomeOverview -and -not $prepared.home_overview_ready) { throw 'Legacy home overview did not become ready.' }
                $catalogsPrepared = $true
            }
            if ($requireChangelog -and $catalogsPrepared -and $catalogs.can_prepare -and $oldListener -and
                (-not $previous -or 'Backend/services/changelog_publication.py' -cnotin $previous.Files.Keys)) {
                # An older runtime can write the source file after the preflight snapshot was prepared.
                try {
                    $changelog = Get-CandidatePublicCatalogs $candidate -Mode 'verify-legacy-changelog'
                    if (-not $changelog.ready) { throw "Could not verify the legacy changelog: $($changelog.error)" }
                } catch {
                    $result.changelog_verification_deferred = $_.Exception.Message
                }
            }
            if ($cvwsWasInitialized -and $catalogsPrepared -and $catalogs.can_prepare -and $oldListener -and
                (-not $previous -or 'Backend/services/cvws_catalog.py' -cnotin $previous.Files.Keys)) {
                $cvws = Get-CandidatePublicCatalogs $candidate -Mode 'verify-legacy-cvws'
                if (-not $cvws.ready) { throw "Could not verify the legacy CVWindowsService catalog: $($cvws.error)" }
            }
            $pointerAt = $phase.ElapsedMilliseconds
            if ($legacyAction) {
                $null = Set-ScheduledTask -TaskPath $TaskPath -TaskName $TaskName -Action $packageAction
            }
            $pointer = [ordered]@{
                schemaVersion = 1
                releaseId = $candidate.Id
                previousReleaseId = if ($existing -and $existing.releaseId -ne $candidate.Id) { $existing.releaseId } elseif ($existing) { $existing.previousReleaseId } else { $null }
                backendRequirementsSha256 = $candidate.RequirementsHash
            }
            Set-ActiveRelease $pointer
            $startAt = $phase.ElapsedMilliseconds
            $result.timings_ms.switch_pointer = $startAt - $pointerAt
            $result.new_pid = Start-ReleaseTask $candidate.Id -RequirePublic:$requirePublic -CatalogsPrepared:$catalogsPrepared `
                -RequireTools:$requireTools -RequirePlugins:$requirePlugins -RequireAndroid:$requireAndroid `
                -RequireChangelog:$requireChangelog -UsePublicReadiness:$usePublicReadiness
            $readyAt = $phase.ElapsedMilliseconds
            $result.timings_ms.switch_start = $readyAt - $startAt
            $result.timings_ms.switch = $readyAt
            $result.health = 'ok'
            $result.ready = $true
            $result.status = 'success'
        }
    }
} catch {
    $result.error = $_.Exception.Message
    if ($switchStarted) {
        $result.timings_ms.switch = $phase.ElapsedMilliseconds
        $phase.Restart()
        try {
            $active = Read-ActiveRelease
            if ($existing -or $legacyAction) {
                Assert-PluginPublicationRecoveryCompatibility $previous (Test-PendingPluginPublicationRecovery)
            }
            if ($existing) {
                $previousPublicReadiness = (Get-CandidatePublicCatalogs $previous -Mode 'capabilities').public_readiness_supported
            }
            Stop-ReleaseTask $(if ($active) { $active.releaseId }) $(if (-not $active -and $legacyAction) { $legacyAction.entry })
            $pendingPluginRecovery = Test-PendingPluginPublicationRecovery
            if ($existing) {
                $schemaAfter = Get-DatabaseSchema
                if ($schemaBefore -eq 'unknown' -or $schemaAfter -ne $schemaBefore) {
                    throw "Automatic rollback blocked after database schema changed ($schemaBefore -> $schemaAfter)."
                }
                Assert-CompatibleSchema $previous $schemaAfter
                Assert-PluginPublicationRecoveryCompatibility $previous $pendingPluginRecovery
                Set-ActiveRelease $existing
                $result.recovered_pid = Start-ReleaseTask $existing.releaseId -UsePublicReadiness:$previousPublicReadiness
                $result.recovery = @('previous_release_verified')
            } elseif ($legacyAction) {
                $schemaAfter = Get-DatabaseSchema
                if ($schemaAfter -ne $schemaBefore) { throw "Legacy task recovery blocked after database schema changed ($schemaBefore -> $schemaAfter)." }
                Assert-PluginPublicationRecoveryCompatibility $null $pendingPluginRecovery
                Set-ActiveRelease $null
                $restore = New-ScheduledTaskAction -Execute $legacyAction.execute -Argument $legacyAction.arguments -WorkingDirectory $legacyAction.workingDirectory
                $null = Set-ScheduledTask -TaskPath $TaskPath -TaskName $TaskName -Action $restore
                $result.recovered_pid = Start-ReleaseTask '' $legacyAction.entry
                $result.recovery = @('legacy_release_verified')
            } else {
                Set-ActiveRelease $null
                $result.recovery = @('no_previous_package_release')
            }
        } catch {
            $result.recovery = @('recovery_failed')
            $result.recovery_error = $_.Exception.Message
        } finally {
            $result.timings_ms.recovery = $phase.ElapsedMilliseconds
        }
    }
} finally {
    $result.timings_ms.total = $total.ElapsedMilliseconds
    if ($lock) {
        try {
            if ($HistoryPath -and -not $StageOnly) {
                Import-Module (Join-Path $PSScriptRoot 'DeploymentHistory.psm1') -Force
                $null = Write-WebDeploymentHistory -HistoryPath $HistoryPath -Record $result
            }
        } catch {
            $result.history_error = $_.Exception.Message
        } finally { $lock.Dispose() }
    }
}
$result | ConvertTo-Json -Depth 8 -Compress
if ($result.status -eq 'failed') { exit 1 }
