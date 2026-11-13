[CmdletBinding()]
param(
    [string]$Root = 'D:\indie-game-archive',
    [string]$Output = 'D:\indie-build-cache\XnaApiAudit'
)
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'XnaApiArchiveAudit.csproj'
& dotnet run --project $project --configuration Release -- $Root $Output
if ($LASTEXITCODE -ne 0) { throw "Audit failed: exit code $LASTEXITCODE" }
Write-Host "Reports saved to $Output" -ForegroundColor Green
