# Run with -Apply to migrate. Default is a read-only plan.
[CmdletBinding()]
param(
 [Parameter(Mandatory)][string]$GameRoot,
 [string]$RecoveredRoot = '',
 [string]$Solution = 'C:\source\Indie-Games-Core\Indie-Games.slnx',
 [string]$IlSpyCmd = '',
 [string]$IlSpySettingsFile = '',
 [string]$RecoveryConfig = '',
 [switch]$Apply,
 [switch]$DecompileMissing
)
$ErrorActionPreference='Stop'
Set-StrictMode -Version Latest
$GameRoot = (Resolve-Path -LiteralPath $GameRoot).Path
if (!$RecoveredRoot) { $RecoveredRoot = Join-Path (Split-Path -Parent $GameRoot) 'Recovered DLL Projects' }
$gameName = Split-Path -Leaf $GameRoot
if (!(Test-Path -LiteralPath $Solution -PathType Leaf)) { throw "Solution not found: $Solution" }
$main = @(Get-ChildItem -LiteralPath $GameRoot -Filter '*.csproj' -File)
if ($main.Count -ne 1) { throw "Expected exactly one root game .csproj; found $($main.Count). Supply a game with one root project." }
$gameProject = $main[0].FullName
if (!$RecoveryConfig) { $RecoveryConfig = Join-Path $PSScriptRoot 'RecoveredDllSettings.json' }
$approvedByHash = @{}
$expectedVersion = ''
if (Test-Path -LiteralPath $RecoveryConfig -PathType Leaf) {
 $config = Get-Content -LiteralPath $RecoveryConfig -Raw | ConvertFrom-Json
 if (!$IlSpyCmd) { $IlSpyCmd = $config.IlSpyCmd }
 if (!$IlSpySettingsFile) { $IlSpySettingsFile = $config.IlSpySettingsFile }
 $expectedVersion = $config.IlSpyVersionLine
 foreach ($record in $config.ApprovedLibraries) {
  if (!$record.Sha256 -or $record.Sha256 -notmatch '^[0-9a-f]{64}$') { throw 'Each approved library needs a valid original DLL SHA-256.' }
  if ($approvedByHash.ContainsKey($record.Sha256)) { throw "Duplicate approved DLL hash: $($record.Sha256)" }
  $approvedByHash[$record.Sha256] = $record.Project
 }
}
$map = @(
 @{Name='EasyStorage'; Folder='EasyStorage'},
 @{Name='JTools'; Folder='JTools'},
 @{Name='LibNoise.Xna'; Folder='LibNoise\Xna'},
 @{Name='SkinnedModel'; Folder='SkinnedModel'}
)
# Discover all game-local DLLs, including those without recovered source directories.
# Previously this required an existing source folder, preventing first-time recovery.
$known = @{}
foreach ($entry in $map) { $known[$entry.Name] = $true }
foreach ($folder in @($GameRoot)) {
 if (!(Test-Path -LiteralPath $folder -PathType Container)) { continue }
 foreach ($candidateDll in @(Get-ChildItem -LiteralPath $folder -Filter '*.dll' -File)) {
  $name = $candidateDll.BaseName
  if ($known.ContainsKey($name)) { continue }
  $map += @{Name=$name; Folder=$name}
  $known[$name] = $true
 }
}
function RelativeTo([string]$from,[string]$to) {
 if ([IO.Path]::GetPathRoot($from) -ne [IO.Path]::GetPathRoot($to)) { return $to }
 $a = New-Object Uri (([IO.Path]::GetFullPath($from).TrimEnd('\','/') + [IO.Path]::DirectorySeparatorChar))
 $b = New-Object Uri ([IO.Path]::GetFullPath($to))
 return [Uri]::UnescapeDataString($a.MakeRelativeUri($b).ToString()).Replace('/','\')
}
function SaveXml([xml]$doc,[string]$path) {
 $settings=New-Object Xml.XmlWriterSettings
 $settings.Indent=$true
 $settings.Encoding=New-Object Text.UTF8Encoding($false)
 $writer=[Xml.XmlWriter]::Create($path,$settings)
 try { $doc.Save($writer) } finally { $writer.Dispose() }
}
function EnsureGameReference([string]$projectPath) {
 # Add ProjectReference; never remove any original game source outside the recovered tree.
 [xml]$xml=Get-Content -LiteralPath $gameProject -Raw
 $relative=RelativeTo (Split-Path -Parent $gameProject) $projectPath
 $existing=@($xml.SelectNodes('//*[local-name()="ProjectReference"]') | Where-Object { $_.GetAttribute('Include') -eq $relative })
 if($existing.Count -eq 0) {
  $group=$xml.CreateElement('ItemGroup')
  $reference=$xml.CreateElement('ProjectReference')
  $reference.SetAttribute('Include',$relative)
  [void]$group.AppendChild($reference)
  [void]$xml.DocumentElement.AppendChild($group)
  if (!(Test-Path -LiteralPath "$gameProject.recovered-backup")) { Copy-Item -LiteralPath $gameProject -Destination "$gameProject.recovered-backup" }
  SaveXml $xml $gameProject
 }
}
function ResolveProjectItemPath([string]$value) {
 if (!$value -or $value -match '[\$@%][(]|[;*?]') { return }
 return [IO.Path]::GetFullPath([IO.Path]::Combine($GameRoot, $value))
}

function SetApprovedReference([string]$projectPath, [string]$localDirectory, [string]$dll, [string]$hash) {
 [xml]$xml = Get-Content -LiteralPath $gameProject -Raw
 $assembly = [Reflection.AssemblyName]::GetAssemblyName($dll).Name
 $prefix = [IO.Path]::GetFullPath($localDirectory).TrimEnd('\') + '\'
 $approvedRef = $null
 $superseded = @()
 foreach ($node in $xml.SelectNodes('/*/*[local-name()="ItemGroup"]/*[@Include]')) {
  $include = $node.GetAttribute('Include')
  if ($node.LocalName -eq 'ProjectReference') {
   $resolved = ResolveProjectItemPath $include
   if ($resolved -eq $projectPath) {
    $output = $node.SelectSingleNode('./*[local-name()="ReferenceOutputAssembly"]')
    if ($node.HasAttribute('Condition') -or $node.ParentNode.HasAttribute('Condition') -or ($output -and $output.InnerText -eq 'false')) {
     throw "Review conditional or disabled approved reference: $include"
    }
    $approvedRef = $node
   } elseif ($resolved -and $resolved.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) {
    $superseded += $node
   }
  }
  if ($node.LocalName -eq 'Reference' -and (($include -split ',')[0].Trim() -in @($assembly, (Split-Path -Leaf $dll)))) {
   $hint = $node.SelectSingleNode('./*[local-name()="HintPath"]')
   $hintPath = if ($hint) { ResolveProjectItemPath $hint.InnerText.Trim() }
   if ($hint -and $hintPath -ne $dll -and
       (!$hintPath -or !(Test-Path -LiteralPath $hintPath -PathType Leaf) -or
        (Get-FileHash -LiteralPath $hintPath -Algorithm SHA256).Hash -ne $hash)) {
    throw "Review competing DLL reference for $assembly in ${gameProject}: $($hint.InnerText)"
   }
   $superseded += $node
  }
 }
 foreach ($node in $superseded) {
  $include = $node.GetAttribute('Include')
  if ($node.HasAttribute('Condition') -or $node.ParentNode.HasAttribute('Condition')) { throw "Review conditional reference: $include" }
  Write-Host "[approved] Replace $include -> $projectPath"
 }
 if (!$Apply -or ($approvedRef -and $superseded.Count -eq 0)) { return }
 foreach ($node in $superseded) { [void]$node.ParentNode.RemoveChild($node) }
 if (!$approvedRef) {
  $namespace = $xml.DocumentElement.NamespaceURI
  $group = $xml.CreateElement('ItemGroup', $namespace)
  $node = $xml.CreateElement('ProjectReference', $namespace)
  $node.SetAttribute('Include', (RelativeTo $GameRoot $projectPath))
  [void]$group.AppendChild($node)
  [void]$xml.DocumentElement.AppendChild($group)
 }
 $backup = "$gameProject.before-approved-library.$([guid]::NewGuid().ToString('N')).bak"
 Copy-Item -LiteralPath $gameProject -Destination $backup
 try { SaveXml $xml $gameProject }
 catch { Copy-Item -LiteralPath $backup -Destination $gameProject -Force; throw }
}

$script:ilspyOptions = @()
function InitializeConfiguredIlSpy {
 if ($script:ilspyOptions.Count -gt 0) { return }
 if (!$IlSpyCmd -or ![IO.Path]::IsPathRooted($IlSpyCmd) -or !(Test-Path -LiteralPath $IlSpyCmd -PathType Leaf)) {
  throw "Set IlSpyCmd to the absolute path of the configured CLI in $RecoveryConfig"
 }
 if (!$IlSpySettingsFile -or ![IO.Path]::IsPathRooted($IlSpySettingsFile) -or !(Test-Path -LiteralPath $IlSpySettingsFile -PathType Leaf)) {
  throw "Set IlSpySettingsFile to the absolute path of your ILSpy settings XML in $RecoveryConfig"
 }
 $options = @('--ilspy-settingsfile', $IlSpySettingsFile, '--disable-updatecheck')
 $version = @(& $IlSpyCmd --version --disable-updatecheck)
 if ($LASTEXITCODE -ne 0 -or !$expectedVersion -or $expectedVersion -cnotin $version) {
  throw "ILSpy version check failed. Set IlSpyVersionLine to the exact validated version line. Actual: $($version -join ' / ')"
 }
 $helpText = (& $IlSpyCmd --help --disable-updatecheck) -join "`n"
 if ($LASTEXITCODE -ne 0 -or $helpText -notmatch '--ilspy-settingsfile') {
  throw 'The configured ILSpy CLI cannot apply this settings file.'
 }
 Write-Host "[ILSpy] $IlSpyCmd | $expectedVersion | Settings: $IlSpySettingsFile"
 $script:ilspyOptions = $options
}

$results = @()
$approvedLocalDirs = @()
$vendorProjectMigration = $false
foreach($entry in $map) {
 $name=$entry.Name
 $source=Join-Path $GameRoot $entry.Folder
 $dll = @((Join-Path $GameRoot "$name.dll")) |
  Where-Object { Test-Path -LiteralPath $_ -PathType Leaf } | Select-Object -First 1
 $sourceFiles = @(if (Test-Path -LiteralPath $source -PathType Container) {
  Get-ChildItem -LiteralPath $source -Filter '*.cs' -Recurse -File |
   Where-Object { $_.FullName -notmatch '[\/](obj|bin)[\/]' }
 })
 $destination=Join-Path (Join-Path $RecoveredRoot $gameName) $name
 $projectPath=Join-Path $destination "$name.csproj"
 if($sourceFiles.Count -eq 0 -and !$dll -and !(Test-Path -LiteralPath $projectPath -PathType Leaf)) { continue }
 if ($dll -and $approvedByHash.Count -gt 0) {
  $hash = (Get-FileHash -LiteralPath $dll -Algorithm SHA256).Hash
  if ($approvedByHash.ContainsKey($hash)) {
   $approved = $approvedByHash[$hash]
   if (!$approved -or ![IO.Path]::IsPathRooted($approved) -or [IO.Path]::GetExtension($approved) -ne '.csproj' -or !(Test-Path -LiteralPath $approved -PathType Leaf)) {
    throw "Approved project for $name is missing or invalid: $approved"
   }
   $approved = [IO.Path]::GetFullPath($approved)
   if ($approved.StartsWith([IO.Path]::GetFullPath($destination).TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw "Approved project must live outside the per-game recovery directory: $approved"
   }
   Write-Host "[approved] $name -> $approved"
   SetApprovedReference $approved $destination $dll $hash
   $approvedLocalDirs += [IO.Path]::GetFullPath($destination).TrimEnd('\') + '\'
   continue
  }
 }
 $review = Join-Path (Join-Path (Join-Path $RecoveredRoot '_ILSpy Review') $gameName) $name
 $alreadyRecovered = Test-Path -LiteralPath $projectPath -PathType Leaf
 if ($alreadyRecovered) {
  $action = 'already recovered; keep existing project'
 } elseif ($sourceFiles.Count -gt 0) {
  $action = 'move existing source'
 } elseif ($DecompileMissing) {
  $action = 'decompile DLL into review folder'
  $projectPath = $review
 } else {
  $action = 'DLL only; use -DecompileMissing to recover'
 }
 Write-Host "[$name] $action; source=$($sourceFiles.Count); output=$projectPath"
 $results += [pscustomobject]@{Assembly=$name;Action=$action;Files=$sourceFiles.Count;Destination=$projectPath}
 if ($alreadyRecovered) {
  if ($Apply) { $vendorProjectMigration = $true; EnsureGameReference $projectPath; Write-Host "[existing] $name -> $projectPath (preserved; FNA references audited after migration)" }
  continue
 }
 if (!$Apply -or ($sourceFiles.Count -eq 0 -and !$DecompileMissing)) { continue }
 if ($sourceFiles.Count -eq 0) {
  if (Test-Path -LiteralPath $review) { Write-Host "[review] Existing ILSpy output: $review"; continue }
  InitializeConfiguredIlSpy
  $staging = "$review.$([guid]::NewGuid().ToString('N')).tmp"
  New-Item -ItemType Directory -Path $staging -Force | Out-Null
  try {
   $references = @((Split-Path -Parent $dll), $GameRoot) | Select-Object -Unique
   $arguments = @($script:ilspyOptions) + @('-p', '-o', $staging)
   foreach ($reference in $references) { $arguments += @('-r', $reference) }
   Write-Host "[ILSpy] $dll | References: $($references -join ' | ')"
   & $IlSpyCmd @arguments $dll
   if ($LASTEXITCODE -ne 0) { throw "ILSpy failed for $name (exit $LASTEXITCODE)" }
   $generated = @(Get-ChildItem -LiteralPath $staging -Filter '*.csproj' -File)
   if ($generated.Count -ne 1) { throw "ILSpy generated $($generated.Count) projects for $name; expected one." }
   Rename-Item -LiteralPath $staging -NewName (Split-Path -Leaf $review)
   Write-Host "[review] Build and verify before registering: $review"
  } finally {
   if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
  }
  continue
 }
 $vendorProjectMigration = $true
 if(Test-Path -LiteralPath $destination) { throw "Destination exists; refusing to overwrite: $destination" }
 New-Item -ItemType Directory -Path $destination -Force | Out-Null
 $sourceLeaf = Split-Path -Leaf $source
 Move-Item -LiteralPath $source -Destination (Join-Path $destination $sourceLeaf)
 if(!(Test-Path -LiteralPath $projectPath)) {
  $proj = @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net9.0-windows</TargetFramework>
    <EnableDefaultCompileItems>true</EnableDefaultCompileItems>
    <GenerateAssemblyInfo>false</GenerateAssemblyInfo>
    <AssemblyName>ASSEMBLY_PLACEHOLDER</AssemblyName>
    <Nullable>disable</Nullable>
  </PropertyGroup>
</Project>
'@.Replace('ASSEMBLY_PLACEHOLDER',$name)
  [IO.File]::WriteAllText($projectPath,$proj,(New-Object Text.UTF8Encoding($false)))
 }
 EnsureGameReference $projectPath
 Write-Host "[migrated] $name -> $projectPath (game project updated)"
}

$recoveredGameRoot = Join-Path $RecoveredRoot $gameName
$available = @(if (Test-Path -LiteralPath $recoveredGameRoot -PathType Container) {
 Get-ChildItem -LiteralPath $recoveredGameRoot -Recurse -File -Filter '*.csproj' | Where-Object {
   $fullName = $_.FullName
   $_.FullName -notmatch '[\\/](bin|obj)[\\/]' -and @($approvedLocalDirs | Where-Object { $fullName.StartsWith($_, [StringComparison]::OrdinalIgnoreCase) }).Count -eq 0
  }
})
if (!(Test-Path -LiteralPath $Solution -PathType Leaf)) { throw "Solution not found: $Solution" }
if ([IO.Path]::GetExtension($Solution) -ne '.slnx') { throw 'Recovered folder registration requires a .slnx solution.' }
[xml]$solutionXml = Get-Content -LiteralPath $Solution -Raw
$solutionDir = Split-Path -Parent $Solution
$folderName = "/Recovered Libraries/By game/$gameName/"
# Preserve existing correctly grouped aliases (e.g. Avatar Legends).
$members = @{}
foreach ($node in @($solutionXml.SelectNodes('//*[local-name()="Project"][@Path]'))) {
 $path = $node.GetAttribute('Path')
 if (![IO.Path]::IsPathRooted($path)) { $path = Join-Path $solutionDir $path }
 $members[[IO.Path]::GetFullPath($path)] = $node
}
$changes = @($available | Where-Object { !$members.ContainsKey($_.FullName) })
foreach ($project in $available) {
 if (@($changes | ForEach-Object { $_.FullName }) -contains $project.FullName) { Write-Host "[SOLUTION] Register/relocate: $($project.FullName) -> $folderName" }
 else { Write-Host "[SOLUTION] Already registered: $($project.FullName)" }
}
if ($Apply) {
 $recoveredGameRoot = Join-Path $RecoveredRoot $gameName
 $recoveredProjects = @(if (Test-Path -LiteralPath $recoveredGameRoot -PathType Container) {
  Get-ChildItem -LiteralPath $recoveredGameRoot -Recurse -File -Filter '*.csproj'
 })
 if ($recoveredProjects.Count -eq 0) {
  Write-Warning "No recovered projects were produced for $gameName; skipping FNA/NetStub reference repair."
  if ($results.Count -eq 0) { Write-Warning 'No game-local DLLs or recoverable source directories were found.' }
  return
 }
 Write-Host "[SUMMARY] DLL RECOVERY: $($recoveredProjects.Count) recovered project(s) available under $recoveredGameRoot"
 $repairScript = Join-Path $PSScriptRoot 'Repair-RecoveredDllReferences.ps1'
 if ($vendorProjectMigration -and $approvedLocalDirs.Count -eq 0) {
  if (-not (Test-Path -LiteralPath $repairScript -PathType Leaf)) {
   throw "Missing recovered-project reference helper: $repairScript"
  }
  & $repairScript -GameRoot $GameRoot -RecoveredRoot $RecoveredRoot -TargetFramework 'net9.0-windows'
  if (-not $?) { throw 'Recovered-project FNA reference repair failed.' }
 } elseif ($vendorProjectMigration) { Write-Warning 'Review FNA references in remaining per-game libraries. The legacy audit can reintroduce superseded dependencies in those projects.' }
 if ($changes.Count -gt 0) {
  $previous = [IO.File]::ReadAllBytes($Solution)
  $backup = "$Solution.before-recovered-folders.$(Get-Date -Format 'yyyyMMdd-HHmmss-fff').bak"
  Copy-Item -LiteralPath $Solution -Destination $backup
  try {
   foreach ($project in $changes) {
    $destinationFolder = $folderName
    $suffix = 1
    while ($true) {
     $target = @($solutionXml.SelectNodes('/Solution/Folder') | Where-Object { $_.GetAttribute('Name') -eq $destinationFolder }) | Select-Object -First 1
     if (!$target) {
      $target = $solutionXml.CreateElement('Folder')
      $target.SetAttribute('Name', $destinationFolder)
      [void]$solutionXml.DocumentElement.AppendChild($target)
      break
     }
     $collision = @($target.SelectNodes('Project') | Where-Object {
      [IO.Path]::GetFileNameWithoutExtension($_.GetAttribute('Path')) -eq $project.BaseName
     }).Count -gt 0
     if (!$collision) { break }
     $suffix++
     $destinationFolder = "$folderName" + "Additional projects $suffix/"
    }
    $node = $solutionXml.CreateElement('Project')
    $node.SetAttribute('Path', $project.FullName.Replace('\','/'))
    [void]$target.AppendChild($node)
   }
   $solutionXml.Save($Solution)
  } catch { [IO.File]::WriteAllBytes($Solution, $previous); throw }
  Write-Host "[SOLUTION] Registered/relocated $($changes.Count) project(s) under $folderName"
 } else { Write-Host '[SOLUTION] All discovered recovered projects already correctly grouped.' }


}

foreach ($result in $results) {
 Write-Host "[$($result.Assembly)] $($result.Action) | Files: $($result.Files)"
 Write-Host "  Destination: $($result.Destination)"
}
if(!$Apply) { Write-Host 'PREVIEW ONLY: nothing moved or changed. Re-run with -Apply after reviewing.' }
Write-Warning 'XNA API fixes may still be required before recovered projects compile. Original DLLs are preserved.'
