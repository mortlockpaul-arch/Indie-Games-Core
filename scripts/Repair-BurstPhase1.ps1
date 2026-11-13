[CmdletBinding(SupportsShouldProcess=$true, ConfirmImpact='Low')]
param(
    [string]$Workspace = 'D:\indie-build-workspaces\Gamerbots-Burst-FNA',
    [string]$BackupRoot = 'D:\indie-build-backups\Gamerbots-Burst-FNA'
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$changes = New-Object System.Collections.Generic.List[string]
function Repair-File([string]$relative, [scriptblock]$transform) {
    $path = Join-Path $Workspace $relative
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing source: $path" }
    $original = [System.IO.File]::ReadAllText($path)
    $updated = & $transform $original
    if ($updated -ceq $original) { Write-Host "Unchanged: $relative"; return }
    if ($PSCmdlet.ShouldProcess($path, 'Repair decompiled XNA 3.1 declarations')) {
        $backup = Join-Path (Join-Path $BackupRoot $stamp) $relative
        $dir = Split-Path -Parent $backup
        [void][System.IO.Directory]::CreateDirectory($dir)
        [System.IO.File]::Copy($path, $backup, $false)
        $encoding = New-Object System.Text.UTF8Encoding($false)
        [System.IO.File]::WriteAllText($path, $updated, $encoding)
        Write-Host "Patched: $relative (backup: $backup)" -ForegroundColor Green
    }
    [void]$changes.Add($relative)
}
Repair-File 'Burst.Game\TBaseGame.cs' {
    param($s)
    [regex]::Replace($s, '(?m)(\bclass\s+TBaseGame\s*:\s*)Game\b', '${1}Microsoft.Xna.Framework.Game')
}
Repair-File 'Burst.Game\StorageDeviceManager.cs' {
    param($s)
    $s = [regex]::Replace($s, '\bNullable\b', 'PlayerIndex?')
    $s = [regex]::Replace($s, '\(PlayerIndex\?\)null', '(PlayerIndex?)null')
    $s = [regex]::Replace($s, '\(PlayerIndex\?\)player', '(PlayerIndex?)player')
    # Only replace the Game parameter type in constructor declarations.
    $s = [regex]::Replace($s, '(\bStorageDeviceManager\s*\()Game(?=\s+game\b)', '${1}Microsoft.Xna.Framework.Game')
    $s
}
Write-Host "Files requiring changes: $($changes.Count)"
Write-Host 'DepthStencilBuffer is intentionally not modified.'
