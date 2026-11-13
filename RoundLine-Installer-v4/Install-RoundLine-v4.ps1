[CmdletBinding(SupportsShouldProcess=$true, ConfirmImpact='Medium')]
param(
    [string]$SourceRoot = 'D:\indie-build-cache\inspection\Burst',
    [string]$GameRoot = 'D:\indie-game-archive\Gamerbots - Third-Robot Shooting (World) (XBLIG)',
    [string]$WorkspaceRoot = 'D:\indie-build-workspaces',
    [string]$FnaDll = 'C:\source\Indie-Games-Core\FNA\bin\x64\Debug\net8.0\FNA.dll',
    [string]$NetStubDll = 'C:\source\Indie-Games-Core\FNA.NetStub\bin\x64\Debug\net8.0-windows\FNA.NetStub.dll',
    [string]$XNAnimationDll,
    [ValidateSet('x86','x64')][string]$Architecture = 'x86',
    [switch]$Build
)
$ErrorActionPreference='Stop'
$project = Join-Path $SourceRoot 'Burst.csproj'
if (!(Test-Path -LiteralPath $project)) { throw "Missing decompiled project: $project" }
if (!(Test-Path -LiteralPath $GameRoot)) { throw "Missing game folder: $GameRoot" }
$destination = Join-Path $WorkspaceRoot 'Gamerbots-Burst-FNA'
if (Test-Path -LiteralPath $destination) { throw "Workspace already exists; refusing to overwrite: $destination" }
$originalDll = Join-Path $GameRoot 'Burst.dll'
if (!$XNAnimationDll) {
    $candidates = @((Join-Path $GameRoot 'XNAnimation.dll'),(Join-Path $GameRoot '584E07D1\XNAnimation.dll'))
    $XNAnimationDll = @($candidates | Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1)[0]
}
if ($PSCmdlet.ShouldProcess($destination, 'Create isolated Burst FNA conversion workspace')) {
    New-Item -ItemType Directory -Path $destination -Force | Out-Null
    Get-ChildItem -LiteralPath $SourceRoot -Force | Where-Object { $_.Name -notin @('bin','obj') } | Copy-Item -Destination $destination -Recurse -Force
    $fnaRef = if (Test-Path -LiteralPath $FnaDll) { "<Reference Include=`"FNA`"><HintPath>$([System.Security.SecurityElement]::Escape($FnaDll))</HintPath><Private>true</Private></Reference>" } else { '<!-- FNA.dll not found: supply -FnaDll -->' }
    $stubRef = if (Test-Path -LiteralPath $NetStubDll) { "<Reference Include=`"FNA.NetStub`"><HintPath>$([System.Security.SecurityElement]::Escape($NetStubDll))</HintPath><Private>true</Private></Reference>" } else { '<!-- FNA.NetStub.dll not found: supply -NetStubDll -->' }
    $animRef = if ($XNAnimationDll -and (Test-Path -LiteralPath $XNAnimationDll)) { "<Reference Include=`"XNAnimation`"><HintPath>$([System.Security.SecurityElement]::Escape($XNAnimationDll))</HintPath><Private>true</Private></Reference>" } else { '<!-- XNAnimation.dll not found: supply -XNAnimationDll -->' }
    $xml = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <AssemblyName>Burst</AssemblyName>
    <TargetFramework>net9.0-windows</TargetFramework>
    <PlatformTarget>$Architecture</PlatformTarget>
    <AllowUnsafeBlocks>true</AllowUnsafeBlocks>
    <LangVersion>latest</LangVersion>
    <GenerateAssemblyInfo>false</GenerateAssemblyInfo>
    <EnableDefaultCompileItems>true</EnableDefaultCompileItems>
  </PropertyGroup>
  <ItemGroup>
    $fnaRef
    $stubRef
    $animRef
  </ItemGroup>
</Project>
"@
    Set-Content -LiteralPath (Join-Path $destination 'Burst.csproj') -Value $xml -Encoding UTF8
    $patterns = @('DepthStencilBuffer','RenderState','SpriteBlendMode','SaveStateMode','VertexElementMethod','EffectPool','GammaRamp','MultiSampleType','Effect\.Begin\(','\.CommitChanges\(','\.SetGammaRamp\(','\.VertexDeclaration\s*=','\.Vertices\[')
    $hits = @(Get-ChildItem -LiteralPath $destination -Recurse -Filter '*.cs' | Select-String -Pattern $patterns)
    $report = Join-Path $destination 'Burst-FNA-Compatibility-Report.txt'
    @("Burst FNA port baseline - $(Get-Date -Format s)","Original game: $GameRoot","Original Burst DLL: $originalDll","Workspace: $destination","Architecture: $Architecture",'No source transformations applied.','Legacy XNA usage requires method-level review.','',"Matches: $($hits.Count)") + @($hits | ForEach-Object { '{0}:{1}: {2}' -f ($_.Path.Substring($destination.Length+1)), $_.LineNumber, $_.Line.Trim() }) | Set-Content -LiteralPath $report -Encoding UTF8
    Write-Host "Created workspace: $destination"
    Write-Host "Report: $report"
    if ($Build) {
        $buildLog = Join-Path $destination 'Burst-FNA-Build.log'
        & dotnet build (Join-Path $destination 'Burst.csproj') -p:Platform=$Architecture -p:PlatformTarget=$Architecture --no-incremental *> $buildLog
        $exitCode = $LASTEXITCODE
        Write-Host "Build exit code: $exitCode; log: $buildLog"
        if ($exitCode -ne 0) { Write-Warning 'Baseline build failed as expected for legacy APIs; inspect the log.' }
    }
} else {
    Write-Host 'WhatIf: no files created or modified.'
}
