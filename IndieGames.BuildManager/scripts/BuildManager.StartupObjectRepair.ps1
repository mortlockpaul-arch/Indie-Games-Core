# Dot-sourced by Build Manager; do not execute repairs on import.
function Repair-XnaStartupObject {
    [CmdletBinding(SupportsShouldProcess = $true)]
    param([Parameter(Mandatory = $true)][string]$Root)
    $scriptFile = Join-Path $PSScriptRoot 'Repair-XnaStartupObject.ps1'
    if (-not (Test-Path -LiteralPath $scriptFile -PathType Leaf)) { throw "Missing startup repair script: $scriptFile" }
    $params = @{ Root = $Root; ErrorAction = 'Stop' }
    if ($WhatIfPreference) { $params.WhatIf = $true }
    & $scriptFile @params
    if (-not $?) { throw 'Startup Object Repair failed.' }
}
