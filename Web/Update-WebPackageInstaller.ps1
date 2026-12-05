[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Root,
    [Parameter(Mandatory)][string]$StagedPath,
    [Parameter(Mandatory)][ValidatePattern('\A[0-9a-fA-F]{64}\z')][string]$Sha256
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-PlainInstallerItem([string]$Path, [switch]$Directory) {
    $item = Get-Item -LiteralPath $Path -Force
    if ($item.PSIsContainer -ne [bool]$Directory -or ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Invalid installer path: $Path"
    }
    return $item
}

$packageRoot = (Get-PlainInstallerItem $Root -Directory).FullName
$incoming = (Get-PlainInstallerItem (Join-Path $packageRoot 'incoming') -Directory).FullName
$staged = Get-PlainInstallerItem $StagedPath
if ($staged.DirectoryName -ine $incoming -or $staged.Name -cnotmatch '^[0-9a-f]{32}\.ps1\z') {
    throw 'The installer update must be a staged file in the Web package incoming directory.'
}

$currentPath = Join-Path $packageRoot 'Install-WebPackage.ps1'
$lockPath = Join-Path $packageRoot '.deploy.lock'
if (Test-Path -LiteralPath $lockPath) { $null = Get-PlainInstallerItem $lockPath }
$lock = [IO.File]::Open($lockPath, [IO.FileMode]::OpenOrCreate, [IO.FileAccess]::ReadWrite, [IO.FileShare]::None)
try {
    if ((Get-FileHash -LiteralPath $staged.FullName -Algorithm SHA256).Hash -ine $Sha256) {
        throw 'The staged Web installer SHA-256 does not match.'
    }
    $tokens = $null
    $parseErrors = $null
    $null = [System.Management.Automation.Language.Parser]::ParseFile($staged.FullName, [ref]$tokens, [ref]$parseErrors)
    if ($parseErrors.Count) { throw "The staged Web installer cannot run on this host: $($parseErrors[0].Message)" }

    $current = Get-PlainInstallerItem $currentPath
    $previousHash = (Get-FileHash -LiteralPath $current.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $backup = $null
    if ($previousHash -ieq $Sha256) {
        Remove-Item -LiteralPath $staged.FullName
        $status = 'already_current'
    } else {
        $backup = Join-Path $packageRoot "Install-WebPackage.$previousHash.ps1"
        if (Test-Path -LiteralPath $backup) {
            $null = Get-PlainInstallerItem $backup
            if ((Get-FileHash -LiteralPath $backup -Algorithm SHA256).Hash -ine $previousHash) {
                throw 'The previous Web installer backup differs from its expected SHA-256.'
            }
            [IO.File]::Replace($staged.FullName, $current.FullName, [NullString]::Value)
        } else {
            [IO.File]::Replace($staged.FullName, $current.FullName, $backup)
        }
        $status = 'updated'
    }
    if ((Get-FileHash -LiteralPath $current.FullName -Algorithm SHA256).Hash -ine $Sha256) {
        throw 'The installed Web installer SHA-256 does not match.'
    }
    [pscustomobject]@{ status = $status; sha256 = $Sha256.ToLowerInvariant(); previousSha256 = $previousHash; backupPath = $backup }
} finally {
    $lock.Dispose()
}
