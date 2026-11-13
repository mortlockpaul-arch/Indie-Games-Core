[CmdletBinding(SupportsShouldProcess=$true, ConfirmImpact='Low')]
param(
 [string]$Root = 'D:\indie-game-archive\Avatar Farm! (World) (XBLIG)',
 [string]$BackupRoot = '',
 [string]$ReportPath = ''
)
$ErrorActionPreference='Stop'
if (!(Test-Path -LiteralPath $Root -PathType Container)) { throw "Missing game root: $Root" }
if (!$BackupRoot) { $BackupRoot=Join-Path $Root ('QuasarRepairBackups\'+(Get-Date -Format 'yyyyMMdd-HHmmss')) }
if (!$ReportPath) { $ReportPath=Join-Path $Root 'QuasarRepairReport.txt' }
$report=New-Object 'System.Collections.Generic.List[string]'
function Edit([string]$rel,[scriptblock]$change) {
 $path=Join-Path $Root $rel
 if (!(Test-Path -LiteralPath $path -PathType Leaf)) { $script:report.Add("MISSING: $rel"); return }
 $old=[System.IO.File]::ReadAllText($path)
 $new=& $change $old
 if ($null -eq $new) { throw "Transformation returned null: $rel" }
 if ($new -ceq $old) { $script:report.Add("UNCHANGED: $rel"); return }
 if ($PSCmdlet.ShouldProcess($path,'Backup and patch Quasar source')) {
  $dest=Join-Path $BackupRoot $rel
  $parent=Split-Path -Parent $dest
  [void](New-Item -ItemType Directory -Path $parent -Force)
  Copy-Item -LiteralPath $path -Destination $dest -Force
  $utf8=New-Object System.Text.UTF8Encoding($false)
  [System.IO.File]::WriteAllText($path,$new,$utf8)
  $script:report.Add("PATCHED: $rel")
 } else { $script:report.Add("PREVIEW: $rel") }
}
function InsertBefore([string]$s,[string]$anchor,[string]$insert) {
 if (!$s.Contains($anchor)) { throw "Expected anchor missing: $anchor" }
 return $s.Replace($anchor,$insert+$anchor)
}
Edit 'Quasar\Elements\Cameras\Camera2D.cs' {
 param($s)
 if ($s.Contains('public static float PseudoBackBufferWidth')) { return $s }
 InsertBefore $s 'protected abstract Vector2 Position2D' "public static float PseudoBackBufferWidth => Engine.GUIWidth;`r`n`tpublic static float PseudoBackBufferHeight => Engine.GUIHeight;`r`n`r`n`t"
}
Edit 'Quasar\Meshes\Text\TextDrawProperties.cs' {
 param($s)
 if ($s.Contains('TextDrawProperties(float scale, Vector2 offset, HorizontalAlignment alignment)')) { return $s }
 $add="public TextDrawProperties(float scale, Vector2 offset, HorizontalAlignment alignment)`r`n`t`t: this(offset, scale, alignment)`r`n`t{`r`n`t}`r`n`r`n`t"
 InsertBefore $s 'public TextDrawProperties(Vector2 offset, float scale)' $add
}
Edit 'Quasar\Meshes\Text\TextBoxDrawProperties.cs' {
 param($s)
 if ($s.Contains('TextBoxDrawProperties(HorizontalAlignment alignment, Vector2 size, float scale, VerticalAlignment vAlign, Vector2 offset)')) { return $s }
 $add="public TextBoxDrawProperties(HorizontalAlignment alignment, Vector2 size, float scale, VerticalAlignment vAlign, Vector2 offset)`r`n`t`t: this(offset, size, scale, alignment, vAlign)`r`n`t{`r`n`t}`r`n`r`n`t"
 InsertBefore $s 'public TextBoxDrawProperties(Vector2 offset, Vector2 Size, float scale' $add
}
Edit 'Quasar\Input\Gamepad.cs' {
 param($s)
 if ($s.Contains('public static void SetDeadZone(float amount)')) { return $s }
 $add="public static void SetDeadZone(float amount)`r`n`t{`r`n`t`tSetDeadZone(new DeadZoneSetting(amount));`r`n`t}`r`n`r`n`t"
 InsertBefore $s 'public static void SetDeadZone(DeadZoneSetting value)' $add
}
Edit 'AvatarFarm\Template\GameDialogNode.cs' {
 param($s)
 # The original controller glyph API no longer exists. Display readable labels until glyph mapping is restored.
 $s=$s.Replace('ButtonInstructions.ButtonToCharacter(ButtonInstructions.InstructionsButtons.A)', '"A"')
 $s=$s.Replace('ButtonInstructions.ButtonToCharacter(ButtonInstructions.InstructionsButtons.B)', '"B"')
 return $s
}
$report.Add('NOT PATCHED: AvatarFarmGame.Settings (declaration/semantics not provided)')
$report.Add('NOT PATCHED: Material parameter API (usage and expected types not yet confirmed)')
$report.Add('NOTE: Dialog A/B controller glyphs temporarily rendered as letters A/B')
$report | ForEach-Object { Write-Host $_ }
if (!$WhatIfPreference) {
 $reportDir=Split-Path -Parent $ReportPath
 if ($reportDir -and !(Test-Path -LiteralPath $reportDir)) { [void](New-Item -ItemType Directory -Path $reportDir -Force) }
 $report | Set-Content -LiteralPath $ReportPath -Encoding UTF8
 Write-Host "Report: $ReportPath"
 Write-Host "Backups: $BackupRoot"
}
