[CmdletBinding()]
param(
 [Parameter(Mandatory)][string]$GameRoot,
 [Parameter(Mandatory)][string]$CacheRoot,
 [Parameter(Mandatory)][string]$Manifest,
 [string]$CoreRoot = 'C:\source\Indie-Games-Core',
 [string]$Architecture = 'x64',
 [string]$Configuration = 'Debug',
 [string]$ExclusionsManifest = ''
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
function Fail([string]$message) { throw "BuildManager XNA prebuild: $message" }
if (!(Test-Path -LiteralPath $GameRoot -PathType Container)) { Fail "Game folder missing: $GameRoot" }
$redirector = @(
 (Join-Path $CoreRoot 'tools\XnaAssemblyRedirector\bin\Release\net9.0\XnaAssemblyRedirector.dll'),
 (Join-Path $CoreRoot 'tools\XnaAssemblyRedirector\bin\Debug\net9.0\XnaAssemblyRedirector.dll')
) | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
if (!$redirector) { Fail 'Redirector not built (tools\XnaAssemblyRedirector\bin\Release\net9.0).' }
function Find-RuntimeDll([string]$name, [string]$folder) {
 $candidates = @()
 $base = Join-Path $CacheRoot 'bin'
 if (Test-Path -LiteralPath $base) {
  $candidates = @(Get-ChildItem -LiteralPath $base -Recurse -Filter $name -File -ErrorAction SilentlyContinue | Where-Object {
   $_.FullName -match [regex]::Escape("\$Architecture\") -and $_.FullName -match [regex]::Escape("\$Configuration\") -and $_.FullName -match ("\\" + [regex]::Escape($folder) + "(?:--[^\\]+)?\\")
  } | Sort-Object LastWriteTimeUtc -Descending)
 }
 if ($candidates.Count) { return $candidates[0].FullName }
 $base = Join-Path $CoreRoot $folder
 if (Test-Path -LiteralPath $base) {
  $candidates = @(Get-ChildItem -LiteralPath $base -Recurse -Filter $name -File -ErrorAction SilentlyContinue | Where-Object { $_.FullName -match [regex]::Escape("\$Architecture\") } | Sort-Object LastWriteTimeUtc -Descending)
 }
 if ($candidates.Count) { return $candidates[0].FullName }
 return $null
}
$fna = Find-RuntimeDll 'FNA.dll' 'FNA.Core'
if (!$fna) { $fna = Find-RuntimeDll 'FNA.dll' 'FNA' }
$stub = Find-RuntimeDll 'FNA.NetStub.dll' 'FNA.NetStub'
if (!$fna -or !$stub) { Fail "FNA/NetStub build not found for $Architecture/$Configuration. Build FNA.Contents first." }
# Respect explicit project references to already rebuilt DLLs.  A HintPath
# outside the game's root (such as Gamerbots-Burst-FNA) is authoritative.
# Never redirect an original 584E07D1 copy over that compiled reference.
$externallyResolved = @{}
foreach ($project in @(Get-ChildItem -LiteralPath $GameRoot -Filter '*.csproj' -File)) {
 try {
  [xml]$xml = Get-Content -LiteralPath $project.FullName -Raw
  foreach ($reference in @($xml.SelectNodes('//*[local-name()="Reference"]'))) {
   $hint = $reference.SelectSingleNode('./*[local-name()="HintPath"]')
   if ($null -eq $hint -or [string]::IsNullOrWhiteSpace($hint.InnerText)) { continue }
   $raw = [Environment]::ExpandEnvironmentVariables($hint.InnerText.Trim())
   if ($raw.Contains('$(')) { continue } # MSBuild expressions cannot be safely evaluated here
   $resolved = if ([IO.Path]::IsPathRooted($raw)) { [IO.Path]::GetFullPath($raw) } else { [IO.Path]::GetFullPath((Join-Path $GameRoot $raw)) }
   if (!(Test-Path -LiteralPath $resolved -PathType Leaf)) { continue }
   # Compatible with Windows PowerShell 5.1 / .NET Framework (no Path.GetRelativePath).
   $gameFull = [IO.Path]::GetFullPath($GameRoot).TrimEnd([char]'\', [char]'/') + [IO.Path]::DirectorySeparatorChar
   $outsideGame = -not $resolved.StartsWith($gameFull, [StringComparison]::OrdinalIgnoreCase)
   if ($outsideGame) {
    $externallyResolved[[IO.Path]::GetFileName($resolved)] = $resolved
   }
  }
 } catch { Write-Warning "Cannot inspect project references in $($project.Name): $_" }
}
# Resolve active ProjectReferences from the main game project. An absolute
# Include must never be combined with GameRoot (recovered projects live outside it).
$projectOwned = @{}
foreach ($gameProject in @(Get-ChildItem -LiteralPath $GameRoot -Filter '*.csproj' -File)) {
 try {
  [xml]$projectXml = Get-Content -LiteralPath $gameProject.FullName -Raw
  foreach ($projectRef in @($projectXml.SelectNodes('//*[local-name()="ProjectReference"]'))) {
   $include = [Environment]::ExpandEnvironmentVariables($projectRef.GetAttribute('Include').Trim())
   if ([string]::IsNullOrWhiteSpace($include) -or $include.Contains('$(') -or $include.Contains('%(')) { continue }
   $baseDir = Split-Path -Parent $gameProject.FullName
   $projectPath = if ([IO.Path]::IsPathRooted($include)) {
    [IO.Path]::GetFullPath($include)
   } else {
    [IO.Path]::GetFullPath((Join-Path $baseDir $include))
   }
   if (!(Test-Path -LiteralPath $projectPath -PathType Leaf)) {
    Write-Warning "ProjectReference target not found: $include (from $($gameProject.Name))"
    continue
   }
   $assembly = [IO.Path]::GetFileNameWithoutExtension($projectPath)
   [xml]$referencedXml = Get-Content -LiteralPath $projectPath -Raw
   $assemblyNode = $referencedXml.SelectSingleNode('//*[local-name()="AssemblyName"]')
   if ($null -ne $assemblyNode -and -not [string]::IsNullOrWhiteSpace($assemblyNode.InnerText) -and -not $assemblyNode.InnerText.Contains('$(')) {
    $assembly = $assemblyNode.InnerText.Trim()
   }
   $projectOwned["$assembly.dll"] = $projectPath
  }
 } catch { Write-Warning "Cannot inspect project references in $($gameProject.FullName): $_" }
}
# Source-owned assemblies: only accept a strong directory/name match, not
# a coincidental class name. This is a conservative prebuild heuristic.
# Do not treat a standalone recovery .csproj as active unless it is actually
# referenced by the main game project.
$sourceOwned = @{}
foreach ($name in $projectOwned.Keys) {
 $sourceOwned[$name] = "referenced recovery project: $($projectOwned[$name])"
 Write-Host "[XNA source recovery] $name => referenced project; exclude binary reference"
}
$gameProjects = @(Get-ChildItem -LiteralPath $GameRoot -Filter '*.csproj' -File)
foreach ($dllName in @('EasyStorage.dll','JTools.dll','LibNoise.Xna.dll','SkinnedModel.dll')) {
 $assemblyName = [IO.Path]::GetFileNameWithoutExtension($dllName)
 $candidateFolders = @((Join-Path $GameRoot $assemblyName))
 if ($assemblyName -eq 'LibNoise.Xna') { $candidateFolders += (Join-Path $GameRoot 'LibNoise\Xna') }
 if ($sourceOwned.ContainsKey($dllName)) { continue }
 foreach ($candidate in $candidateFolders) {
  if (!(Test-Path -LiteralPath $candidate -PathType Container)) { continue }
  $sourceFiles = @(Get-ChildItem -LiteralPath $candidate -Filter '*.cs' -File -Recurse -ErrorAction SilentlyContinue |
   Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' })
  if ($sourceFiles.Count -eq 0) { continue }
  # Default SDK projects include these files. Explicit Compile Remove or
  # EnableDefaultCompileItems=false makes the decision uncertain; keep the DLL.
  $canAssumeCompile = $false
  foreach ($gp in $gameProjects) {
   $rawProject = Get-Content -LiteralPath $gp.FullName -Raw
   if ($rawProject -match '<EnableDefaultCompileItems>\s*false\s*</EnableDefaultCompileItems>' -or
       $rawProject -match '<Compile\s+Remove=' -or
       $rawProject -match '<EnableDefaultItems>\s*false\s*</EnableDefaultItems>') { continue }
   if ($rawProject -match '<Project\s+Sdk=' -or $rawProject -match '<Project\s+[^>]*Sdk=') { $canAssumeCompile = $true; break }
  }
  if ($canAssumeCompile) {
   $sourceOwned[$dllName] = "$($sourceFiles.Count) C# files in $candidate"
   Write-Host "[XNA source recovery] $dllName => source-owned ($($sourceOwned[$dllName])); exclude binary reference"
   break
  }
 }
}
if (-not [string]::IsNullOrWhiteSpace($ExclusionsManifest)) {
 $excludeDir = Split-Path -Parent $ExclusionsManifest
 if ($excludeDir) { New-Item -ItemType Directory -Path $excludeDir -Force | Out-Null }
 $excludeTemp = "$ExclusionsManifest.tmp"
 [IO.File]::WriteAllLines($excludeTemp, [string[]]@($sourceOwned.Keys | Sort-Object | ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_) }), (New-Object Text.UTF8Encoding($false)))
 Move-Item -LiteralPath $excludeTemp -Destination $ExclusionsManifest -Force
}
# Treat the whole local dependency group as a unit. A DLL with no direct XNA
# references may still need its assembly identity changed (e.g. DigitalRune.Physics).
$folders = @($GameRoot, (Join-Path $GameRoot '584E07D1')) | Where-Object { Test-Path -LiteralPath $_ -PathType Container }
$inputs = @{}
foreach ($folder in $folders) {
 foreach ($dll in (Get-ChildItem -LiteralPath $folder -Filter '*.dll' -File)) {
  if ($sourceOwned.ContainsKey($dll.Name)) { continue }
  if ($externallyResolved.ContainsKey($dll.Name)) {
   Write-Host "[XNA prebuild] PRESERVE explicit external reference: $($dll.Name) => $($externallyResolved[$dll.Name])"
   continue
  }
  if (!$inputs.ContainsKey($dll.Name)) { $inputs[$dll.Name] = $dll.FullName }
 }
}
$manifestDir = Split-Path -Parent $Manifest
New-Item -ItemType Directory -Path $manifestDir -Force | Out-Null
if ($inputs.Count -eq 0) {
 [System.IO.File]::WriteAllText($Manifest, '', (New-Object System.Text.UTF8Encoding($false)))
 Write-Host '[XNA prebuild] No local DLLs to patch.'
 return
}
# Hash the COMPLETE group and tool inputs, so an unchanged DLL that depends on
# a changed DLL cannot silently reuse an obsolete strong-name reference.
$parts = New-Object System.Collections.Generic.List[string]
foreach ($name in ($inputs.Keys | Sort-Object)) {
 $parts.Add("$name=$((Get-FileHash -LiteralPath $inputs[$name] -Algorithm SHA256).Hash)")
}
foreach ($path in @($redirector, $fna, $stub)) {
 $parts.Add((Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash)
}
$sha = [System.Security.Cryptography.SHA256]::Create()
try {
 $bytes = [System.Text.Encoding]::UTF8.GetBytes(($parts -join '|'))
 $key = [BitConverter]::ToString($sha.ComputeHash($bytes)).Replace('-', '').Substring(0,24)
} finally { $sha.Dispose() }
$groupRoot = Join-Path $CacheRoot "xna-redirect\groups\$key"
$original = Join-Path $groupRoot 'Original'
$patched = Join-Path $groupRoot 'Patched'
$repaired = Join-Path $groupRoot 'Repaired'
$complete = Join-Path $groupRoot 'complete.txt'
$changed = New-Object System.Collections.Generic.List[string]
if (!(Test-Path -LiteralPath $complete)) {
 # A failed attempt is never considered a cache hit. Clean only this derived
 # content-addressed cache folder; original game assets are never touched.
 if (Test-Path -LiteralPath $groupRoot) { Remove-Item -LiteralPath $groupRoot -Recurse -Force }
 foreach ($folder in @($original, $patched)) { New-Item -ItemType Directory -Path $folder -Force | Out-Null }
 foreach ($name in ($inputs.Keys | Sort-Object)) {
  Copy-Item -LiteralPath $inputs[$name] -Destination (Join-Path $original $name)
 }
 $patchCount = 0
 foreach ($name in ($inputs.Keys | Sort-Object)) {
  $source = Join-Path $original $name
  $scan = & dotnet $redirector --mode scan --input $source 2>&1
  if ($LASTEXITCODE -ne 0) { Fail "Scan failed for $source : $($scan -join ' ')" }
  $hasXna = @($scan | Where-Object { $_ -match '^\s+Microsoft\.Xna\.Framework' }).Count -gt 0
  if (!$hasXna) { continue }
  Write-Host "[XNA prebuild] Patching $name (isolated dependency group)"
  $result = & dotnet $redirector --mode apply --input $source --fna $fna --netstub $stub --output $patched --strip-strong-name 2>&1
  $exitCode = $LASTEXITCODE
  $result | ForEach-Object { Write-Host $_ }
  if ($exitCode -ne 0 -or !(Test-Path -LiteralPath (Join-Path $patched $name))) { Fail "Patch failed for $source" }
  $patchCount++
 }
 # Always run group validation: some IL-only DLLs need architecture normalization
 # even when they have no direct XNA assembly references.
 Write-Host "[XNA prebuild] Repairing identities and checking architecture for $($inputs.Count) dependency DLL(s)"
 $result = & dotnet $redirector --mode repair-identities --input $original --patched $patched --output $repaired --strip-strong-name --normalize-architecture 2>&1
 $exitCode = $LASTEXITCODE
 $result | ForEach-Object { Write-Host $_ }
 if ($exitCode -ne 0) { Fail 'Assembly identity/architecture repair failed; no manifest published.' }
 foreach ($name in ($inputs.Keys | Sort-Object)) {
  $candidate = Join-Path $repaired $name
  if (!(Test-Path -LiteralPath $candidate)) { Fail "Missing repaired assembly: $name" }
  $before = (Get-FileHash -LiteralPath (Join-Path $original $name) -Algorithm SHA256).Hash
  $after = (Get-FileHash -LiteralPath $candidate -Algorithm SHA256).Hash
  if ($before -ne $after) { $changed.Add($candidate) }
 }
 # Publish only after ALL patching and repair steps succeed.
 [System.IO.File]::WriteAllLines($complete, [string[]]$changed, (New-Object System.Text.UTF8Encoding($false)))
} else {
 Write-Host "[XNA prebuild group cache hit] $key"
 $changed.AddRange([string[]](Get-Content -LiteralPath $complete | Where-Object { $_ }))
 foreach ($path in $changed) {
  if (!(Test-Path -LiteralPath $path -PathType Leaf)) { Fail "Cached assembly missing: $path" }
 }
}
# Manifest lists every changed assembly, including identity-only dependents.
# Atomic replacement prevents stale references surviving an unsuccessful run.
$temp = "$Manifest.tmp"
[System.IO.File]::WriteAllLines($temp, [string[]]$changed, (New-Object System.Text.UTF8Encoding($false)))
Move-Item -LiteralPath $temp -Destination $Manifest -Force
Write-Host "[XNA prebuild] $($changed.Count) group-validated DLL(s) ready for compiler and deployment"
