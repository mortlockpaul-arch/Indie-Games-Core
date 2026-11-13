#requires -Version 5.1
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
param(
    [Parameter(Mandatory = $true)][string]$Root,
    [string]$Game,
    [switch]$Recurse,
    [switch]$Force
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-ProjectFiles {
    $path = if ($Game) { Join-Path $Root $Game } else { $Root }
    if (-not (Test-Path -LiteralPath $path)) { throw "Path not found: $path" }
    if (Test-Path -LiteralPath $path -PathType Leaf) {
        if ([IO.Path]::GetExtension($path) -ne '.csproj') { throw 'Root must be a directory or .csproj file.' }
        return ,(Get-Item -LiteralPath $path)
    }
    return @(Get-ChildItem -LiteralPath $path -Filter '*.csproj' -File -Recurse:$Recurse)
}

function Get-SourceEntryPoints([string]$projectDir) {
    $files = @(Get-ChildItem -LiteralPath $projectDir -Filter '*.cs' -File -Recurse | Where-Object {
        $_.FullName -notmatch '[\\/](obj|bin|\.git)[\\/]'
    })
    $found = New-Object 'System.Collections.Generic.List[object]'
    foreach ($file in $files) {
        $source = [IO.File]::ReadAllText($file.FullName)
        # Conservative: only straightforward namespace/class declarations and Main methods.
        # A method is attributed to the innermost class whose opening brace precedes it.
        $tokens = [regex]::Matches($source, '(?m)\bnamespace\s+([A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*)\s*(;|\{)|\b(?:public\s+|internal\s+|private\s+|protected\s+|sealed\s+|abstract\s+|partial\s+|static\s+)*class\s+([A-Za-z_]\w*)\b|\b(?:public\s+|private\s+|internal\s+)?static\s+(?:void|int|(?:System\.Threading\.Tasks\.)?Task(?:\s*<\s*int\s*>)?)\s+Main\s*\(')
        $namespace = ''
        $fileScopedNamespace = ''
        $classes = New-Object 'System.Collections.Generic.List[object]'
        foreach ($token in $tokens) {
            if ($token.Groups[1].Success) {
                if ($token.Groups[2].Value -eq ';') { $fileScopedNamespace = $token.Groups[1].Value }
                else { $namespace = $token.Groups[1].Value }
            } elseif ($token.Groups[3].Success) {
                $classes.Add([pscustomobject]@{ Name = $token.Groups[3].Value; Position = $token.Index })
            } else {
                # Only accept a Main when the most recent class is unambiguous in this file.
                # Complex/nested source layouts should be handled manually.
                if ($classes.Count -eq 1) {
                    $ns = if ($fileScopedNamespace) { $fileScopedNamespace } else { $namespace }
                    $name = if ($ns) { "$ns.$($classes[0].Name)" } else { $classes[0].Name }
                    $found.Add([pscustomobject]@{ Type = $name; File = $file.FullName })
                } else {
                    Write-Warning "Ambiguous class context for Main in $($file.FullName); skipping this candidate."
                }
            }
        }
    }
    return @($found | Sort-Object Type -Unique)
}

$projects = @(Get-ProjectFiles)
if ($projects.Count -eq 0) { Write-Warning 'No .csproj files found.'; return }
$changed = 0; $skipped = 0
foreach ($project in $projects) {
    $raw = [IO.File]::ReadAllText($project.FullName)
    $startupMatches = [regex]::Matches($raw, '(?s)<StartupObject>\s*([^<]*?)\s*</StartupObject>')
    if ($startupMatches.Count -gt 1) {
        Write-Warning "$($project.Name): multiple StartupObject elements; skipping."
        $skipped++; continue
    }
    $current = if ($startupMatches.Count -eq 1) { $startupMatches[0].Groups[1].Value.Trim() } else { '' }
    $entries = @(Get-SourceEntryPoints $project.DirectoryName)
    if ($entries.Count -ne 1) {
        Write-Warning "$($project.Name): found $($entries.Count) unambiguous Main candidates; no change."
        if ($entries.Count -gt 0) { $entries | ForEach-Object { Write-Host "  Candidate: $($_.Type) [$($_.File)]" } }
        $skipped++; continue
    }
    $target = $entries[0].Type
    if ($current -eq $target) { Write-Host "OK: $($project.Name): $target"; continue }
    if (-not $current -and -not $Force) {
        Write-Host "SKIP: $($project.Name): StartupObject unset; use -Force to set it to $target"
        $skipped++; continue
    }
    if (-not $current -and $Force) {
        # Avoid inventing a property group for projects with complex conditional configurations.
        $group = [regex]::Match($raw, '(?s)<PropertyGroup(?:\s+[^>]*)?>')
        if (-not $group.Success) { Write-Warning "$($project.Name): no PropertyGroup; skipping."; $skipped++; continue }
        $replacement = $raw.Insert($group.Index + $group.Length, "`r`n    <StartupObject>$target</StartupObject>")
    } else {
        $replacement = $raw.Substring(0, $startupMatches[0].Index) + '<StartupObject>' + $target + '</StartupObject>' + $raw.Substring($startupMatches[0].Index + $startupMatches[0].Length)
    }
    if ($PSCmdlet.ShouldProcess($project.FullName, "Change StartupObject '$current' to '$target'")) {
        $backup = "$($project.FullName).startup-backup.$(Get-Date -Format 'yyyyMMdd-HHmmss-fff').bak"
        Copy-Item -LiteralPath $project.FullName -Destination $backup -ErrorAction Stop
        # Preserve UTF-8 BOM where present.
        $bytes = [IO.File]::ReadAllBytes($project.FullName)
        $bom = $bytes.Length -ge 3 -and $bytes[0] -eq 239 -and $bytes[1] -eq 187 -and $bytes[2] -eq 191
        $encoding = New-Object System.Text.UTF8Encoding($bom)
        [IO.File]::WriteAllText($project.FullName, $replacement, $encoding)
        Write-Host "FIXED: $($project.Name): $current -> $target (backup: $backup)" -ForegroundColor Green
        $changed++
    }
}
Write-Host "Startup Object Repair complete: $changed changed; $skipped skipped; $($projects.Count) projects inspected."
