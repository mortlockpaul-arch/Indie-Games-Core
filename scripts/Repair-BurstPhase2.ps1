[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
param(
    [string]$Workspace = 'D:\indie-build-workspaces\Gamerbots-Burst-FNA',
    [string]$BackupRoot = 'D:\indie-build-backups\Gamerbots-Burst-FNA',
    [switch]$Build
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$files = @('Burst.Graphics\TRenderManager.cs','Burst.Graphics\THDRPass.cs')
$paths = @{}
foreach ($f in $files) {
    $p = Join-Path $Workspace $f
    if (-not (Test-Path -LiteralPath $p -PathType Leaf)) { throw "Missing source: $p" }
    $paths[$f] = $p
}
$utf8 = New-Object System.Text.UTF8Encoding($false)
$updated = @{}
foreach ($f in $files) { $updated[$f] = [System.IO.File]::ReadAllText($paths[$f]) }
function Replace-Exact([string]$file, [string]$before, [string]$after) {
    $source = $script:updated[$file]
    if ($source.Contains($before)) {
        $source = $source.Replace($before, $after)
        $script:updated[$file] = $source
        return
    }
    if ($source.Contains($after) -and $after.Length -gt 0) { return }
    throw "Expected source pattern not found in ${file}: $before"
}
function Remove-Line([string]$file, [string]$line) {
    $source = $script:updated[$file]
    $escaped = [regex]::Escape($line)
    $pattern = '(?m)^[ \t]*' + $escaped + '[ \t]*\r?\n'
    $script:updated[$file] = [regex]::Replace($source, $pattern, '')
}
$r = $files[0]; $h = $files[1]
# FNA does not expose a separate DepthStencilBuffer. The bound render target owns its depth attachment.
foreach ($line in @(
    'private DepthStencilBuffer mDepthStencilBuffer;',
    'private DepthStencilBuffer mOriginalDepthStencilBuffer;',
    'public DepthStencilBuffer DepthStencilBuffer => mDepthStencilBuffer;',
    'public DepthStencilBuffer OriginalDepthStencilBuffer => mOriginalDepthStencilBuffer;',
    'mOriginalDepthStencilBuffer = mDevice.DepthStencilBuffer;',
    'mDepthStencilBuffer = new DepthStencilBuffer(mDevice, backBufferWidth, backBufferHeight, (DepthFormat)48, mDevice.PresentationParameters.MultiSampleType, mDevice.PresentationParameters.MultiSampleQuality);',
    'mDepthStencilBuffer.Dispose();',
    'mOriginalDepthStencilBuffer = null;',
    'mDevice.DepthStencilBuffer = mDepthStencilBuffer;',
    'mDevice.DepthStencilBuffer = mOriginalDepthStencilBuffer;'
)) { Remove-Line $r $line }
foreach ($line in @(
    'mGraphicsDevice.DepthStencilBuffer = mRenderManager.OriginalDepthStencilBuffer;',
    'mGraphicsDevice.DepthStencilBuffer = mRenderManager.DepthStencilBuffer;'
)) { Remove-Line $h $line }
# Both the scene and depth-prepass targets need depth/stencil attachments.
Replace-Exact $r 'mSceneTarget = CreateRenderTarget(mDevice, 1, backBufferFormat);' 'mSceneTarget = CreateRenderTarget(mDevice, 1, backBufferFormat, DepthFormat.Depth24Stencil8);'
Replace-Exact $r 'mDepthTarget = CreateRenderTarget(mDevice, backBufferWidth / 2, backBufferHeight / 2, 1, (SurfaceFormat)22);' 'mDepthTarget = CreateRenderTarget(mDevice, backBufferWidth / 2, backBufferHeight / 2, 1, (SurfaceFormat)22, DepthFormat.Depth24Stencil8);'
Replace-Exact $r 'public static RenderTarget2D CreateRenderTarget(GraphicsDevice device, int numberLevels, SurfaceFormat surface)' 'public static RenderTarget2D CreateRenderTarget(GraphicsDevice device, int numberLevels, SurfaceFormat surface, DepthFormat depthFormat = DepthFormat.None)'
Replace-Exact $r 'return CreateRenderTarget(device, device.PresentationParameters.BackBufferWidth, device.PresentationParameters.BackBufferHeight, numberLevels, surface);' 'return CreateRenderTarget(device, device.PresentationParameters.BackBufferWidth, device.PresentationParameters.BackBufferHeight, numberLevels, surface, depthFormat);'
Replace-Exact $r 'public static RenderTarget2D CreateRenderTarget(GraphicsDevice device, int width, int height, int numberLevels, SurfaceFormat surface)' 'public static RenderTarget2D CreateRenderTarget(GraphicsDevice device, int width, int height, int numberLevels, SurfaceFormat surface, DepthFormat depthFormat = DepthFormat.None)'
Replace-Exact $r 'return new RenderTarget2D(device, width, height, numberLevels, surface, device.PresentationParameters.MultiSampleType, device.PresentationParameters.MultiSampleQuality);' 'return new RenderTarget2D(device, width, height, numberLevels > 1, surface, depthFormat);'
Replace-Exact $r 'mSceneTarget = new RenderTarget2D(mDevice, width, height, 1, backBufferFormat);' 'mSceneTarget = new RenderTarget2D(mDevice, width, height, false, backBufferFormat, DepthFormat.Depth24Stencil8);'
# Refuse to leave stale references to removed depth-buffer objects.
foreach ($f in $files) {
    if ($updated[$f] -match '\bDepthStencilBuffer\b|\bmDepthStencilBuffer\b|\bmOriginalDepthStencilBuffer\b') {
        throw "Unconverted depth-buffer reference remains in $f; refusing partial write."
    }
}
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$changed = @($files | Where-Object { $updated[$_] -cne [System.IO.File]::ReadAllText($paths[$_]) })
foreach ($f in $changed) {
    $path = $paths[$f]
    if ($PSCmdlet.ShouldProcess($path, 'Convert XNA 3.1 depth-stencil ownership to FNA render-target attachments')) {
        $backup = Join-Path (Join-Path $BackupRoot $stamp) $f
        $parent = Split-Path -Parent $backup
        [System.IO.Directory]::CreateDirectory($parent) | Out-Null
        [System.IO.File]::Copy($path, $backup, $false)
        [System.IO.File]::WriteAllText($path, $updated[$f], $utf8)
        Write-Host "Patched: $f (backup: $backup)"
    }
}
Write-Host "Files requiring changes: $($changed.Count)"
Write-Host 'Note: other legacy XNA APIs are not converted; further build errors are expected.'
if ($Build) {
    if ($WhatIfPreference) { Write-Host 'WhatIf: skipping build'; return }
    $project = Join-Path $Workspace 'Burst.csproj'
    if (-not (Test-Path -LiteralPath $project)) { throw "Missing project: $project" }
    $log = Join-Path $Workspace 'Burst-FNA-Build.log'
    & dotnet build $project -c Debug --verbosity minimal 2>&1 | Out-File -LiteralPath $log -Encoding utf8
    $code = $LASTEXITCODE
    Get-Content -LiteralPath $log -Tail 100
    Write-Host "Build exit code: $code; log: $log"
    if ($code -ne 0) { exit $code }
}
