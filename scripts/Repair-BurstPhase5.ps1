[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
param(
    [string]$Workspace = 'D:\indie-build-workspaces\Gamerbots-Burst-FNA',
    [string]$BackupRoot = 'D:\indie-build-backups\Gamerbots-Burst-FNA',
    [switch]$Build
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$changed = 0
function Replace-Required([string]$s, [string]$old, [string]$new, [string]$label) {
    if (-not $s.Contains($old)) { throw "Expected source pattern missing ($label). No files will be written for this transform." }
    return $s.Replace($old, $new)
}
function Patch-File([string]$relative, [scriptblock]$transform) {
    $path = Join-Path $Workspace $relative
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing $path" }
    $original = [IO.File]::ReadAllText($path)
    $updated = & $transform $original
    if ($null -eq $updated) { throw "Null transform: $relative" }
    if ($updated -ceq $original) { Write-Host "Unchanged: $relative"; return }
    $script:changed++
    if ($PSCmdlet.ShouldProcess($path, 'Migrate XNA post-processing to FNA')) {
        $backup = Join-Path (Join-Path $BackupRoot $stamp) $relative
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $backup) | Out-Null
        [IO.File]::Copy($path, $backup, $true)
        [IO.File]::WriteAllText($path, $updated, (New-Object Text.UTF8Encoding($false)))
        Write-Host "Patched: $relative (backup: $backup)" -ForegroundColor Green
    }
}
function Common-Targets([string]$s) {
    $s = [regex]::Replace($s, '\.GetTexture\(\)', '')
    $s = [regex]::Replace($s, '\bSetRenderTarget\(0,\s*', 'SetRenderTarget(')
    $s = $s.Replace('((RenderTarget2D)null)', '(RenderTarget2D)null')
    $s = [regex]::Replace($s, '\(\(RenderTarget\)(?<obj>\w+)\)', '${obj}')
    return $s
}
Patch-File 'Burst.Graphics\THDRPass.cs' {
    param($s)
    $s = Common-Targets $s
    $s = Replace-Required $s 'private RenderTarget2D mGlowTarget;' "private RenderTarget2D mGlowTarget;`n`n    private RenderTarget2D mGlowScratch;" 'HDR scratch field'
    $s = $s.Replace('new RenderTarget2D(mGraphicsDevice, 1, 1, 1, (SurfaceFormat)26, (RenderTargetUsage)0)', 'new RenderTarget2D(mGraphicsDevice, 1, 1, false, (SurfaceFormat)26, DepthFormat.None)')
    $s = [regex]::Replace($s, 'new RenderTarget2D\(mGraphicsDevice,\s*(sourceTexture\.Width(?:\s*/\s*num)?),\s*(sourceTexture\.Height(?:\s*/\s*num)?),\s*1,\s*\(SurfaceFormat\)(\d+),\s*presentationParameters\.MultiSampleType,\s*presentationParameters\.MultiSampleQuality\)', 'new RenderTarget2D(mGraphicsDevice, $1, $2, false, (SurfaceFormat)$3, DepthFormat.None)')
    $s = [regex]::Replace($s, '(mGaussianBlurPass\.Horizontal = true;\s*)mGaussianBlurPass\.Render\(mGlowTarget, mGlowTarget\);', '$1mGaussianBlurPass.Render(mGlowTarget, mGlowScratch);')
    $s = [regex]::Replace($s, '(mGaussianBlurPass\.Horizontal = false;\s*)mGaussianBlurPass\.Render\(mGlowTarget, mGlowTarget\);', '$1mGaussianBlurPass.Render(mGlowScratch, mGlowTarget);')
    if ($s.Contains('mGaussianBlurPass.Render(mGlowTarget, mGlowTarget)')) { throw 'HDR ping-pong conversion incomplete.' }
    $s = Replace-Required $s 'mDownSample4x4.Render(mGlowTarget, mGlowTarget);' "mDownSample4x4.Render(mGlowTarget, mGlowScratch);`n        RenderTarget2D swap = mGlowTarget;`n        mGlowTarget = mGlowScratch;`n        mGlowScratch = swap;" 'downsample ping-pong'
    # Keep scratch dimensions synchronized with glow target, including resize.
    $needle = 'if (mAddRGBTarget == null)'
    $scratch = @'
if (mGlowScratch == null || mGlowScratch.Width != mGlowTarget.Width || mGlowScratch.Height != mGlowTarget.Height)
        {
            if (mGlowScratch != null) mGlowScratch.Dispose();
            mGlowScratch = new RenderTarget2D(mGraphicsDevice, mGlowTarget.Width, mGlowTarget.Height, false, mGlowTarget.Format, DepthFormat.None);
        }
        if (mAddRGBTarget == null)
'@
    $s = Replace-Required $s $needle $scratch 'scratch resize'
    $s = Replace-Required $s 'public void Dispose()' "public void Dispose()" 'dispose method'
    $s = [regex]::Replace($s, '(?s)(public void Dispose\(\)\s*\{.*?mGlowTarget\.Dispose\(\);)', '$1' + "`n        if (mGlowScratch != null) mGlowScratch.Dispose();")
    $s = $s.Replace('mAddRGBTarget.Dispose();', 'if (mAddRGBTarget != null) mAddRGBTarget.Dispose();').Replace('mLuminanceTarget.Dispose();', 'if (mLuminanceTarget != null) mLuminanceTarget.Dispose();')
    if ($s -match 'GetTexture\(|\bRenderTarget\b|MultiSampleType|MultiSampleQuality') { throw 'Unconverted HDR render-target API remains.' }
    return $s
}
Patch-File 'Burst.Graphics\TGaussianBlur41x41.cs' {
    param($s)
    $s = Common-Targets $s
    if (-not $s.Contains('using Microsoft.Xna.Framework;')) { $s = $s.Replace('using Microsoft.Xna.Framework.Graphics;', "using Microsoft.Xna.Framework;`nusing Microsoft.Xna.Framework.Graphics;") }
    $s = $s.Replace('new RenderTarget2D(mRenderManager.GraphicsDevice, srcWidth, srcHeight, 1, (SurfaceFormat)1)', 'new RenderTarget2D(mRenderManager.GraphicsDevice, Math.Max(1, srcWidth), Math.Max(1, srcHeight), false, (SurfaceFormat)1, DepthFormat.None)')
    $s = $s.Replace('mGraphicsDevice.RenderState.AlphaBlendEnable = true;', 'mGraphicsDevice.BlendState = new BlendState { ColorBlendFunction = BlendFunction.Add, AlphaBlendFunction = BlendFunction.Add, ColorSourceBlend = (Blend)3, ColorDestinationBlend = (Blend)2, AlphaSourceBlend = (Blend)3, AlphaDestinationBlend = (Blend)2 };')
    $s = [regex]::Replace($s, '(?m)^\s*mGraphicsDevice\.RenderState\.(?:BlendFunction|SourceBlend|DestinationBlend)\s*=\s*[^;]+;\s*\r?\n', '')
    $old = @'
            SetSourceTexture(mBlurChain[j]);
            mGraphicsDevice.SetRenderTarget(mBlurChain[j]);
            Render();
'@
    $new = @'
            SetSourceTexture(mBlurChain[j]);
            RenderTarget2D previous = mBlurChain[j];
            RenderTarget2D intermediate = new RenderTarget2D(mGraphicsDevice, previous.Width, previous.Height, false, previous.Format, DepthFormat.None);
            mGraphicsDevice.SetRenderTarget(intermediate);
            Render();
            mGraphicsDevice.SetRenderTarget((RenderTarget2D)null);
            mBlurChain[j] = intermediate;
            previous.Dispose();
'@
    # CRLF/whitespace-insensitive multiline replacement
    $pattern = 'SetSourceTexture\(mBlurChain\[j\]\);\s*mGraphicsDevice\.SetRenderTarget\(mBlurChain\[j\]\);\s*Render\(\);'
    if (-not [regex]::IsMatch($s, $pattern)) { throw 'Expected blur-chain read/write block not found.' }
    $s = [regex]::Replace($s, $pattern, $new.Trim(), [Text.RegularExpressions.RegexOptions]::None)
    if ($s -match '\bRenderTarget\b|\.RenderState\b|GetTexture\(') { throw 'Legacy blur API remains.' }
    return $s
}
Patch-File 'Burst.Graphics\TGaussianBlur9x9.cs' {
    param($s)
    $s = Common-Targets $s
    return $s
}
Patch-File 'Burst.Graphics\TGaussianBlurPass.cs' {
    param($s)
    $s = Replace-Required $s 'mEffect.Begin();' '' 'Gaussian effect begin'
    $s = Replace-Required $s 'val.Begin();' 'val.Apply();' 'Gaussian pass begin'
    $s = Replace-Required $s 'mEffect.CommitChanges();' 'val.Apply();' 'Gaussian reapply'
    $s = Replace-Required $s 'val.End();' '' 'Gaussian pass end'
    $s = Replace-Required $s 'mEffect.End();' '' 'Gaussian effect end'
    return $s
}
Patch-File 'Burst.Graphics\TDownSample4x4.cs' { param($s) return (Common-Targets $s) }
Patch-File 'Burst.Graphics\TBrightPass.cs' { param($s) return (Common-Targets $s) }
Write-Host "Files requiring changes: $changed"
if ($Build) {
    if ($WhatIfPreference) { Write-Host 'Build skipped in -WhatIf mode.'; return }
    $project = Join-Path $Workspace 'Burst.csproj'
    $log = Join-Path $Workspace 'Burst-FNA-Build.log'
    & dotnet build $project -c Debug --verbosity minimal *> $log
    $code = $LASTEXITCODE
    Get-Content -LiteralPath $log -Tail 120
    Write-Host "Build exit code: $code"
    if ($code -ne 0) { exit $code }
}
