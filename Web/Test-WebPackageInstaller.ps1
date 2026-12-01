[CmdletBinding(DefaultParameterSetName = 'Installer')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Package')][string]$PackagePath,
    [Parameter(Mandatory, ParameterSetName = 'Package')][string]$PythonExe
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Assert-Condition($Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function New-StagedInstaller([string]$Source) {
    $path = Join-Path $incoming ([Guid]::NewGuid().ToString('N') + '.ps1')
    [IO.File]::WriteAllText($path, $Source, $utf8)
    return $path
}

function Read-TestManifest($Document) {
    $bytes = $utf8.GetBytes(($Document | ConvertTo-Json -Depth 4))
    return Read-PackageManifest ([IO.MemoryStream]::new($bytes))
}

function Test-ListenerOwnership {
    foreach ($address in @([Net.IPAddress]::Loopback, [Net.IPAddress]::IPv6Loopback)) {
        $listener = [Net.Sockets.TcpListener]::new($address, 0)
        $listener.Start()
        try {
            $Port = $listener.LocalEndpoint.Port
            $owners = @(Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction Stop |
                Select-Object -ExpandProperty OwningProcess -Unique)
            Assert-Condition ($owners.Count -eq 1 -and $owners[0] -eq $PID) "The $address listener fixture has an unexpected owner."
            Assert-Condition ((Get-ListenerId) -eq $owners[0]) "The native $address lookup disagrees with Windows CIM."
        } finally {
            $listener.Stop()
        }
        Assert-Condition ((Get-ListenerId) -eq 0) "The native lookup still sees the closed $address listener."
    }
    Write-Output 'Native IPv4 and IPv6 listener ownership matches Windows CIM.'
}

function Test-ReleaseListenerShutdown {
    param([ValidateSet('orphan', 'natural', 'running', 'reused', 'changed', 'unknown')][string]$Scenario)

    $endpoint = Join-Path $root "$Scenario-port.txt"
    $fixture = @'
$ErrorActionPreference = 'Stop'
$listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
$listener.Start()
[IO.File]::WriteAllText('__ENDPOINT__', [string]$listener.LocalEndpoint.Port)
Start-Sleep -Seconds 30
'@
    $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($fixture.Replace('__ENDPOINT__', $endpoint.Replace("'", "''"))))
    $windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $child = Start-Process -FilePath $windowsPowerShell -ArgumentList @('-NoProfile', '-NonInteractive', '-EncodedCommand', $encoded) -PassThru -WindowStyle Hidden
    try {
        $clock = [Diagnostics.Stopwatch]::StartNew()
        do {
            $Port = 0
            if (Test-Path -LiteralPath $endpoint) {
                $null = [int]::TryParse((Get-Content -LiteralPath $endpoint -Raw), [ref]$Port)
            }
            if (-not $Port) { Start-Sleep -Milliseconds 50 }
        } while (-not $Port -and -not $child.HasExited -and $clock.ElapsedMilliseconds -lt 5000)
        Assert-Condition ($Port -and (Get-ListenerId) -eq $child.Id) 'Shutdown fixture did not own its listener.'

        $TaskName = 'LocalShutdownFixture'
        $TaskPath = '\ValidationOnly\'
        $state = @{ task = if ($Scenario -eq 'unknown') { 'Unknown' } else { 'Running' }; stop_calls = 0; checks = 0 }
        $listenerLookup = (Get-Command Get-ListenerId).ScriptBlock
        function Get-ListenerId {
            if ($Scenario -eq 'changed' -and $state.stop_calls -gt 0) { return $child.Id + 1 }
            return & $listenerLookup
        }
        function Assert-ReleaseProcess($ProcessId, $ReleaseId, $LegacyEntry, [switch]$PassThru) {
            Assert-Condition ($ProcessId -eq $child.Id -and $ReleaseId -eq 'fixture-release') 'Shutdown adopted an unrelated process.'
            $state.checks++
            $created = $child.StartTime
            if ($Scenario -eq 'reused' -and $state.checks -gt 1) { $created = $created.AddSeconds(1) }
            if ($PassThru) { return [pscustomobject]@{ CreationDate = $created } }
        }
        function Get-ScheduledTask($TaskName, $TaskPath) {
            if ($Scenario -eq 'running' -and $child.HasExited) { return @{ State = 'Ready' } }
            return @{ State = $state.task }
        }
        function Stop-ScheduledTask($TaskName, $TaskPath) {
            $state.stop_calls++
            if ($Scenario -ne 'running') { $state.task = 'Ready' }
            if ($Scenario -eq 'natural') {
                $child.Kill()
                $null = $child.WaitForExit(3000)
            }
        }

        $clock.Restart()
        if ($Scenario -in ('orphan', 'natural', 'running')) {
            Stop-ReleaseTask 'fixture-release'
            Assert-Condition ($child.HasExited -and (Get-ListenerId) -eq 0) 'Shutdown left the original listener alive.'
            if ($Scenario -eq 'running') {
                Assert-Condition ($clock.ElapsedMilliseconds -ge 6000) 'An active task lost the six-second stop window.'
            } else {
                Assert-Condition ($clock.ElapsedMilliseconds -lt 4500) 'An idle task waited for the six-second fallback.'
            }
            Assert-Condition ($state.stop_calls -eq 1) 'Scheduled stop was not requested exactly once.'
            Assert-Condition ($state.checks -eq $(if ($Scenario -eq 'natural') { 1 } else { 2 })) 'Unexpected forced-stop validation.'
        } else {
            $failed = $false
            try { Stop-ReleaseTask 'fixture-release' }
            catch {
                $expected = switch ($Scenario) {
                    'reused' { '*could not be revalidated*' }
                    'changed' { '*changed during shutdown*' }
                    'unknown' { '*Unexpected state*' }
                }
                $failed = $_.Exception.Message -like $expected
            }
            Assert-Condition ($failed -and -not $child.HasExited) "Shutdown did not fail closed in the $Scenario fixture."
        }
    } finally {
        if (-not $child.HasExited) { $child.Kill(); $null = $child.WaitForExit(3000) }
        $child.Dispose()
    }
}

function Test-LegacyTaskAction {
    $DataDir = Join-Path $root 'legacy'
    $PythonExe = Join-Path $root 'python.exe'
    $Port = 19998
    $action = @{ Execute = $PythonExe; WorkingDirectory = $DataDir; Arguments = '.\app.py --port 19998' }
    $task = @{ Actions = @($action) }
    Assert-Condition ((Get-LegacyTaskAction $task).entry -ceq '.\app.py') 'Relative legacy app.py was rejected.'

    $action.Arguments = '"' + (Join-Path $DataDir 'app.py') + '" --port 19998'
    Assert-Condition ((Get-LegacyTaskAction $task).arguments -ceq $action.Arguments) 'Quoted legacy action was not preserved.'

    $action.Arguments = 'other\app.py --port 19998'
    $rejected = $false
    try { Get-LegacyTaskAction $task | Out-Null }
    catch { $rejected = $_.Exception.Message -eq 'The existing task does not run the legacy Backend app.py.' }
    Assert-Condition $rejected 'A different app.py was accepted as the legacy Web task.'
    Write-Output 'Legacy task validation preserves known actions and rejects a different entrypoint.'
}

function Test-PublicFrontendAcceptance {
    $Port = 19998
    $updatesUnavailable = $false
    $toolsPayload = $null
    $pluginPayload = $null
    $androidPayload = $null
    $changelogPayload = $null
    function Get-ListenerId { return 42 }
    function Invoke-WebRequest($Uri, [switch]$UseBasicParsing, $TimeoutSec) {
        Assert-Condition ($Uri -ceq "http://127.0.0.1:$Port/") 'The public probe did not request the homepage.'
        return @{ Headers = @{ 'Content-Type' = 'text/html; charset=utf-8' } }
    }
    function Invoke-RestMethod($Uri, $TimeoutSec) {
        switch -Wildcard ($Uri) {
            '*/api/app/latest-version' { return [pscustomobject]@{ version = '1.2.3.4' } }
            '*/api/site/home/downloads' { return [pscustomobject]@{ latest_release = $null; latest_android_release = $null; download_assistant = $null } }
            '*/api/site/releases*' { return [pscustomobject]@{ archive_page = 1; android_page = 1; app_info = @{ latest_version = '1.2.3.4' } } }
            '*/api/site/updates' {
                if ($updatesUnavailable) { throw 'Updates HTTP 503 fixture' }
                return [pscustomobject]@{ update_packages = @(); other_update_files = @(); other_update_items = @(); update_summary = @{}; retention_note = '' }
            }
            '*/api/site/tools' {
                if (-not $toolsPayload) { throw 'Unexpected tool probe for a legacy package.' }
                return ($toolsPayload | ConvertFrom-Json)
            }
            '*/api/plugins?SortBy=*' {
                if (-not $pluginPayload) { throw 'Unexpected plugin probe for a legacy package.' }
                return ($pluginPayload | ConvertFrom-Json)
            }
            '*/api/android/update' {
                if (-not $androidPayload) { throw 'Unexpected Android probe for a legacy package.' }
                return ($androidPayload | ConvertFrom-Json)
            }
            '*/api/site/changelog?view=*' {
                if (-not $changelogPayload) { throw 'Unexpected changelog probe for a legacy package.' }
                return ($changelogPayload | ConvertFrom-Json)
            }
            default { throw "Unexpected public probe $Uri" }
        }
    }

    Test-ActivePublicFrontend 42
    $updatesUnavailable = $true
    $rejected = $false
    try { Test-ActivePublicFrontend 42 }
    catch { $rejected = $_.Exception.Message -eq 'Updates HTTP 503 fixture' }
    Assert-Condition $rejected 'An unavailable incremental updates endpoint passed public acceptance.'

    $updatesUnavailable = $false
    $toolsPayload = '{"items":[],"summary":{},"spectrum":{}}'
    Test-ActivePublicFrontend 42 -RequireTools
    foreach ($toolsPayload in @('{"items":{},"summary":{},"spectrum":{}}', '{"items":[],"summary":[],"spectrum":{}}',
            '{"items":[],"summary":{},"spectrum":null}', '{"items":[],"summary":{}}')) {
        $rejected = $false
        try { Test-ActivePublicFrontend 42 -RequireTools }
        catch { $rejected = $_.Exception.Message -eq 'Invalid active tool catalog response.' }
        Assert-Condition $rejected 'An invalid tool catalog passed public acceptance.'
    }
    $pluginPayload = '{"items":[],"categories":[],"page":1,"pageSize":12}'
    Test-ActivePublicFrontend 42 -RequirePlugins
    $pluginPayload = '{"items":{},"categories":[],"page":1,"pageSize":12}'
    $rejected = $false
    try { Test-ActivePublicFrontend 42 -RequirePlugins }
    catch { $rejected = $_.Exception.Message -eq 'Invalid active plugin catalog response.' }
    Assert-Condition $rejected 'An invalid plugin catalog passed public acceptance.'
    $androidPayload = '{"schemaVersion":1,"available":false,"release":null}'
    Test-ActivePublicFrontend 42 -RequireAndroid
    $apk = @{ version = '2.10'; filename = 'ColorVision-Android-2.10.apk'; size = 200; sha256 = 'a' * 64;
        downloadUrl = '/api/android/update/2.10/download' }
    $androidPayload = @{ schemaVersion = 1; available = $true; release = $apk } | ConvertTo-Json -Compress
    Test-ActivePublicFrontend 42 -RequireAndroid
    $apk.downloadUrl = '/download/ColorVision-Android-2.10.apk'
    $androidPayload = @{ schemaVersion = 1; available = $true; release = $apk } | ConvertTo-Json -Compress
    $rejected = $false
    try { Test-ActivePublicFrontend 42 -RequireAndroid }
    catch { $rejected = $_.Exception.Message -eq 'Invalid active Android update manifest.' }
    Assert-Condition $rejected 'An invalid Android download URL passed public acceptance.'
    $changelogPayload = '{"app_info":{"latest_version":"1.2.3.4","changelog_html":"<h2>Version</h2>"},"changelog_page":1,"changelog_page_size":20,"changelog_total_entries":2}'
    Test-ActivePublicFrontend 42 -RequireChangelog
    $changelogPayload = '{"app_info":{"latest_version":"1.2.3.4","changelog_html":null},"changelog_page":1,"changelog_page_size":20,"changelog_total_entries":2}'
    $rejected = $false
    try { Test-ActivePublicFrontend 42 -RequireChangelog }
    catch { $rejected = $_.Exception.Message -eq 'Invalid active changelog catalog response.' }
    Assert-Condition $rejected 'An invalid changelog catalog passed public acceptance.'
    Write-Output 'Public acceptance verifies required catalog shapes and preserves legacy candidate compatibility.'
}

function Test-ReleaseReadinessScope {
    $Port = 19998
    $TaskName = 'LocalReadinessFixture'
    $TaskPath = '\ValidationOnly\'
    $state = @{ listening = $true; requests = [Collections.Generic.List[string]]::new(); payload = $null; unavailable = $false }
    function Get-ListenerId { if ($state.listening) { return 42 }; return 0 }
    function Assert-ReleaseProcess {}
    function Start-ScheduledTask { $state.listening = $true }
    function Invoke-WebRequest($Uri, [switch]$UseBasicParsing, $TimeoutSec) {
        Assert-Condition ($Uri -ceq "http://127.0.0.1:$Port/api/health") 'The liveness probe did not request /api/health.'
        return @{ Content = '{"status":"ok"}'; Headers = @{ 'X-ColorVision-Web-Release-Id' = 'fixture-release'; 'X-ColorVision-Web-Process-Id' = '42' } }
    }
    function Invoke-RestMethod([string]$Uri, [int]$TimeoutSec) {
        $state.requests.Add($Uri)
        if ($state.unavailable) { throw 'Readiness HTTP 503 fixture' }
        return $state.payload
    }

    $uploadReady = "http://127.0.0.1:$Port/api/ready"
    $publicReady = "${uploadReady}?scope=public"
    $state.payload = [pscustomobject]@{ ready = $true }
    Read-ReleaseStatus 'fixture-release' 42 -RequireReady
    Read-ReleaseStatus '' 42 -RequireReady -Legacy
    Assert-Condition ($state.requests.Count -eq 2 -and $state.requests[0] -ceq $uploadReady -and
        $state.requests[1] -ceq $uploadReady) 'Older packages and the legacy task must keep the unscoped readiness check.'

    $state.requests.Clear()
    $state.listening = $false
    $state.payload = [pscustomobject]@{ scope = 'public'; ready = $true }
    Assert-Condition ((Start-ReleaseTask 'fixture-release' -UsePublicReadiness) -eq 42) 'Public readiness could not approve the expected listener.'
    Assert-Condition ($state.requests.Count -eq 1 -and $state.requests[0] -ceq $publicReady) 'A public-ready package used an upload probe.'

    foreach ($payload in @('{"ready":true}', '{"scope":"upload","ready":true}', '{"scope":"public","ready":"true"}',
            '{"scope":true,"ready":true}', '{"scope":"public","ready":false}')) {
        $state.requests.Clear()
        $state.payload = $payload | ConvertFrom-Json
        $rejected = $false
        try { Read-ReleaseStatus 'fixture-release' 42 -RequireReady -UsePublicReadiness }
        catch { $rejected = $_.Exception.Message -like 'Web release*' }
        Assert-Condition ($rejected -and $state.requests.Count -eq 1 -and $state.requests[0] -ceq $publicReady) `
            "An invalid scoped readiness payload passed or fell back to the upload probe: $payload"
    }
    $state.requests.Clear()
    $state.unavailable = $true
    $rejected = $false
    try { Read-ReleaseStatus 'fixture-release' 42 -RequireReady -UsePublicReadiness }
    catch { $rejected = $_.Exception.Message -eq 'Readiness HTTP 503 fixture' }
    Assert-Condition ($rejected -and $state.requests.Count -eq 1 -and $state.requests[0] -ceq $publicReady) 'A public readiness 503 fell back to upload readiness.'
    Write-Output 'Release readiness selects the advertised scope and rejects missing scope, false readiness and HTTP 503.'
}

function Test-PluginPublicationRecoveryGuard($InstallerAst) {
    $PythonExe = if ($PythonExe) { $PythonExe } else { (Get-Command python -CommandType Application | Select-Object -First 1).Source }
    $Root = Join-Path $root 'publication-recovery'
    $DataDir = Join-Path $Root 'data'
    $releases = Join-Path $Root 'releases'
    $null = [IO.Directory]::CreateDirectory($DataDir)
    [IO.File]::WriteAllText((Join-Path $DataDir 'config.json'), '{}', $utf8)
    $database = Join-Path $DataDir 'marketplace.db'
    $changeState = @'
import sqlite3, sys
from contextlib import closing
with closing(sqlite3.connect(sys.argv[1])) as db, db:
    if sys.argv[2] != 'legacy':
        db.execute('CREATE TABLE IF NOT EXISTS plugin_publication_recovery (storage_key, plugin_id, owner, state, undo_json, transaction_id)')
        db.execute('DELETE FROM plugin_publication_recovery')
        db.execute('INSERT INTO plugin_publication_recovery VALUES (?, ?, ?, ?, ?, ?)', ('fixture', 'Plugin', 'worker', sys.argv[2], '[]', 'tx'))
'@
    function Set-FixtureRecoveryState([string]$State) {
        $null = Invoke-PythonChecked @('-I', '-S', '-c', $changeState, $database, $State)
    }
    Set-FixtureRecoveryState 'legacy'
    Assert-Condition (-not (Test-PendingPluginPublicationRecovery)) 'An old database without a recovery table was blocked.'
    foreach ($state in @('staging', 'committed', 'rolled_back')) {
        Set-FixtureRecoveryState $state
        $before = (Get-FileHash -LiteralPath $database).Hash
        Assert-Condition (-not (Test-PendingPluginPublicationRecovery)) "The $state row was treated as pending recovery."
        Assert-Condition ((Get-FileHash -LiteralPath $database).Hash -eq $before) 'The recovery probe changed SQLite state.'
    }

    $recoveryModule = 'Backend/services/plugin_publication_recovery.py'
    $requirementsHash = '1' * 64
    $manifests = @{
        'legacy-package' = @{ Id = 'legacy-package'; Commit = $null; RequirementsHash = $requirementsHash; Files = @{} }
        'current-package' = @{ Id = 'current-package'; Commit = $null; RequirementsHash = $requirementsHash; Files = @{ $recoveryModule = $requirementsHash } }
        'new-package' = @{ Id = 'new-package'; Commit = $null; RequirementsHash = $requirementsHash; Files = @{ $recoveryModule = $requirementsHash } }
    }
    foreach ($releaseId in @('current-package', 'new-package')) {
        $path = Join-Path (Join-Path $releases $releaseId) $recoveryModule
        Assert-Condition (-not (Test-PluginPublicationRecoverySupport $manifests[$releaseId])) 'A missing recovery module was accepted.'
        $null = [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($path))
        [IO.File]::WriteAllText($path, '# fixture', $utf8)
    }
    Set-FixtureRecoveryState 'pending'
    Assert-Condition (Test-PendingPluginPublicationRecovery) 'Pending filesystem recovery was missed.'
    $rejected = $false
    try { Assert-PluginPublicationRecoveryCompatibility $null $true }
    catch { $rejected = $_.Exception.Message -like 'Cannot activate the legacy Web task*' }
    Assert-Condition $rejected 'Pending recovery did not block the legacy task action.'

    $firstMainStatement = $InstallerAst.EndBlock.Statements | Where-Object {
        $_ -is [System.Management.Automation.Language.AssignmentStatementAst] -and $_.Left.Extent.Text -ceq '$total'
    }
    $runStatements = $InstallerAst.EndBlock.Statements | Where-Object {
        $_.Extent.StartLineNumber -ge $firstMainStatement.Extent.StartLineNumber -and
            $_ -isnot [System.Management.Automation.Language.IfStatementAst]
    }
    $installerDirectory = $PSScriptRoot
    $run = [scriptblock]::Create('$PSScriptRoot = $installerDirectory' + "`n" + ($runStatements.Extent.Text -join "`n"))
    $StageOnly = $false
    $LegacyTakeover = $false
    $DocsDir = $null
    $HistoryPath = $null
    $TaskName = 'LocalRecoveryFixture'
    $TaskPath = '\ValidationOnly\'
    $ZipPath = Join-Path $Root 'fixture.zip'
    $Sha256 = $requirementsHash

    function Read-ActiveRelease { return $fixture.active }
    function Read-Release([string]$Directory) { return $manifests[(Split-Path -Leaf $Directory)] }
    function Assert-InstalledFiles {}
    function Install-ReleaseFiles { return $manifests['new-package'] }
    function Prepare-Dependencies {}
    function Test-CandidatePackage {}
    function Get-ScheduledTask { return @{ State = 'Running' } }
    function Get-ListenerId { return 42 }
    function Assert-ReleaseProcess {}
    function Get-DatabaseSchema { return '31' }
    function Assert-CompatibleSchema {}
    function Get-CandidatePublicCatalogs($Manifest, [string]$Mode = 'probe') {
        $fixture.events.Add("catalog:$Mode")
        if ($scenario -in @('android-prepare', 'android-prep-error', 'changelog-prepare', 'changelog-prep-error',
                'overview-prepare', 'overview-prep-error', 'overview-ready')) {
            $failed = $scenario.EndsWith('-error') -and $Mode -eq 'prepare'
            $metadataReady = $Mode -ne 'probe' -and -not $failed
            $fixtureStatus = @{ supported = $true; tools_supported = $true; plugin_catalog_supported = $true;
                plugin_requirements_supported = $true; ready = -not $failed; can_prepare = $true;
                plugin_requirements_deferred = $false; public_catalogs_prepared = $Mode -ne 'probe';
                public_readiness_supported = $true; error = if ($failed) { 'Release source file is offline' } }
            if ($scenario.StartsWith('android-')) { $fixtureStatus.android_ready = $metadataReady }
            elseif ($scenario.StartsWith('changelog-')) { $fixtureStatus.changelog_ready = $metadataReady }
            else { $fixtureStatus.home_overview_ready = $metadataReady -or $scenario -eq 'overview-ready' }
            return [pscustomobject]$fixtureStatus
        }
        return [pscustomobject]@{ supported = $true; tools_supported = $true; plugin_catalog_supported = $true;
            plugin_requirements_supported = $true; ready = $true; can_prepare = $true;
            plugin_requirements_deferred = $false; public_catalogs_prepared = $true;
            public_readiness_supported = $Manifest.Id -ne 'legacy-package' }
    }
    function Stop-ReleaseTask([string]$ReleaseId) {
        $fixture.events.Add("stop:$ReleaseId")
        if ($scenario -eq 'late-pending' -or ($scenario -eq 'auto-late-pending' -and $ReleaseId -eq 'new-package')) {
            Set-FixtureRecoveryState 'pending'
        }
    }
    function Set-ActiveRelease($Pointer) {
        $fixture.events.Add("pointer:$($Pointer.releaseId)")
        $fixture.active = $Pointer
    }
    function Start-ReleaseTask([string]$ReleaseId, [switch]$UsePublicReadiness, [switch]$RequireAndroid, [switch]$RequireChangelog) {
        $fixture.events.Add("start:$ReleaseId")
        Assert-Condition ($UsePublicReadiness.IsPresent -eq ($ReleaseId -ne 'legacy-package')) "Readiness used the wrong scope for $ReleaseId."
        Assert-Condition ($RequireAndroid.IsPresent -eq ($scenario -eq 'android-prepare')) "Android acceptance used the wrong capability for $ReleaseId."
        Assert-Condition ($RequireChangelog.IsPresent -eq ($scenario -eq 'changelog-prepare')) "Changelog acceptance used the wrong capability for $ReleaseId."
        if ($scenario -eq 'legacy-fallback' -and $ReleaseId -eq 'new-package') { throw 'Candidate acceptance failed.' }
        if ($scenario -in @('auto-fallback', 'auto-late-pending')) {
            if ($scenario -eq 'auto-fallback') { Set-FixtureRecoveryState 'pending' }
            throw 'Candidate acceptance failed.'
        }
        return 43
    }

    foreach ($scenario in @('preexisting', 'late-pending', 'auto-fallback', 'auto-late-pending', 'legacy-fallback', 'capable-pending', 'capable-clean',
            'android-prepare', 'android-prep-error', 'changelog-prepare', 'changelog-prep-error',
            'overview-prepare', 'overview-prep-error', 'overview-ready')) {
        $Rollback = $scenario -in @('preexisting', 'late-pending')
        $startRelease = if ($scenario -in @('auto-fallback', 'auto-late-pending', 'legacy-fallback')) { 'legacy-package' } else { 'current-package' }
        $fixture = @{ active = @{ releaseId = $startRelease; previousReleaseId = 'legacy-package'; backendRequirementsSha256 = $requirementsHash };
            events = [Collections.Generic.List[string]]::new() }
        Set-FixtureRecoveryState $(if ($scenario -in @('preexisting', 'capable-pending')) { 'pending' } else { 'committed' })
        $result = & $run | ConvertFrom-Json
        switch ($scenario) {
            'preexisting' {
                Assert-Condition ($result.error -like 'Cannot activate Web release legacy-package*' -and $fixture.events.Count -eq 0) "Rollback did not reject pending recovery before stopping the current package. Error: $($result.error) Events: $($fixture.events -join ', ')"
            }
            'late-pending' {
                Assert-Condition ($result.error -like 'Cannot activate Web release legacy-package*' -and $result.recovery -contains 'previous_release_verified' -and
                    $fixture.events -notcontains 'pointer:legacy-package' -and $fixture.events -contains 'start:current-package') 'Rollback missed pending recovery recorded during shutdown.'
            }
            { $_ -in @('auto-fallback', 'auto-late-pending') } {
                Assert-Condition ($result.recovery_error -like 'Cannot activate Web release legacy-package*' -and
                    $fixture.active.releaseId -eq 'new-package' -and $fixture.events -notcontains 'start:legacy-package') 'Automatic fallback started an older runtime with pending recovery.'
                Assert-Condition (($fixture.events -contains 'stop:new-package') -eq ($scenario -eq 'auto-late-pending')) 'Automatic fallback stopped a release after detecting pending recovery.'
            }
            'legacy-fallback' {
                Assert-Condition ($result.recovery -contains 'previous_release_verified' -and
                    $fixture.events -contains 'start:legacy-package' -and $fixture.active.releaseId -eq 'legacy-package') 'Automatic fallback did not verify a compatible older release with upload readiness.'
            }
            'capable-pending' {
                Assert-Condition ($result.status -eq 'success' -and $fixture.events -notcontains 'catalog:prepare-plugin-data' -and
                    $fixture.events -notcontains 'catalog:prepare' -and $fixture.events -contains 'start:new-package') 'Pending recovery did not defer artifact preparation to the capable candidate.'
            }
            'capable-clean' {
                Assert-Condition ($result.status -eq 'success' -and $fixture.events.IndexOf('stop:current-package') -ge 0 -and
                    $fixture.events.IndexOf('catalog:prepare-plugin-data') -gt $fixture.events.IndexOf('stop:current-package')) 'Plugin data preparation raced a recovery-capable outgoing runtime.'
            }
            { $_ -in @('android-prepare', 'changelog-prepare', 'overview-prepare') } {
                Assert-Condition ($result.status -eq 'success' -and $fixture.events.IndexOf('catalog:prepare') -ge 0 -and
                    $fixture.events.IndexOf('catalog:prepare') -lt $fixture.events.IndexOf('stop:current-package')) `
                    'Preparing missing release metadata stopped the outgoing service too early.'
                if ($scenario -eq 'changelog-prepare') {
                    $verify = $fixture.events.IndexOf('catalog:verify-legacy-changelog')
                    Assert-Condition ($verify -gt $fixture.events.IndexOf('stop:current-package') -and
                        $verify -lt $fixture.events.IndexOf('start:new-package')) 'Changelog was not reconciled after the legacy writer stopped.'
                }
            }
            { $_ -in @('android-prep-error', 'changelog-prep-error', 'overview-prep-error') } {
                Assert-Condition ($result.status -eq 'failed' -and $result.error -like '*Release source file is offline*' -and
                    $fixture.events -notcontains 'stop:current-package' -and $fixture.active.releaseId -eq 'current-package') `
                    'Unavailable release metadata interrupted the active release.'
            }
            'overview-ready' {
                Assert-Condition ($result.status -eq 'success' -and $fixture.events -notcontains 'catalog:prepare') `
                    'A legacy home overview was rescanned despite a committed snapshot.'
            }
        }
    }
    Write-Output 'Plugin recovery guard preserves old SQLite support, rechecks at cutover, and blocks unsupported rollback.'
}

function Test-StagedPluginRequirementPreparation([string]$StageRoot, [string]$ReleaseId, [string]$PackagePython) {
    $PythonExe = $PackagePython
    $releases = Join-Path $StageRoot 'releases'
    $dependencies = Join-Path $StageRoot 'dependencies'
    $source = Join-Path (Join-Path $releases $ReleaseId) 'Backend'
    if (-not (Test-Path -LiteralPath (Join-Path $source 'services\plugin_package_requirements.py'))) { return }
    $manifestFile = Join-Path (Join-Path $releases $ReleaseId) 'manifest.json'
    $manifest = Get-Content -LiteralPath $manifestFile -Raw | ConvertFrom-Json
    $candidate = @{ Id = $ReleaseId; RequirementsHash = $manifest.backendRequirementsSha256 }
    $DataDir = Join-Path $root 'plugin-requirements-data'
    $null = New-Item -ItemType Directory -Path $DataDir
    $fixture = @'
import json, sys
from contextlib import closing
from pathlib import Path
from zipfile import ZipFile

sys.path[:0] = sys.argv[1:3]
from db.schema_version import CURRENT_SCHEMA_VERSION
from db_cache import CacheManager
from services.plugin_index import refresh_plugin_index

data = Path(sys.argv[3])
storage = data / 'artifacts'
plugin = storage / 'Plugins' / 'InstallFixture'
history = storage / 'History' / 'Plugins' / 'InstallFixture'
plugin.mkdir(parents=True)
history.mkdir(parents=True)
(data / 'config.json').write_text(json.dumps({'storage_path': str(storage)}), encoding='utf-8')
(plugin / 'LATEST_RELEASE').write_text('1.0.1', encoding='utf-8')
(plugin / 'manifest.json').write_text(json.dumps({'requires': '1.4.18.0'}), encoding='utf-8')
with ZipFile(history / 'InstallFixture-1.0.0.cvxp', 'w') as package:
    package.writestr('manifest.json', json.dumps({'RequiresVersion': '1.4.17.0'}))
cache = CacheManager(data / 'marketplace.db')
cache.init_db()
refresh_plugin_index(cache, storage, 'InstallFixture')
with closing(cache.get_db()) as db, db:
    db.execute('DROP TABLE plugin_package_requirements')
print(CURRENT_SCHEMA_VERSION)
'@
    $dependencyPath = Join-Path $dependencies $candidate.RequirementsHash
    $schema = Invoke-PythonChecked @('-I', '-S', '-B', '-c', $fixture, $source, $dependencyPath, $DataDir)
    $probe = Get-CandidatePublicCatalogs $candidate
    Assert-Condition $probe.plugin_requirements_supported 'The candidate did not advertise plugin metadata preparation.'
    $wrongSchema = ([int]$schema - 1).ToString()
    $rejected = Get-CandidatePublicCatalogs $candidate -Mode 'prepare-plugin-data' -BackupSchema $wrongSchema
    Assert-Condition (-not $rejected.ready -and $rejected.error -like '*verified backup schema*') 'Preparation accepted the wrong backup schema.'
    $checkTable = @'
import sqlite3, sys
with sqlite3.connect(sys.argv[1]) as db:
    print(db.execute("SELECT COUNT(*) FROM sqlite_schema WHERE name = 'plugin_package_requirements'").fetchone()[0])
'@
    $database = Join-Path $DataDir 'marketplace.db'
    $tableCount = Invoke-PythonChecked @('-I', '-S', '-c', $checkTable, $database)
    Assert-Condition ($tableCount -eq '0') 'Catalog inspection or a rejected schema guard changed the shared fixture.'
    $setVersion = @'
import sqlite3, sys
with sqlite3.connect(sys.argv[1]) as db:
    db.execute("UPDATE schema_version SET value = ? WHERE key = 'version'", (int(sys.argv[2]),))
'@
    $null = Invoke-PythonChecked @('-I', '-S', '-c', $setVersion, $database, $wrongSchema)
    $deferred = Get-CandidatePublicCatalogs $candidate -Mode 'prepare-plugin-data' -BackupSchema $wrongSchema
    Assert-Condition ($deferred.ready -and $deferred.plugin_requirements_deferred) 'Preparation blocked a forward schema migration.'
    $tableCount = Invoke-PythonChecked @('-I', '-S', '-c', $checkTable, $database)
    Assert-Condition ($tableCount -eq '0') 'Deferred preparation changed the shared fixture.'
    $null = Invoke-PythonChecked @('-I', '-S', '-c', $setVersion, $database, $schema)

    $storagePath = Join-Path $DataDir 'artifacts'
    $storageItem = Get-Item -LiteralPath $storagePath
    Assert-Condition ($storageItem.FullName -eq [IO.Path]::GetFullPath($storagePath) -and
        -not ($storageItem.Attributes -band [IO.FileAttributes]::ReparsePoint)) 'Unexpected plugin artifact fixture.'
    Rename-Item -LiteralPath $storageItem.FullName -NewName 'artifacts-offline'
    try {
        $pending = Get-CandidatePublicCatalogs $candidate -Mode 'prepare-plugin-data' -BackupSchema $schema
        Assert-Condition (-not $pending.ready -and $pending.error) 'Unavailable artifact storage passed preparation.'
    } finally { Rename-Item -LiteralPath (Join-Path $DataDir 'artifacts-offline') -NewName 'artifacts' }

    $prepared = Get-CandidatePublicCatalogs $candidate -Mode 'prepare-plugin-data' -BackupSchema $schema
    Assert-Condition $prepared.ready 'The legacy plugin data was not recovered.'
    $readPreparation = @'
import sqlite3, sys
with sqlite3.connect(sys.argv[1]) as db:
    print(db.execute("SELECT requires_text FROM plugin_package_requirements WHERE relative_path = ?",
                     ('History/Plugins/InstallFixture/InstallFixture-1.0.0.cvxp',)).fetchone()[0])
'@
    $requirement = Invoke-PythonChecked @('-I', '-S', '-c', $readPreparation, $database)
    Assert-Condition ($requirement -eq '1.4.17.0') 'The prepared metadata does not describe the indexed archive.'
    if ($probe.plugin_catalog_supported) {
        $verified = Get-CandidatePublicCatalogs $candidate
        Assert-Condition $verified.checks.plugins.ready 'Plugin preparation did not leave a verified inventory.'
    }
    $repeated = Get-CandidatePublicCatalogs $candidate -Mode 'prepare-plugin-data' -BackupSchema $schema
    Assert-Condition ($repeated.ready -and $repeated.plugin_requirements_backfilled -eq 0) 'Prepared requirements were processed again.'
    $DataDir = Join-Path $root 'empty-requirements-data'
    $testStorage = Join-Path $DataDir 'artifacts'
    $null = New-Item -ItemType Directory -Path $testStorage
    [IO.File]::WriteAllText((Join-Path $DataDir 'config.json'), (@{ storage_path = $testStorage } | ConvertTo-Json), $utf8)
    $emptyDatabase = Join-Path $DataDir 'marketplace.db'
    $null = Invoke-PythonChecked @('-I', '-S', '-c', 'import sqlite3,sys; sqlite3.connect(sys.argv[1]).close()', $emptyDatabase)
    $fresh = Get-CandidatePublicCatalogs $candidate -Mode 'prepare-plugin-data' -BackupSchema 'unknown' -FreshTarget
    $tableCount = Invoke-PythonChecked @('-I', '-S', '-c', $checkTable, $emptyDatabase)
    if ($probe.plugin_catalog_supported) {
        Assert-Condition ($fresh.ready -and $fresh.public_catalogs_prepared -and $tableCount -eq '1') 'Fresh target public catalogs were not initialized.'
    } else {
        Assert-Condition ($fresh.ready -and $tableCount -eq '0') 'Preparation changed an empty target for a legacy candidate.'
    }
    if ($probe.PSObject.Properties['home_overview_ready']) {
        $overview = Get-CandidatePublicCatalogs $candidate
        Assert-Condition ($overview.ready -and $overview.home_overview_ready) 'A fresh target lacks its committed legacy home overview.'
    }
    if ($probe.PSObject.Properties['changelog_ready']) {
        # Model a direct write by the outgoing runtime after preparation.
        $lateChangelog = "## [2.0.0] 2026.12.01`n`n- Late legacy publication"
        [IO.File]::WriteAllText((Join-Path $testStorage 'CHANGELOG.md'), $lateChangelog, $utf8)
        $reconciled = Get-CandidatePublicCatalogs $candidate -Mode 'verify-legacy-changelog'
        Assert-Condition ($reconciled.ready -and $reconciled.changelog_ready) 'Legacy changelog verification did not commit.'
        $readChangelog = @'
import sqlite3, sys
with sqlite3.connect(sys.argv[1]) as db:
    print(db.execute("SELECT markdown FROM app_changelog_snapshot WHERE id = 1").fetchone()[0])
'@
        $markdown = Invoke-PythonChecked @('-I', '-S', '-c', $readChangelog, $emptyDatabase)
        Assert-Condition ($markdown.Contains('- Late legacy publication')) 'A late legacy changelog write was missed.'
        Write-Output 'Late changelog writes are reconciled using the candidate package before activation.'
    }
    if ($probe.PSObject.Properties['checks'] -and $probe.checks.PSObject.Properties['cvwindowsservice']) {
        $cvwsDirectory = Join-Path $testStorage 'Tool/CVWindowsService'
        $null = New-Item -ItemType Directory -Path $cvwsDirectory -Force
        [IO.File]::WriteAllText((Join-Path $cvwsDirectory 'LATEST_RELEASE'), '2.0.0.9', $utf8)
        [IO.File]::WriteAllText((Join-Path $cvwsDirectory 'CVWindowsService[2.0.0.9]-9.zip'), 'Late service package', $utf8)
        $reconciled = Get-CandidatePublicCatalogs $candidate -Mode 'verify-legacy-cvws'
        Assert-Condition $reconciled.ready 'Legacy CVWindowsService verification did not commit.'
        $readCvws = @'
import sqlite3, sys
with sqlite3.connect(sys.argv[1]) as db:
    print(db.execute("SELECT latest_version FROM cvws_catalog_state").fetchone()[0])
    print(db.execute("SELECT file_name FROM cvws_package_index").fetchone()[0])
'@
        $snapshot = Invoke-PythonChecked @('-I', '-S', '-c', $readCvws, $emptyDatabase)
        Assert-Condition ($snapshot.Contains('2.0.0.9') -and $snapshot.Contains('CVWindowsService[2.0.0.9]-9.zip')) 'A late CVWindowsService write was missed.'
        Write-Output 'Late CVWindowsService files are reconciled using the candidate package before activation.'
    }
    Write-Output 'Legacy plugin requirement preparation preserves schema guards and retries unavailable artifacts.'
}

function Test-PackagePreflight([string]$ArchivePath, [string]$PythonPath) {
    $ArchivePath = (Resolve-Path -LiteralPath $ArchivePath).ProviderPath
    $PythonPath = (Resolve-Path -LiteralPath $PythonPath).ProviderPath
    $broken = Join-Path $root 'missing-preload.zip'
    $rewrite = @'
import json, re, sys
from zipfile import ZIP_DEFLATED, ZipFile

with ZipFile(sys.argv[1]) as candidate:
    prefix = 'Frontend/dist'
    index = candidate.read(f'{prefix}/index.html')
    home_path = f'{prefix}/route-entries/home.html'
    home = candidate.read(home_path) if home_path in candidate.namelist() else index
    preload = rb'<link\b[^>]*\brel="modulepreload"[^>]*\bhref="(/assets/[^"]+)"'
    shared = set(re.findall(preload, index))
    references = re.findall(preload, home)
    removed = next((path for path in references if path not in shared), references[0])
    asset = prefix + removed.decode('ascii')
    excluded = {asset, asset + '.br', asset + '.gz'}
    manifest = json.loads(candidate.read('manifest.json'))
    manifest['files'] = [file for file in manifest['files'] if file['path'] not in excluded]
    with ZipFile(sys.argv[2], 'w', compression=ZIP_DEFLATED) as broken:
        for name in candidate.namelist():
            if name not in excluded and name != 'manifest.json':
                broken.writestr(name, candidate.read(name))
        broken.writestr('manifest.json', json.dumps(manifest))
    print(removed.decode('ascii'))
'@
    $rewriteScript = Join-Path $root 'missing-preload.py'
    [IO.File]::WriteAllText($rewriteScript, $rewrite, $utf8)
    $removed = & $PythonPath -I -S $rewriteScript $ArchivePath $broken
    Assert-Condition ($LASTEXITCODE -eq 0) 'Could not prepare the missing preloaded asset fixture.'

    $options = @(
        '-NoProfile', '-NonInteractive', '-File', $installer, '-StageOnly', '-TaskName', 'LocalValidationOnly',
        '-TaskPath', '\ValidationOnly\', '-Port', '19999', '-PythonExe', $PythonPath
    )
    $windowsPowerShell = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    $stageRoot = Join-Path $root 'working'
    $accepted = & $windowsPowerShell @options -Root $stageRoot -ZipPath $ArchivePath -Sha256 (Get-FileHash -LiteralPath $ArchivePath).Hash
    $exitCode = $LASTEXITCODE
    $stage = $accepted | ConvertFrom-Json
    Assert-Condition ($exitCode -eq 0 -and $stage.status -eq 'staged') 'The original Web package failed StageOnly.'
    Assert-Condition (-not (Test-Path -LiteralPath (Join-Path $stageRoot 'data'))) 'StageOnly initialized the target data directory.'

    $rejected = & $windowsPowerShell @options -Root (Join-Path $root 'broken') -ZipPath $broken -Sha256 (Get-FileHash -LiteralPath $broken).Hash
    $status = $rejected | ConvertFrom-Json
    Assert-Condition (($LASTEXITCODE -eq 1) -and ($status.status -eq 'failed') -and
        ($status.error -eq "Candidate package preflight failed: Invalid script asset $removed (HTTP 404)")) 'StageOnly did not reject the missing preloaded asset during the frontend check.'
    Assert-Condition (-not (Test-Path -LiteralPath (Join-Path $root 'broken\active.json'))) 'The bad Web package became active.'
    Write-Output 'Verified package staged and a missing preloaded asset was rejected before activation.'
    Test-StagedPluginRequirementPreparation $stageRoot $stage.release_id $PythonPath
}

$utf8 = New-Object Text.UTF8Encoding($false, $true)
$root = Join-Path ([IO.Path]::GetTempPath()) ('cv-web-installer-' + [Guid]::NewGuid().ToString('N'))
$incoming = Join-Path $root 'incoming'
$current = Join-Path $root 'Install-WebPackage.ps1'
$updater = Join-Path $PSScriptRoot 'Update-WebPackageInstaller.ps1'
$oldScript = 'Write-Output "old installer"'
$newScript = 'Write-Output "new installer"'
$null = New-Item -Path $incoming -ItemType Directory -Force
try {
    [IO.File]::WriteAllText($current, $oldScript, $utf8)
    $path = New-StagedInstaller $newScript
    $newHash = (Get-FileHash -LiteralPath $path).Hash
    $rejected = $false
    try { & $updater -Root $root -StagedPath $path -Sha256 ('0' * 64) | Out-Null }
    catch { $rejected = $_.Exception.Message -like '*SHA-256 does not match*' }
    Assert-Condition $rejected 'The installer update accepted an incorrect SHA-256.'
    Assert-Condition (([IO.File]::ReadAllText($current)) -eq $oldScript) 'A rejected update changed the current installer.'

    $upgrade = & $updater -Root $root -StagedPath $path -Sha256 $newHash
    Assert-Condition ($upgrade.status -eq 'updated') 'The installer update did not replace the old installer.'
    Assert-Condition (([IO.File]::ReadAllText($upgrade.backupPath)) -eq $oldScript) 'The installer update did not preserve the old installer.'
    $repeat = & $updater -Root $root -StagedPath (New-StagedInstaller $newScript) -Sha256 $newHash
    Assert-Condition ($repeat.status -eq 'already_current') 'An identical installer update was not idempotent.'
    $oldHash = (Get-FileHash -LiteralPath $upgrade.backupPath).Hash
    $null = & $updater -Root $root -StagedPath (New-StagedInstaller $oldScript) -Sha256 $oldHash
    $repeat = & $updater -Root $root -StagedPath (New-StagedInstaller $newScript) -Sha256 $newHash
    Assert-Condition ($repeat.status -eq 'updated') 'The installer update failed when its previous backup already existed.'

    $tokens = $null
    $parseErrors = $null
    $installer = Join-Path $PSScriptRoot 'Install-WebPackage.ps1'
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($installer, [ref]$tokens, [ref]$parseErrors)
    Assert-Condition ($parseErrors.Count -eq 0) 'The Web installer failed to parse.'
    $functions = $ast.FindAll({ param($node)
        $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and
            $node.Name -in @('Assert-PlainItem', 'Assert-SafePart', 'Assert-ReleaseId', 'Assert-PackagePath', 'Read-PackageManifest',
                'Initialize-ColorVisionWebTcpListenerLookup', 'Get-ListenerId', 'Get-LegacyTaskAction', 'Test-ActivePublicFrontend',
                'Read-ReleaseStatus', 'Start-ReleaseTask',
                'Test-ReleaseTaskStopped', 'Get-StoppingReleaseListener', 'Stop-ReleaseTask', 'Invoke-PythonChecked', 'Get-CandidatePublicCatalogs',
                'Test-PendingPluginPublicationRecovery', 'Test-PluginPublicationRecoverySupport', 'Assert-PluginPublicationRecoveryCompatibility',
                'Invoke-CandidatePluginDataPreparation')
    }, $false)
    foreach ($function in $functions) { . ([scriptblock]::Create($function.Extent.Text)) }

    $digest = '1' * 64
    $document = @{
        schemaVersion = 1
        releaseId = 'previous-release'
        commit = 'a' * 40
        backendRequirementsSha256 = $digest
        files = @('Backend/app.py', 'Backend/requirements.txt', 'Frontend/dist/index.html') | ForEach-Object { @{ path = $_; sha256 = $digest } }
    }
    $legacy = Read-TestManifest $document
    Assert-Condition ($legacy.Commit -eq ('a' * 40)) 'The installer no longer accepts a legacy Git package.'

    $document.Remove('commit')
    $document.schemaVersion = 2
    $document.sourceKind = 'directory'
    $document.sourceSha256 = $digest
    $document.releaseId = 'snapshot-' + ('1' * 16) + '-' + ('2' * 16)
    $snapshot = Read-TestManifest $document
    Assert-Condition (($snapshot.Id -eq $document.releaseId) -and ($null -eq $snapshot.Commit)) 'The installer rejected or misidentified a directory package.'

    $document.sourceSha256 = '3' * 64
    $rejected = $false
    try { Read-TestManifest $document | Out-Null }
    catch { $rejected = $_.Exception.Message -eq 'Invalid source snapshot metadata.' }
    Assert-Condition $rejected 'The installer accepted mismatched source snapshot metadata.'
    Write-Output 'Web installer update and v1/v2 manifest compatibility passed.'
    Test-ListenerOwnership
    foreach ($scenario in @('orphan', 'natural', 'running', 'reused', 'changed', 'unknown')) { Test-ReleaseListenerShutdown $scenario }
    Write-Output 'Managed listener shutdown verifies orphan, natural exit, active fallback, ownership changes and unknown task state.'
    Test-LegacyTaskAction
    Test-PublicFrontendAcceptance
    Test-ReleaseReadinessScope
    Import-Module (Join-Path $PSScriptRoot 'NativeProcess.psm1') -Force
    Test-PluginPublicationRecoveryGuard $ast
    if ($PackagePath) {
        Test-PackagePreflight $PackagePath $PythonExe
    }
} finally {
    $testRoot = Get-Item -LiteralPath $root -Force
    if ($testRoot.FullName -ne [IO.Path]::GetFullPath($root) -or
        $testRoot.Name -notmatch '^cv-web-installer-[0-9a-f]{32}\z' -or
        ($testRoot.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'Refusing to remove an unexpected installer test directory.'
    }
    Remove-Item -LiteralPath $testRoot.FullName -Recurse -Force
}
