[CmdletBinding(SupportsShouldProcess=$true)]
param(
    [string]$Root = 'D:\indie-build-workspaces\Gamerbots-Burst-FNA\XNAnimation-Phase15',
    [string]$BackupRoot = 'D:\indie-build-backups\Gamerbots-Burst-FNA\XNAnimation-Phase15',
    [switch]$Build,
    [string]$FnaDll = 'C:\source\Indie-Games-Core\FNA\bin\x86\Debug\net8.0\FNA.dll'
)
$ErrorActionPreference = 'Stop'
$path = Join-Path $Root 'Pose.cs'
if (-not (Test-Path -LiteralPath $path)) { throw "Missing Pose.cs: $path" }
$original = [System.IO.File]::ReadAllText($path)
$updated = $original
$names = @('Lerp','SmoothStep','Slerp')
foreach ($name in $names) {
    $pattern = '(?m)(\b(?:Vector3|Quaternion)\.' + $name + '\s*\(\s*ref\s+pose1\.(?:Translation|Orientation|Scale)\s*,\s*ref\s+pose2\.(?:Translation|Orientation|Scale)\s*,\s*amount\s*,\s*)ref(?=\s+result(?:Pose)?\.(?:Translation|Orientation|Scale)\s*\))'
    $updated = [regex]::Replace($updated, $pattern, '${1}out')
}
$signature = 'public static void Interpolate(ref Pose pose1, ref Pose pose2, float amount, InterpolationMode translationInterpolation, InterpolationMode orientationInterpolation, InterpolationMode scaleInterpolation, out Pose resultPose)'
if ($updated.Contains($signature)) {
    $start = $updated.IndexOf($signature)
    $open = $updated.IndexOf('{', $start)
    if ($open -lt 0) { throw 'Cannot locate Interpolate method body' }
    $rest = $updated.Substring($open + 1)
    if ($rest -notmatch '^\s*resultPose\s*=\s*default\s*;') {
        $updated = $updated.Insert($open + 1, "`r`n`t`tresultPose = default;")
    }
} else { throw 'Expected Interpolate(out Pose resultPose) signature not found; source differs from scaffold' }
if ($updated -eq $original) { Write-Host 'Pose.cs already patched.' }
elseif ($PSCmdlet.ShouldProcess($path, 'Fix 12 interpolation output arguments and initialize output Pose')) {
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    New-Item -ItemType Directory -Path $BackupRoot -Force | Out-Null
    $backup = Join-Path $BackupRoot ("Pose-$stamp.cs")
    Copy-Item -LiteralPath $path -Destination $backup -ErrorAction Stop
    [System.IO.File]::WriteAllText($path, $updated, [System.Text.UTF8Encoding]::new($false))
    Write-Host "Patched: $path"
    Write-Host "Backup: $backup"
}
if ($Build -and -not $WhatIfPreference) {
    $builder = Join-Path $Root 'Build-XNAnimation-FNA.ps1'
    if (-not (Test-Path -LiteralPath $builder)) { throw "Missing build script: $builder" }
    & $builder -FnaDll $FnaDll -Build
    if ($LASTEXITCODE -ne 0) { Write-Warning "Build returned exit code $LASTEXITCODE" }
}
