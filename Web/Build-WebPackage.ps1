[CmdletBinding(DefaultParameterSetName = 'Directory')]
param(
    [Parameter(ParameterSetName = 'Revision', Mandatory)][string]$Revision,
    [Parameter(ParameterSetName = 'Revision')][string]$SourceCommit,
    [string]$SourcePath,
    [string]$OutputDirectory,
    [string]$PythonRequirementsLock,
    [switch]$KeepStaging
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repositoryRoot = Split-Path -Parent $PSScriptRoot
if (-not $SourcePath) { $SourcePath = $repositoryRoot }
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $repositoryRoot '.artifacts\WebPackages' }

$python = (Get-Command 'python.exe' -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$npm = (Get-Command 'npm.cmd' -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$builder = Join-Path $PSScriptRoot 'build_web_package.py'
$arguments = @(
    $builder,
    '--npm', $npm,
    "--source-path=$SourcePath",
    "--output-directory=$OutputDirectory"
)
if ($PSCmdlet.ParameterSetName -eq 'Revision') {
    $git = (Get-Command 'git.exe' -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    $arguments += @('--git', $git, "--revision=$Revision")
    if ($SourceCommit) { $arguments += "--source-commit=$SourceCommit" }
}
if ($PythonRequirementsLock) { $arguments += "--python-requirements-lock=$PythonRequirementsLock" }
if ($KeepStaging) { $arguments += '--keep-staging' }

$result = & $python @arguments
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$result | ConvertFrom-Json
