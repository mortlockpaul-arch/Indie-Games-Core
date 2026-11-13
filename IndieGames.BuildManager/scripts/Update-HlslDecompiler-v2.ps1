#requires -Version 5.1
[CmdletBinding(SupportsShouldProcess = $true, ConfirmImpact = 'Medium')]
param(
    [string]$Root = 'C:\source\Indie-Games-Core',
    [switch]$CheckOnly,
    [switch]$Apply,
    [switch]$SkipTests,
    [string]$Configuration = 'Release'
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repo = Join-Path $Root 'external\HlslDecompiler'
$patchDir = Join-Path $Root 'patches\HlslDecompiler'
$patch = Join-Path $patchDir 'newline-tests.patch'
$comparer = Join-Path $patchDir 'NewlineStringComparer.cs'
$testProjectRelative = 'HlslDecompiler.Tests\HlslDecompiler.Tests.csproj'
$reportDir = Join-Path $Root 'artifacts\hlsl-test-reports'

# Windows PowerShell 5.1 turns native stderr redirected through 2>&1 into
# ErrorRecord objects under ErrorActionPreference=Stop. Capture stdout only;
# let Git's informational stderr go directly to the console.
function Invoke-Git([string]$Directory, [string[]]$Arguments) {
    $output = & git -C $Directory @Arguments
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) {
        throw "git $($Arguments -join ' ') failed with exit code $exitCode"
    }
    return $output
}
function Test-Git([string]$Directory, [string[]]$Arguments) {
    # git apply --check emits useful diagnostics on stderr; avoid PS 5.1
    # NativeCommandError by temporarily allowing native stderr records.
    $previousPreference = $ErrorActionPreference
    try {
        $ErrorActionPreference = 'Continue'
        & git -C $Directory @Arguments 2>$null 1>$null
        return ($LASTEXITCODE -eq 0)
    } finally {
        $ErrorActionPreference = $previousPreference
    }
}
function Apply-Compatibility([string]$Directory) {
    if (Test-Path -LiteralPath $patch) {
        if (Test-Git $Directory @('apply','--check',$patch)) {
            Invoke-Git $Directory @('apply',$patch) | Out-Null
            Write-Host 'Applied compatibility patch.' -ForegroundColor Green
        } elseif (Test-Git $Directory @('apply','--reverse','--check',$patch)) {
            Write-Host 'Compatibility patch already present.' -ForegroundColor Yellow
        } else {
            throw 'Compatibility patch conflicts with upstream. No changes made to the live submodule.'
        }
    }
    if (Test-Path -LiteralPath $comparer) {
        $destination = Join-Path $Directory 'HlslDecompiler.Tests\NewlineStringComparer.cs'
        Copy-Item -LiteralPath $comparer -Destination $destination -Force
    }
}
function Run-Tests([string]$Directory) {
    if ($SkipTests) { Write-Warning 'Tests skipped at user request.'; return }
    New-Item -ItemType Directory -Path $reportDir -Force | Out-Null
    $name = 'hlsl-update-' + (Get-Date -Format 'yyyyMMdd-HHmmss') + '.trx'
    $project = Join-Path $Directory $testProjectRelative
    Write-Host "Running NUnit tests: $project" -ForegroundColor Cyan
    & dotnet test $project -c $Configuration --logger "trx;LogFileName=$name" --results-directory $reportDir --verbosity quiet
    if ($LASTEXITCODE -ne 0) { throw "Tests failed. Report directory: $reportDir" }
    Write-Host "Tests passed. TRX: $(Join-Path $reportDir $name)" -ForegroundColor Green
}

if (-not (Test-Path -LiteralPath $repo)) { throw "Submodule missing: $repo" }
if (-not (Test-Path -LiteralPath (Join-Path $repo '.git'))) { throw "Not a Git submodule: $repo" }
if (-not (Test-Path -LiteralPath $patch)) { throw "Missing compatibility patch: $patch" }
if (-not (Test-Path -LiteralPath $comparer)) { throw "Missing comparer backup: $comparer" }
$old = ([string](Invoke-Git $repo @('rev-parse','HEAD'))).Trim()
$remote = ([string](Invoke-Git $repo @('remote','get-url','origin'))).Trim()
Write-Host "Upstream: $remote"
Write-Host "Current:  $old"
# Fetch is a network/ref update, not a change to the working tree.
# CheckOnly must be noninteractive; WhatIf must not fetch at all.
if ($WhatIfPreference) {
    Write-Host 'WhatIf: Would fetch origin/master, compare revisions, and validate an update if requested.'
    return
}
if (-not $CheckOnly -and -not $PSCmdlet.ShouldProcess($repo, 'Fetch upstream and inspect available update')) { return }
Invoke-Git $repo @('fetch','--no-tags','origin','master') | Out-Null
$target = ([string](Invoke-Git $repo @('rev-parse','FETCH_HEAD'))).Trim()
Write-Host "Upstream: $target"
if ($old -eq $target) { Write-Host 'Already at latest upstream master. Local test fixes remain untouched.' -ForegroundColor Green; return }
Write-Host 'Upstream has a new commit.' -ForegroundColor Cyan
if ($CheckOnly -or -not $Apply) {
    Write-Host 'No files changed. Use -Apply to validate the update in a temporary worktree.'
    return
}

# Validate everything away from the live submodule before touching its files.
$temp = Join-Path ([IO.Path]::GetTempPath()) ('HlslDecompiler-update-' + [guid]::NewGuid().ToString('N'))
$worktreeAdded = $false
try {
    if (-not $PSCmdlet.ShouldProcess($repo, "Validate upstream $target in temporary worktree")) { return }
    Invoke-Git $repo @('worktree','add','--detach',$temp,$target) | Out-Null
    $worktreeAdded = $true
    Apply-Compatibility $temp
    Run-Tests $temp

    # A dirty live checkout is deliberately not reset, stashed, or overwritten.
    $status = @(Invoke-Git $repo @('status','--porcelain','--untracked-files=no'))
    $untracked = @(Invoke-Git $repo @('ls-files','--others','--exclude-standard'))
    if ($status.Count -gt 0 -or $untracked.Count -gt 0) {
        Write-Warning 'Validated upstream update, but live submodule has local changes. Nothing in the live checkout was changed.'
        Write-Host 'Preserve/commit or explicitly clear the local modifications before promoting the tested revision.'
        Write-Host "Validated commit: $target"
        return
    }
    if (-not $PSCmdlet.ShouldProcess($repo, "Checkout validated commit $target and apply compatibility fixes")) { return }
    Invoke-Git $repo @('checkout','--detach',$target) | Out-Null
    try {
        Apply-Compatibility $repo
        Write-Host 'Live submodule updated. Commit its new gitlink in Indie-Games-Core when ready.' -ForegroundColor Green
    } catch {
        Write-Warning 'Promotion failed; restoring previous submodule commit.'
        Invoke-Git $repo @('checkout','--detach',$old) | Out-Null
        throw
    }
} finally {
    if ($worktreeAdded) {
        $previousPreference = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try { & git -C $repo worktree remove --force $temp 2>$null | Out-Null } finally { $ErrorActionPreference = $previousPreference }
        if ($LASTEXITCODE -ne 0) { Write-Warning "Temporary worktree cleanup failed: $temp" }
    }
}
