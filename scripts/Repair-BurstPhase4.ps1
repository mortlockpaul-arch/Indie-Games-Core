[CmdletBinding(SupportsShouldProcess=$true,ConfirmImpact='Medium')]
param(
 [string]$Workspace='D:\indie-build-workspaces\Gamerbots-Burst-FNA',
 [string]$BackupRoot='D:\indie-build-backups\Gamerbots-Burst-FNA',
 [switch]$Build
)
Set-StrictMode -Version Latest
$ErrorActionPreference='Stop'
$stamp=Get-Date -Format 'yyyyMMdd-HHmmss'
$changed=0
function Apply-Edits([string]$relative,[scriptblock]$transform) {
 $path=Join-Path $Workspace $relative
 if(-not (Test-Path -LiteralPath $path)){throw "Missing: $path"}
 $old=[IO.File]::ReadAllText($path)
 $new=& $transform $old
 if($new -ceq $old){Write-Host "Unchanged: $relative";return}
 $script:changed++
 if($PSCmdlet.ShouldProcess($path,'Back up and apply Phase 4 source edits')) {
  $backup=Join-Path (Join-Path $BackupRoot $stamp) $relative
  $dir=Split-Path -Parent $backup
  [IO.Directory]::CreateDirectory($dir)|Out-Null
  [IO.File]::Copy($path,$backup,$false)
  [IO.File]::WriteAllText($path,$new,(New-Object System.Text.UTF8Encoding($false)))
  Write-Host "Patched: $relative (backup: $backup)"
 }
}
function Replace-Required([string]$s,[string]$old,[string]$new) {
 if(-not $s.Contains($old)){throw "Expected source pattern not found: $old"}
 return $s.Replace($old,$new)
}
Apply-Edits 'Burst.Graphics\TRenderManager.cs' {
 param($s)
 $s=$s.Replace('mDepthTarget.GetTexture()','mDepthTarget')
 $s=$s.Replace('mSceneTarget.GetTexture()','mSceneTarget').Replace('mEmissiveTarget.GetTexture()','mEmissiveTarget')
 $s=$s.Replace('((Game)baseGame).GraphicsDevice','((Microsoft.Xna.Framework.Game)baseGame).GraphicsDevice')
 $s=$s.Replace('new VertexDeclaration(mDevice, VertexPositionColorTexture.VertexElements)','VertexPositionColorTexture.VertexDeclaration')
 $s=$s.Replace('new BasicEffect(mDevice, (EffectPool)null)','new BasicEffect(mDevice)')
 $s=$s.Replace('((RenderTarget)mSceneTarget).Dispose()','mSceneTarget.Dispose()')
 $s=[regex]::Replace($s,'mDevice\.SetRenderTarget\(0,\s*\(RenderTarget2D\)null\)','mDevice.SetRenderTarget(null)')
 $s=[regex]::Replace($s,'mDevice\.SetRenderTarget\(0,\s*(m\w+)\)','mDevice.SetRenderTarget($1)')
 $s=[regex]::Replace($s,'(?m)^\s*mDevice\.VertexDeclaration\s*=\s*mQuadVertexDeclaration;\s*\r?\n','')
 $s=$s.Replace('((Effect)mQuadBasicEffect).CurrentTechnique.Passes[0].Begin();','mQuadBasicEffect.CurrentTechnique.Passes[0].Apply();')
 $s=[regex]::Replace($s,'(?m)^\s*\(\(Effect\)mQuadBasicEffect\)\.(?:Begin|End)\(\);\s*\r?\n','')
 $s=[regex]::Replace($s,'(?m)^\s*\(\(Effect\)mQuadBasicEffect\)\.CurrentTechnique\.Passes\[0\]\.End\(\);\s*\r?\n','')
 $s=$s.Replace('mDepthEffect.Begin();','').Replace('val.Begin();','val.Apply();').Replace('val.End();','').Replace('mDepthEffect.End();','')
 # DrawQuadNoEffect obtains target dimensions from current bindings, not removed GetRenderTarget(0).
 $s=[regex]::Replace($s,'RenderTarget renderTarget = mDevice.GetRenderTarget\(0\);\s*Viewport viewport = default;\s*viewport.Width = renderTarget.Width;\s*viewport.Height = renderTarget.Height;','RenderTargetBinding[] bindings = mDevice.GetRenderTargets();`n`t`tViewport viewport = mDevice.Viewport;`n`t`tif (bindings.Length > 0 && bindings[0].RenderTarget != null) { viewport.Width = bindings[0].RenderTarget.Width; viewport.Height = bindings[0].RenderTarget.Height; }'.Replace('`n',"`n").Replace('`t',"`t"))
 # Remove unsupported adapter check, retain requested format and let runtime validate it.
 $s=[regex]::Replace($s,'GraphicsAdapter defaultAdapter = GraphicsAdapter.DefaultAdapter;\s*DisplayMode currentDisplayMode = GraphicsAdapter.DefaultAdapter.CurrentDisplayMode;\s*if \(!defaultAdapter.CheckDeviceFormat\([^;]+\)\)\s*\{\s*DisplayMode displayMode = device.DisplayMode;\s*surface = displayMode.Format;\s*\}','')
 return $s
}
Apply-Edits 'Burst.Graphics\TPointParticleBase.cs' {
 param($s)
 $s=$s.Replace('public struct TPointParticleBase(Vector4 position, Vector4 color, float size)','public struct TPointParticleBase(Vector4 position, Vector4 color, float size) : IVertexType')
 $s=[regex]::Replace($s,'new VertexElement\(\(short\)0,\s*\(short\)(\d+),\s*\(VertexElementFormat\)(\d+),\s*\(VertexElementMethod\)0,\s*\(VertexElementUsage\)(\d+),\s*\(byte\)0\)','new VertexElement($1, (VertexElementFormat)$2, (VertexElementUsage)$3, 0)')
 $needle='public static readonly VertexElement[] VertexElements = new VertexElement[4]'
 if(-not $s.Contains('public VertexDeclaration VertexDeclaration =>')){
  $s=$s.Replace($needle,'private static readonly VertexDeclaration sVertexDeclaration = new VertexDeclaration(VertexElements);' + "`r`n`tpublic VertexDeclaration VertexDeclaration => sVertexDeclaration;`r`n`t" + $needle)
 }
 return $s
}
Apply-Edits 'Burst.Graphics\TMeshEntity.cs' {
 param($s)
 $s=[regex]::Replace($s,'\bEnumerator (enumerator\d*)\s*=','var $1 =')
 $s=$s.Replace('current2.VertexStride','current2.VertexBuffer.VertexDeclaration.VertexStride')
 $s=$s.Replace('current.VertexBuffer.GetData<byte>(array);','current2.VertexBuffer.GetData<byte>(current2.VertexOffset * vertexStride, array, 0, array.Length, 1);')
 $s=$s.Replace('Vector3.Transform(ref inVector, ref CachedTransform, ref outVector);','outVector = Vector3.Transform(inVector, CachedTransform);')
 return $s
}
Write-Host "Files requiring changes: $changed"
if($Build){
 if($WhatIfPreference){Write-Host 'Build skipped in -WhatIf mode';return}
 $proj=Join-Path $Workspace 'Burst.csproj'
 if(-not (Test-Path -LiteralPath $proj)){throw "Missing: $proj"}
 $log=Join-Path $Workspace 'Burst-FNA-Phase4-Build.log'
 & dotnet build $proj -c Debug --verbosity minimal *> $log
 $exitCode=$LASTEXITCODE
 Get-Content -LiteralPath $log -Tail 100
 Write-Host "Build exit code: $exitCode; log: $log"
 if($exitCode -ne 0){exit $exitCode}
}
