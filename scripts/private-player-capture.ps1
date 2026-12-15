param([string]$Directory, [string]$Name)
$ErrorActionPreference = 'Stop'
try {
    Add-Type -Path (Join-Path $PSScriptRoot 'PrivatePlayerCapture.cs')
    [PrivatePlayerCapture]::Run($Directory, $Name)
    exit 0
} catch {
    # Player data and OS error details never go to the parent tool or a diagnostic log.
    exit 1
}
