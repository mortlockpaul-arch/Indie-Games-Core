[CmdletBinding(SupportsShouldProcess=$true)]
param(
    [string]$Workspace = 'D:\indie-build-workspaces\Gamerbots-Burst-FNA',
    [string]$BackupRoot = 'D:\indie-build-backups\Gamerbots-Burst-FNA',
    [switch]$Build
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$changed = 0

function Apply-File([string]$Relative, [scriptblock]$Transform) {
    $path = Join-Path $Workspace $Relative
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) { throw "Missing source file: $path" }
    $old = [System.IO.File]::ReadAllText($path)
    $new = & $Transform $old
    if ($null -eq $new) { throw "Transform returned null: $Relative" }
    if ($new -ceq $old) { Write-Host "Unchanged: $Relative"; return }
    $script:changed++
    if ($PSCmdlet.ShouldProcess($path, 'Convert XNA 3.1 graphics APIs to FNA')) {
        $backup = Join-Path (Join-Path $BackupRoot $stamp) $Relative
        $folder = Split-Path -Parent $backup
        New-Item -ItemType Directory -Path $folder -Force | Out-Null
        [System.IO.File]::Copy($path, $backup, $true)
        [System.IO.File]::WriteAllText($path, $new, (New-Object System.Text.UTF8Encoding($false)))
        Write-Host "Patched: $Relative (backup: $backup)" -ForegroundColor Green
    }
}

function Convert-MeshBindings([string]$s) {
    # The FNA vertex/index buffers belong to each ModelMeshPart, not ModelMesh.
    $s = [regex]::Replace($s, '(?m)^\s*\w+\.Indices\s*=\s*\w+\.IndexBuffer\s*;\s*\r?\n', '')
    $s = [regex]::Replace($s, '(?m)^(?<indent>\s*)(?<device>\w+)\.Vertices\[0\]\.SetSource\(\w+\.VertexBuffer,\s*(?<part>\w+)\.StreamOffset,\s*\k<part>\.VertexStride\);', '${indent}${device}.SetVertexBuffer(${part}.VertexBuffer);`n${indent}${device}.Indices = ${part}.IndexBuffer;'.Replace('`n',"`n"))
    # Remove the obsolete device-level vertex declaration assignment.
    $s = [regex]::Replace($s, '(?m)^\s*\w+\.VertexDeclaration\s*=\s*\w+\.VertexDeclaration;\s*\r?\n', '')
    $s = [regex]::Replace($s, '(?<part>\b(?:current|val|val2|val4|meshPart))\.BaseVertex\b', '${part}.VertexOffset')
    return $s
}

function Convert-EffectCalls([string]$s) {
    # FNA has no Effect.Begin/End or EffectPass.Begin/End.
    $s = [regex]::Replace($s, '(?m)^\s*(?:mEffect|effect|val2)\.Begin\((?:\(SaveStateMode\)0)?\);\s*\r?\n', '')
    $s = [regex]::Replace($s, '(?m)^\s*(?:mEffect|effect|val2)\.End\(\);\s*\r?\n', '')
    $s = [regex]::Replace($s, '\b(?<pass>pass|passes\[[^\]]+\]|mEffect\.CurrentTechnique\.Passes\[[^\]]+\])\.Begin\(\)', '${pass}.Apply()')
    $s = [regex]::Replace($s, '(?m)^\s*(?:pass|passes\[[^\]]+\]|mEffect\.CurrentTechnique\.Passes\[[^\]]+\])\.End\(\);\s*\r?\n', '')
    # In per-instance loops, Apply must follow the parameter writes.
    $s = $s.Replace('mEffect.CommitChanges();', 'mEffect.CurrentTechnique.Passes[i].Apply();')
    $s = $s.Replace('val2.CommitChanges();', 'passes[j].Apply();')
    $s = $s.Replace('effect.CommitChanges();', 'passes[j].Apply();')
    return $s
}

Apply-File 'Burst.Graphics\TMaterial.cs' {
    param($s)
    $s = Convert-MeshBindings $s
    # TMaterial has several distinct methods, including a static helper.
    $s = [regex]::Replace($s, '(?m)^\s*(?<device>\w+)\.Vertices\[0\]\.SetSource\(\(\(ReadOnlyCollection<ModelMesh>\)\(object\)model\.Meshes\)\[0\]\.VertexBuffer,\s*meshPart\.StreamOffset,\s*meshPart\.VertexStride\);', '${device}.SetVertexBuffer(meshPart.VertexBuffer);`n${device}.Indices = meshPart.IndexBuffer;'.Replace('`n',"`n"))
    $s = [regex]::Replace($s, '(?m)^\s*\w+\.Indices\s*=\s*\(\(ReadOnlyCollection<ModelMesh>\)\(object\)model\.Meshes\)\[0\]\.IndexBuffer;\s*\r?\n', '')
    $s = Convert-EffectCalls $s
    return $s
}
Apply-File 'Burst.Graphics\TMaterialRenderer.cs' {
    param($s)
    $s = Convert-MeshBindings $s
    $s = Convert-EffectCalls $s
    return $s
}
Apply-File 'Burst.Graphics\TRenderPass.cs' {
    param($s)
    $s = $s.Replace('effect.Begin();', '').Replace('effect.End();', '')
    $s = $s.Replace('mEffect.Begin();', '').Replace('mEffect.End();', '')
    $s = $s.Replace('val.Begin();', 'val.Apply();').Replace('val.End();', '')
    $s = $s.Replace('((RenderTarget)target).Width', 'target.Width').Replace('((RenderTarget)target).Height', 'target.Height')
    return $s
}
Write-Host "Files requiring changes: $changed"
if ($Build) {
    if ($WhatIfPreference) { Write-Host 'Build skipped in -WhatIf mode.'; return }
    $project = Join-Path $Workspace 'Burst.csproj'
    $log = Join-Path $Workspace 'Burst-FNA-Build.log'
    & dotnet build $project -c Debug --verbosity minimal *> $log
    $code = $LASTEXITCODE
    Get-Content -LiteralPath $log -Tail 100
    Write-Host "Build exit code: $code"
    if ($code -ne 0) { exit $code }
}
