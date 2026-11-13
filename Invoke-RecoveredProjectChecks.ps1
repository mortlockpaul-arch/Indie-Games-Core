[CmdletBinding()]
param(
 [string]$RecoveredRoot = 'D:\indie-game-archive\Recovered DLL Projects',
 [string]$Filter = '*',
 [switch]$Build
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $RecoveredRoot).ProviderPath
$failed = 0
foreach ($project in (Get-ChildItem -LiteralPath $root -File -Recurse -Filter '*.csproj' | Sort-Object FullName)) {
 $relative = $project.FullName.Substring($root.TrimEnd('\').Length + 1)
 if ($relative -notlike $Filter -or $relative -match '(^|\\)(bin|obj|\.git|DigitalRune\.Source)(\\|$)') { continue }
 try { [xml]$xml = Get-Content -LiteralPath $project.FullName -Raw }
 catch { Write-Warning "[INVALID XML] $($project.FullName): $_"; $failed++; continue }
 $framework = @($xml.SelectNodes('//*[local-name()="TargetFramework" or local-name()="TargetFrameworks" or local-name()="TargetFrameworkVersion"]') |
  ForEach-Object { $_.InnerText }) -join ';'
 Write-Host "[PROJECT] $framework | $($project.FullName)"
 if (!$Build) { continue }
 if ($relative -match '^_ILSpy Review\\' -or $project.BaseName -like '*.WindowsXna31' -or $framework -ne 'net9.0-windows') {
  Write-Host "[SKIP] Review or separate framework build profile: $relative"
  continue
 }
 & dotnet build $project.FullName -c Debug '-p:Platform=x64' --nologo
 if ($LASTEXITCODE -eq 0) { Write-Host "[PASS] $relative" }
 else { Write-Warning "[FAIL] $relative (exit $LASTEXITCODE)"; $failed++ }
}
if ($failed) { throw "$failed project check(s) failed." }
