#Requires -Version 5.1
[CmdletBinding(SupportsShouldProcess, DefaultParameterSetName = "Cleanup")]
param(
    [Parameter(Mandatory, ParameterSetName = 'Cleanup')]
    [ValidatePattern('^[a-fA-F0-9]{40}$')]
    [string[]]$RemoveInfoHash,

    [Parameter(ParameterSetName = 'Cleanup')]
    [ValidatePattern('^[a-fA-F0-9]{40}$')]
    [string]$KeepInfoHash,

    [Parameter(Mandatory, ParameterSetName = 'List')]
    [string]$ListPath,

    [string]$PreviewPath,

    [string]$Repository = 'mortlockpaul-arch/Indie-Games-Catalogue',
    [Parameter(ParameterSetName = 'Cleanup')]
    [switch]$Publish
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
if ($Repository -notmatch '^[a-zA-Z0-9_.-]+/[a-zA-Z0-9_.-]+$') {
    throw 'Use the owner/repository form for Repository.'
}
$hashes = @($RemoveInfoHash | ForEach-Object { $_.ToLowerInvariant() } | Sort-Object -Unique)
if ($KeepInfoHash -and $hashes -contains $KeepInfoHash) {
    throw 'The snapshot to keep cannot also be selected for removal.'
}

function Invoke-Cli([string]$Command, [string[]]$Arguments) {
    $output = & $Command @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Command failed with exit code $LASTEXITCODE." }
    $output
}

$metadata = Invoke-Cli gh @('repo', 'view', $Repository, '--json', 'defaultBranchRef,viewerPermission') | ConvertFrom-Json
$base = $metadata.defaultBranchRef.name
if (-not $base) { throw 'The repository has no default branch.' }
if ($Publish -and $metadata.viewerPermission -notin @('ADMIN', 'MAINTAIN', 'WRITE')) {
    throw "Publishing requires write access to $Repository."
}

if ($PSCmdlet.ParameterSetName -eq 'List') {
    $listingFolder = Join-Path ([IO.Path]::GetTempPath()) ('catalogue-list-' + [Guid]::NewGuid().ToString('N'))
    try {
        Invoke-Cli gh @('repo', 'clone', $Repository, $listingFolder, '--', '--branch', $base, '--depth', '1') | Out-Host
        $rows = @(foreach ($file in Get-ChildItem -LiteralPath (Join-Path $listingFolder 'entries') -File -Filter '*.json') {
            if ($file.BaseName -notmatch '^[a-fA-F0-9]{40}$') { continue }
            $entry = Get-Content -LiteralPath $file.FullName -Raw -Encoding UTF8 | ConvertFrom-Json
            $projects = @($entry.PSObject.Properties['Projects'] | ForEach-Object Value | ForEach-Object { $_ })
            if ($projects.Count -ne 1 -or
                ($projects[0].PSObject.Properties['InfoHash'] | ForEach-Object Value) -ne $file.BaseName) { continue }
            $project = $projects[0]
            [pscustomobject]@{
                Hash = $file.BaseName.ToLowerInvariant()
                Title = $project.Name
                Kind = $project.PackageKind
                Version = [string]($project.PSObject.Properties['PackageVersion'] | ForEach-Object Value)
            }
        })
        [IO.File]::WriteAllText($ListPath, (ConvertTo-Json -InputObject $rows -Depth 3 -Compress))
    }
    finally {
        if (Test-Path -LiteralPath $listingFolder) { Remove-Item -LiteralPath $listingFolder -Recurse -Force }
    }
    return
}

function Get-Entry([string]$Hash) {
    $encoded = Invoke-Cli gh @('api', '--method', 'GET',
        "repos/$Repository/contents/entries/$Hash.json", '-f', "ref=$base", '--jq', '.content')
    $entry = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String(($encoded -join ''))) | ConvertFrom-Json
    $projects = @($entry.Projects)
    if ($projects.Count -ne 1 -or $projects[0].InfoHash -ne $Hash) {
        throw "Catalogue entry does not match hash $Hash."
    }
    $projects[0]
}

$keeper = if ($KeepInfoHash) { Get-Entry ($KeepInfoHash.ToLowerInvariant()) }
$preview = foreach ($hash in $hashes) {
    $project = Get-Entry $hash
    if ($keeper -and ($project.Name -ne $keeper.Name -or $project.PackageKind -ne $keeper.PackageKind)) {
        throw "Snapshot $hash is for a different game or package type than the selected keeper."
    }
    $item = [pscustomobject]@{
        Hash = $hash
        Title = $project.Name
        Kind = $project.PackageKind
        Version = $project.PSObject.Properties['PackageVersion'] | ForEach-Object Value
    }
    Write-Host "Remove globally: $($item.Title) | $($item.Kind) | $($item.Version) | $hash"
    $item
}
if ($keeper) { Write-Host "Keep: $($keeper.Name) | $($keeper.PackageKind) | $KeepInfoHash" }
if ($PreviewPath -and -not $Publish) {
    $summary = @(foreach ($item in $preview) {
        "Remove $($item.Title) | $($item.Kind) | $($item.Version) | $($item.Hash)"
    })
    if ($keeper) { $summary += "Keep $($keeper.Name) | $($keeper.PackageKind) | $KeepInfoHash" }
    [IO.File]::WriteAllText($PreviewPath, (ConvertTo-Json -InputObject $summary -Compress))
}
if (-not $Publish) { Write-Host 'Preview only. Add -Publish to open a removal pull request.'; return }
if (-not $PSCmdlet.ShouldProcess($Repository, "Open a pull request removing $($hashes.Count) snapshot(s)")) { return }

$branch = 'catalogue-cleanup-' + [Guid]::NewGuid().ToString('N')
$folder = Join-Path ([IO.Path]::GetTempPath()) $branch
try {
    Invoke-Cli gh @('repo', 'clone', $Repository, $folder, '--', '--branch', $base, '--depth', '1') | Out-Host
    Invoke-Cli git @('-C', $folder, 'switch', '-c', $branch) | Out-Host
    foreach ($item in $preview) {
        $relative = "entries/$($item.Hash).json"
        $onDisk = Get-Content -LiteralPath (Join-Path $folder $relative) -Raw -Encoding UTF8 | ConvertFrom-Json
        $projects = @($onDisk.Projects)
        if ($projects.Count -ne 1 -or $projects[0].InfoHash -ne $item.Hash -or
            $projects[0].Name -cne $item.Title -or $projects[0].PackageKind -cne $item.Kind -or
            ($projects[0].PSObject.Properties['PackageVersion'] | ForEach-Object Value) -cne $item.Version) {
            throw "Entry changed after preview: $relative. Preview again."
        }
        Invoke-Cli git @('-C', $folder, 'rm', '--', $relative) | Out-Host
    }
    if ($KeepInfoHash -and -not (Test-Path -LiteralPath (Join-Path $folder "entries/$($KeepInfoHash.ToLowerInvariant()).json") -PathType Leaf)) {
        throw 'The snapshot to keep disappeared after preview.'
    }
    $body = @('Remove these approved snapshot entries from the global catalogue:', '') +
        @($hashes | ForEach-Object { "- $_" })
    if ($KeepInfoHash) { $body += @('', "Keep snapshot $KeepInfoHash.") }
    $bodyFile = Join-Path $folder 'cleanup-pr.txt'
    [IO.File]::WriteAllLines($bodyFile, [string[]]$body)
    Invoke-Cli git @('-C', $folder, 'commit', '-m', 'Remove obsolete catalogue snapshots') | Out-Host
    Invoke-Cli git @('-C', $folder, 'push', 'origin', "HEAD:refs/heads/$branch") | Out-Host
    Invoke-Cli gh @('pr', 'create', '--repo', $Repository, '--base', $base, '--head', $branch,
        '--title', 'Remove obsolete catalogue snapshots', '--body-file', $bodyFile)
    Write-Host 'Global removal takes effect after this pull request merges and the catalogue publishes.'
}
finally {
    if (Test-Path -LiteralPath $folder) { Remove-Item -LiteralPath $folder -Recurse -Force }
}
