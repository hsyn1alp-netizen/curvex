<#
.SYNOPSIS
  Curvex'in Claude Code kaydını kaldırır (yalnızca 'curvex'). Orijinal 'solidpilot' kaydına ve
  dosyalara dokunmaz. Onay ister.
#>
[CmdletBinding()]
param([ValidateSet('user', 'local', 'project')][string]$Scope = 'user', [switch]$Yes)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'tools\curvex-common.ps1')
$claude = Find-ClaudeCli
if (-not $claude) { Write-Fail "Claude Code CLI bulunamadı."; exit 1 }
$before = Get-OriginalMcpEntryFingerprint
$answer = 'e'
if (-not $Yes) { $answer = Read-Host "Claude Code'dan 'curvex' ($Scope) kaydı kaldırılsın mı? Orijinal 'solidpilot' kalır. [e/H]" }
if ($answer -notmatch '^(e|evet|y|yes)$') { Write-Info "İptal edildi."; exit 0 }
& $claude mcp remove curvex --scope $Scope
if ((Get-OriginalMcpEntryFingerprint) -eq $before) { Write-Ok "Orijinal SolidPilot kaydı değişmedi." } else { Write-Fail "Orijinal kayıt değişmiş görünüyor — config\backup altındaki yedeği kontrol edin." }
Write-Info "Dosyalar silinmedi. Tamamen kaldırmak için Curvex klasörünü silebilirsiniz."
