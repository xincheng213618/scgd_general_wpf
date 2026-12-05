# Benchmark the installed MVS Bayer converter without opening a camera.
[CmdletBinding(SupportsShouldProcess)]
param(
    [string]$SdkDirectory = "${env:CommonProgramFiles(x86)}\MVS\Runtime\Win64_x64",
    [string]$Program,
    [string]$Raw,
    [ValidateRange(0, 128)][int[]]$ThreadCounts = @(0, 8, 16),
    [ValidateRange(3, 9)][int]$Passes = 3,
    [string]$ReportDirectory = (Join-Path ([IO.Path]::GetTempPath()) ('HikQ2Timing-' + [guid]::NewGuid().ToString('N'))),
    [switch]$Apply
)
$ErrorActionPreference = 'Stop'
$sdk = (Resolve-Path -LiteralPath $SdkDirectory).ProviderPath
if (!$Program) {
    $Program = Join-Path $PSScriptRoot 'HikBayerCompare.exe'
    if (!(Test-Path -LiteralPath $Program -PathType Leaf)) { $Program = Join-Path $PSScriptRoot '../../artifacts/HikBayerCompare/HikBayerCompare.exe' }
}
$exe = (Resolve-Path -LiteralPath $Program).ProviderPath
if ($Raw) {
    $Raw = (Resolve-Path -LiteralPath $Raw).ProviderPath
    if ((Get-Item -LiteralPath $Raw).Length -ne (9568L * 6380 * 2)) {
        throw 'Expected a headerless 9568 x 6380 BayerRG16 frame.'
    }
}
$ini = Join-Path $sdk 'CommonParameters.ini'
$original = [IO.File]::ReadAllBytes($ini)
# Match ASCII key/value bytes without transcoding vendor comments or changing line endings.
$encoding = [Text.Encoding]::GetEncoding(28591)
$config = $encoding.GetString($original)
$sections = [regex]::Matches($config, '(?ims)^[ \t]*\[IMG_PROCESSING\][^\r\n]*\r?\n(?<body>.*?)(?=^[ \t]*\[|\z)')
if ($sections.Count -ne 1) { throw 'Expected one [IMG_PROCESSING] section in CommonParameters.ini.' }
$body = $sections[0].Groups['body']
$keys = [regex]::Matches($body.Value, '(?im)^[ \t]*BayerCvtThreadNum[ \t]*=[ \t]*(?<count>\d+)[ \t]*(?:[;#][^\r\n]*)?\r?$')
if ($keys.Count -ne 1) { throw 'Expected one numeric BayerCvtThreadNum in [IMG_PROCESSING].' }
$value = $keys[0].Groups['count']
$valueOffset = $body.Index + $value.Index
$baseline = [int]$value.Value
$counts = @((@($baseline) + $ThreadCounts) | Select-Object -Unique)
$report = [IO.Directory]::CreateDirectory($ReportDirectory).FullName
$tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
$privateSdk = Join-Path $tempRoot ('HikQ2Sdk-' + [guid]::NewGuid().ToString('N'))
$trialIni = Join-Path $privateSdk 'CommonParameters.ini'

function Write-ThreadConfig([string]$Path, [int]$Count) {
    $edited = $config.Remove($valueOffset, $value.Length).Insert($valueOffset, $Count.ToString())
    [IO.File]::WriteAllBytes($Path, $encoding.GetBytes($edited))
}

function Measure-Conversion([int]$Count, [string]$InputFrame, [string]$Trial) {
    # Exit 2 is an expected pixel mismatch, even in a caller's strict PowerShell 7 session.
    $PSNativeCommandUseErrorActionPreference = $false
    Write-ThreadConfig $trialIni $Count
    $dir = Join-Path $report ($Trial + '-' + [guid]::NewGuid().ToString('N').Substring(0, 8))
    $arguments = @('--benchmark-quality2', '--sdk-dir', $privateSdk, '--log-dir', $dir)
    if ($InputFrame) { $arguments += @('--raw', $InputFrame) }
    & $exe @arguments | Out-Host
    if ($LASTEXITCODE -eq 2 -and $Count -ne $baseline) {
        Write-Host "Skipping unstable Q2 output for thread count $Count. See $dir"
        return [pscustomobject]@{ Threads = $Count; MedianMs = $null; Hash = $null }
    }
    if ($LASTEXITCODE -ne 0) { throw "Q2 benchmark failed ($LASTEXITCODE). See $dir" }
    $logs = @(Get-ChildItem -LiteralPath $dir -File -Filter '*.log')
    if ($logs.Count -ne 1) { throw "Expected one benchmark log in $dir" }
    $log = [IO.File]::ReadAllText($logs[0].FullName)
    $timing = [regex]::Match($log, '(?m)^Q2Timing MedianMs=([\d.]+) BgrSha256=([a-fA-F0-9]{64})\s*$')
    if (!$timing.Success -or $log -notmatch '(?m)^Status=ok\s*$') { throw "Incomplete benchmark in $dir" }
    [pscustomobject]@{
        Threads = $Count
        MedianMs = [double]::Parse($timing.Groups[1].Value, [Globalization.CultureInfo]::InvariantCulture)
        Hash = $timing.Groups[2].Value.ToLowerInvariant()
    }
}

function Get-Median([double[]]$Values) {
    $sorted = @($Values | Sort-Object)
    ($sorted[[int][math]::Floor(($sorted.Count - 1) / 2)] + $sorted[[int][math]::Floor($sorted.Count / 2)]) / 2
}

try {
    $null = [IO.Directory]::CreateDirectory($privateSdk)
    foreach ($file in Get-ChildItem -LiteralPath $sdk -File) {
        [IO.File]::Copy($file.FullName, (Join-Path $privateSdk $file.Name))
    }
    $trials = @(for ($pass = 0; $pass -lt $Passes; $pass++) {
        # Rotate which processor count gets the coldest/earliest slot.
        for ($slot = 0; $slot -lt $counts.Count; $slot++) {
            $count = $counts[($slot + $pass) % $counts.Count]
            $trial = Measure-Conversion $count $Raw "pass$pass-t$count"
            $trial | Add-Member -NotePropertyName Pass -NotePropertyValue $pass -PassThru
        }
    })
    $reference = @($trials | Where-Object Threads -eq $baseline)
    if (@($reference.Hash | Select-Object -Unique).Count -ne 1) { throw 'Baseline Q2 pixels varied between runs.' }
    $summary = @(foreach ($count in $counts) {
        $runs = @($trials | Where-Object Threads -eq $count | Sort-Object Pass)
        $ratios = @(for ($i = 0; $i -lt $Passes; $i++) {
            if ($null -ne $runs[$i].MedianMs) { $runs[$i].MedianMs / $reference[$i].MedianMs }
        })
        $complete = $ratios.Count -eq $Passes
        [pscustomobject]@{
            Threads = $count
            MedianMs = if ($complete) { Get-Median $runs.MedianMs }
            PairedGainPercent = if ($complete) { 100 * (1 - (Get-Median $ratios)) }
            FasterPasses = @($ratios | Where-Object { $_ -lt 1 }).Count
            Exact = @($runs | Where-Object Hash -ne $reference[0].Hash).Count -eq 0
        }
    })
    $summary | Format-Table -AutoSize | Out-Host
    $best = $baseline
    $guardHash = $null
    $synthetic = @{}
    foreach ($option in $summary | Where-Object { $_.Exact -and $_.Threads -ne $baseline -and $_.PairedGainPercent -ge 5 -and $_.FasterPasses -gt ($Passes / 2) } | Sort-Object PairedGainPercent -Descending) {
        if ($Raw) {
            # Exercise low bits, sharp colour edges, clipping and full-range random values too.
            if (!$guardHash) {
                $guardHash = (Measure-Conversion $baseline '' "synthetic-baseline").Hash
                $synthetic[[string]$baseline] = $guardHash
            }
            $candidateHash = (Measure-Conversion $option.Threads '' "synthetic-t$($option.Threads)").Hash
            $synthetic[[string]$option.Threads] = $candidateHash
            if ($candidateHash -ne $guardHash) {
                Write-Host "Skipping thread count $($option.Threads): synthetic Q2 output differs."
                continue
            }
        }
        $best = $option.Threads
        break
    }
    [pscustomobject]@{ SdkDirectory = $sdk; Raw = $Raw; Baseline = $baseline; Selected = $best; Trials = $trials; Summary = $summary; SyntheticBgrSha256 = $synthetic } |
        ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $report 'results.json') -Encoding utf8 -WhatIf:$false
    Write-Host "Selected BayerCvtThreadNum=$best (baseline $baseline). Report: $report"
    if ($Apply -and $best -ne $baseline -and $PSCmdlet.ShouldProcess($ini, "Set BayerCvtThreadNum=$best for applications using this SDK after restart")) {
        $stage = Join-Path $sdk ("CommonParameters.$([guid]::NewGuid().ToString('N')).tmp")
        $backup = "$ini.$([guid]::NewGuid().ToString('N')).bak"
        # Serialize concurrent tuners for this runtime. The OS releases the lock if the process exits.
        $lock = [IO.FileStream]::new("$ini.hikq2.lock", [IO.FileMode]::CreateNew, [IO.FileAccess]::ReadWrite,
            [IO.FileShare]::None, 1, [IO.FileOptions]::DeleteOnClose)
        try {
            Write-ThreadConfig $stage $best
            if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($ini)) -cne [Convert]::ToBase64String($original)) {
                throw 'CommonParameters.ini changed during the benchmark. Re-run before applying.'
            }
            [IO.File]::Replace($stage, $ini, $backup)
            Write-Host "Updated $ini. Restart applications using this runtime. Original: $backup"
        } finally {
            $lock.Dispose()
            if ([IO.File]::Exists($stage)) { Remove-Item -LiteralPath $stage -Force }
        }
    }
} finally {
    if ([IO.Directory]::Exists($privateSdk)) {
        $resolved = (Resolve-Path -LiteralPath $privateSdk).ProviderPath
        if ($resolved -ne [IO.Path]::GetFullPath($privateSdk) -or
            [IO.Path]::GetDirectoryName($resolved).TrimEnd('\') -ne $tempRoot.TrimEnd('\') -or
            [IO.Path]::GetFileName($resolved) -notmatch '^HikQ2Sdk-[a-f0-9]{32}$') { throw 'Unexpected temporary SDK path.' }
        Remove-Item -LiteralPath $resolved -Recurse -Force -WhatIf:$false
    }
}
