[CmdletBinding()]
param(
 [string]$GameBuild = 'D:\indie-games\2048 - Xbox 360 Edition (World) (XBLIG)-F4113A54DE',
 [string]$OriginalDeploymentAsset,
 [ValidateSet('Pro','Indie')][string]$Edition = 'Pro',
 [ValidateSet('x64','x86')][string]$Architecture = 'x64',
 [string]$SunBurnOverride
)
$ErrorActionPreference = 'Stop'
$GameBuild = (Resolve-Path -LiteralPath $GameBuild).ProviderPath
$libraryName = "SynapseGaming-SunBurn-$Edition.dll"
$hostPath = (Get-Command dotnet -CommandType Application).Path
if ($Architecture -eq 'x86') {
 $hostPath = Join-Path ${env:ProgramFiles(x86)} 'dotnet\dotnet.exe'
 if (!(Test-Path -LiteralPath $hostPath -PathType Leaf)) {
  throw "The x86 .NET host was not found at $hostPath."
 }
}
foreach ($name in @('FNA.dll', $libraryName)) {
 if (!(Test-Path -LiteralPath (Join-Path $GameBuild $name) -PathType Leaf)) { throw "Missing $name in $GameBuild" }
}
$source = Join-Path $PSScriptRoot 'SunBurn\SunBurn.Test.csproj'
$run = Join-Path ([IO.Path]::GetTempPath()) ('RecoveredSunBurn-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path (Join-Path $run 'Content') -Force | Out-Null
Write-Host "Probe folder: $run"
& dotnet build $source -c Debug -o $run "-p:GameBuild=$GameBuild" "-p:PlatformTarget=$Architecture"
if ($LASTEXITCODE -ne 0) { throw "Probe build failed (exit $LASTEXITCODE)." }
Get-ChildItem -LiteralPath $GameBuild -File -Filter '*.dll' | ForEach-Object {
 $destination = Join-Path $run $_.Name
 if (!(Test-Path -LiteralPath $destination)) { Copy-Item -LiteralPath $_.FullName -Destination $destination }
}
if ($SunBurnOverride) {
 $override = (Resolve-Path -LiteralPath $SunBurnOverride).ProviderPath
 $originalAssembly = [Reflection.AssemblyName]::GetAssemblyName((Join-Path $GameBuild $libraryName))
 $testAssembly = [Reflection.AssemblyName]::GetAssemblyName($override)
 if ($originalAssembly.FullName -ne $testAssembly.FullName) {
  throw "The override must have the same assembly identity as $libraryName."
 }
 Copy-Item -LiteralPath $override -Destination (Join-Path $run $libraryName) -Force
 Write-Host "Using staged override: $override"
}
foreach ($relative in @('SunBurn.config','Content\SunBurn.config','Content\SunBurn-Deploy.xnb')) {
 $path = Join-Path $GameBuild $relative
 $exists = Test-Path -LiteralPath $path -PathType Leaf
 Write-Host "$relative present: $exists"
 if ($exists) { Copy-Item -LiteralPath $path -Destination (Join-Path $run $relative) }
}
if ($OriginalDeploymentAsset) {
 $staged = Join-Path $run 'Content\SunBurn-Deploy.xnb'
 if (!(Test-Path -LiteralPath $staged -PathType Leaf)) { throw 'The game output has no deployment XNB to compare.' }
 $originalHash = (Get-FileHash -LiteralPath $OriginalDeploymentAsset).Hash
 $stagedHash = (Get-FileHash -LiteralPath $staged).Hash
 Write-Host "Original XNB SHA256: $originalHash"
 Write-Host "Deployed XNB SHA256: $stagedHash"
 Write-Host "XNB byte match: $($originalHash -eq $stagedHash)"
}
$stagedLibrary = Join-Path $run $libraryName
Write-Host "Staged library SHA256: $((Get-FileHash -LiteralPath $stagedLibrary).Hash)"
Write-Host "Probe host: $hostPath ($Architecture)"
& $hostPath (Join-Path $run 'SunBurn.Test.dll') $libraryName
$code = $LASTEXITCODE
if ($code -ne 0) { throw "SunBurn probe failed (exit $code)." }
