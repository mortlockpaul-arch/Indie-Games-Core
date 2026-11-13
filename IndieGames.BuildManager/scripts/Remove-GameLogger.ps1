[CmdletBinding(SupportsShouldProcess=$true)]
param([Parameter(Mandatory=$true)][string]$Archive)
$ErrorActionPreference = 'Stop'
$Archive = [IO.Path]::GetFullPath($Archive)
$targets = Join-Path $Archive 'Directory.Build.targets'
$import = Join-Path $Archive 'GameLogger.targets'
if (-not (Test-Path -LiteralPath $targets -PathType Leaf)) {
    Write-Host 'No Directory.Build.targets found; nothing to disconnect.'
    exit 0
}
$content = [IO.File]::ReadAllText($targets)
# Remove ONLY the exact import added by Install-GameLogger.ps1.
$pattern = '(?m)^[ \t]*<Import\s+Project="\$\(MSBuildThisFileDirectory\)GameLogger\.targets"\s*/>[ \t]*\r?\n?'
$updated = [regex]::Replace($content,$pattern,'')
if ($updated -eq $content) {
    Write-Host 'No matching GameLogger import found; nothing modified.'
    exit 0
}
if ($PSCmdlet.ShouldProcess($targets,'Back up and remove GameLogger import')) {
    $backup = $targets + '.gamelogger.' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.bak'
    Copy-Item -LiteralPath $targets -Destination $backup -ErrorAction Stop
    [IO.File]::WriteAllText($targets,$updated)
    Write-Host "Backup: $backup"
    Write-Host 'Removed GameLogger import from Directory.Build.targets.'
    # Preserve GameLogger.targets and Shared/GameLogger.cs: may be reused by other archives.
    Write-Host "Preserved: $import (not imported)"
    Write-Host 'Existing game executables are unchanged; rebuild games to remove embedded logging.'
}
