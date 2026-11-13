[CmdletBinding()]
param(
 [string]$RecoveredRoot = 'D:\indie-game-archive\Recovered DLL Projects',
 [string]$Solution = 'C:\source\Indie-Games-Core\Indie-Games.slnx',
 [switch]$Apply
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $RecoveredRoot).ProviderPath.TrimEnd('\', '/')
$solutionPath = (Resolve-Path -LiteralPath $Solution).ProviderPath
$solutionDir = Split-Path -Parent $solutionPath
$xml = New-Object System.Xml.XmlDocument
$xml.Load($solutionPath)
if ($xml.DocumentElement.Name -ne 'Solution' -or [IO.Path]::GetExtension($solutionPath) -ne '.slnx') {
 throw 'Select a .slnx solution.'
}
$existing = @{}
foreach ($node in $xml.SelectNodes('//Project[@Path]')) {
 $path = $node.GetAttribute('Path').Replace('/', '\')
 if (![IO.Path]::IsPathRooted($path)) { $path = Join-Path $solutionDir $path }
 $existing[[IO.Path]::GetFullPath($path)] = $node
}
$folders = @{}
foreach ($node in $xml.SelectNodes('/Solution/Folder[@Name]')) {
 $folders[$node.GetAttribute('Name')] = $node
}
$added = 0
foreach ($project in (Get-ChildItem -LiteralPath $root -Filter '*.csproj' -Recurse -File | Sort-Object FullName)) {
 if ($existing.ContainsKey($project.FullName)) { continue }
 $parts = $project.FullName.Substring($root.Length + 1) -split '[\\/]'
 if ($parts.Length -lt 2 -or @($parts | Where-Object { $_ -in @('bin','obj','.git','584E07D1','584E07D2') }).Count) { continue }
 $review = $parts[0] -eq '_ILSpy Review'
 $groupedByGame = $parts[0] -eq 'By Game'
 if (($review -or $groupedByGame) -and $parts.Length -lt 3) { continue }
 $game = if ($review -or $groupedByGame) { $parts[1] } else { $parts[0] }
 $windows = $project.BaseName -like '*.WindowsXna31'
 $folderName = "/Recovered Libraries/$game/"
 if ($review) { $folderName += 'Under Review/' }
 if ($windows) { $folderName += 'Windows XNA 3.1/' }
 if (!$folders.ContainsKey($folderName)) {
  $folder = $xml.CreateElement('Folder')
  $folder.SetAttribute('Name', $folderName)
  [void]$xml.DocumentElement.AppendChild($folder)
  $folders[$folderName] = $folder
 }
 $node = $xml.CreateElement('Project')
 $node.SetAttribute('Path', $project.FullName.Replace('\', '/'))
 if ($review -or $windows) {
  $build = $xml.CreateElement('Build')
  $build.SetAttribute('Project', 'false')
  [void]$node.AppendChild($build)
 }
 [void]$folders[$folderName].AppendChild($node)
 $existing[$project.FullName] = $node
 $added++
 Write-Host "[SOLUTION] $folderName $($project.Name)"
}
if (!$added) { Write-Host '[SOLUTION] All recovered projects are present.'; return }
if (!$Apply) { Write-Host "[SOLUTION] Preview: $added project(s) to add. Run with -Apply to save."; return }
$temp = "$solutionPath.$([Guid]::NewGuid().ToString('N')).tmp"
try {
 $xml.Save($temp)
 $backup = "$solutionPath.before-recovery.$(Get-Date -Format 'yyyyMMdd-HHmmss-fff').bak"
 [IO.File]::Replace($temp, $solutionPath, $backup)
 Write-Host "[SOLUTION] Added $added project(s). Backup: $backup"
} finally {
 if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp -Force }
}
