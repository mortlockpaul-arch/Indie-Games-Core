param(
    [string]$GameFolder = 'D:\indie-game-archive\Adamant Ants (World) (XBLIG)',
    [string]$Asset = 'AdvancedRadialBlur',
    [string]$RelativeFolder = 'Shaders'
)
$ErrorActionPreference = 'Stop'
$fxb = Join-Path $GameFolder ("Content\{0}\{1}.recovered.fxb" -f $RelativeFolder,$Asset)
if (!(Test-Path -LiteralPath $fxb)) { throw "Compiled FXB missing: $fxb" }
$effect = [IO.File]::ReadAllBytes($fxb)
if ($effect.Length -lt 16) { throw 'FXB too small' }
$folder = Join-Path $GameFolder 'build\shader-probe'
[IO.Directory]::CreateDirectory($folder) | Out-Null
$output = Join-Path $folder ($Asset + '.xnb')
$payloadStream = New-Object IO.MemoryStream
$writer = New-Object IO.BinaryWriter($payloadStream, [Text.Encoding]::UTF8, $true)
try {
    $writer.Write([byte]1)
    $writer.Write('Microsoft.Xna.Framework.Content.EffectReader, FNA')
    $writer.Write([int]0)
    $writer.Write([byte]0)
    $writer.Write([byte]1)
    $writer.Write([int]$effect.Length)
    $writer.Write($effect)
    $writer.Flush()
    $payload = $payloadStream.ToArray()
} finally { $writer.Dispose(); $payloadStream.Dispose() }
$stream = New-Object IO.MemoryStream
$writer = New-Object IO.BinaryWriter($stream, [Text.Encoding]::UTF8, $true)
try {
    $writer.Write([Text.Encoding]::ASCII.GetBytes('XNBw'))
    $writer.Write([byte]5)
    $writer.Write([byte]0)
    $writer.Write([int]($payload.Length + 10))
    $writer.Write($payload)
    $writer.Flush()
    [IO.File]::WriteAllBytes($output, $stream.ToArray())
} finally { $writer.Dispose(); $stream.Dispose() }
Write-Host "Staged (original unchanged): $output"
Write-Host "FXB bytes: $($effect.Length); XNB bytes: $((Get-Item -LiteralPath $output).Length)"
