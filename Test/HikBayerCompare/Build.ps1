# Run from a Visual Studio x64 Developer PowerShell with the MVS development headers installed.
[CmdletBinding()]
param(
    [string]$OutputDirectory = (Join-Path $PSScriptRoot '../../artifacts/HikBayerCompare'),
    [string]$MvsInclude = "${env:ProgramFiles(x86)}\MVS\Development\Includes",
    [string]$Q2SourceDirectory
)
$ErrorActionPreference = 'Stop'
$target = [System.IO.Directory]::CreateDirectory($OutputDirectory).FullName
$program = Join-Path $target 'HikBayerCompare.exe'
if (-not $PSBoundParameters.ContainsKey('Q2SourceDirectory')) {
    foreach ($repository in '../../../scgd_internal_dll', '../../../Code/scgd_internal_dll') {
        $candidate = Join-Path $PSScriptRoot "$repository/cvCamera/cvCamera/HikBayerQ2"
        if (Test-Path -LiteralPath (Join-Path $candidate 'Q2Demosaic.cpp') -PathType Leaf) {
            $Q2SourceDirectory = $candidate
            break
        }
    }
}
$kernelArgs = @()
if ($Q2SourceDirectory) {
    $sourceRoot = (Resolve-Path -LiteralPath $Q2SourceDirectory).ProviderPath
    $customObject = Join-Path $target 'Q2Demosaic.obj'
    & cl.exe /nologo /std:c++17 /O2 /MT /EHsc /utf-8 /c /arch:AVX2 "/Fo$customObject" (Join-Path $sourceRoot 'Q2Demosaic.cpp')
    if ($LASTEXITCODE -ne 0) { throw "Custom Bayer kernel compilation failed ($LASTEXITCODE)." }
    $kernelArgs = @('/DHAVE_HIK_Q2_KERNEL', "/I$sourceRoot", $customObject)
}
& cl.exe /nologo /std:c++17 /O2 /MT /EHsc /utf-8 "/I$MvsInclude" "/Fo$target\HikBayerCompare.obj" "/Fe$program" (Join-Path $PSScriptRoot 'HikBayerCompare.cpp') @kernelArgs
if ($LASTEXITCODE -ne 0) { throw "HikBayerCompare compilation failed ($LASTEXITCODE)." }
$optimizer = Join-Path $PSScriptRoot 'Optimize-Q2Threads.ps1'
if ((Join-Path $target 'Optimize-Q2Threads.ps1') -ne $optimizer) { Copy-Item -LiteralPath $optimizer -Destination $target -Force }
Write-Output $program
