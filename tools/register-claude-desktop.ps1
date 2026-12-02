# Curvex — Claude masaüstü uygulamasına 'curvex' MCP sunucusunu ekler (eski adı 'solidpilot2' olan kaydı kaldırır).
# Orijinal 'solidpilot' girdisine DOKUNMAZ: önce yedek alır, sonra yalnızca yeni girdi ekler ve
# orijinal girdinin önce/sonra aynı olduğunu kontrol eder.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$py = Join-Path $root '.venv\Scripts\python.exe'
$server = Join-Path $root 'adapters\claude\server.py'
if (-not (Test-Path $py)) { Write-Host "[HATA] .venv yok - once install.ps1 calistirin." -ForegroundColor Red; exit 1 }

# Claude masaüstü yapılandırması (normal kurulum veya Microsoft Store kurulumu)
$cands = @(Join-Path $env:APPDATA 'Claude\claude_desktop_config.json')
$cands += @(Get-ChildItem -Path (Join-Path $env:LOCALAPPDATA 'Packages') -Directory -Filter 'Claude_*' -ErrorAction SilentlyContinue |
            ForEach-Object { Join-Path $_.FullName 'LocalCache\Roaming\Claude\claude_desktop_config.json' })
$cfg = $null
foreach ($c in $cands) { if (Test-Path $c) { if ((Get-Content -Raw -Encoding UTF8 $c) -match '"solidpilot"') { $cfg = $c; break } } }
if (-not $cfg) { foreach ($c in $cands) { if (Test-Path $c) { $cfg = $c; break } } }
if (-not $cfg) { Write-Host "[HATA] claude_desktop_config.json bulunamadi." -ForegroundColor Red; exit 1 }
Write-Host "Yapilandirma: $cfg"

$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$bdir = Join-Path $root "config\backup\$stamp"
New-Item -ItemType Directory -Force -Path $bdir | Out-Null
Copy-Item $cfg (Join-Path $bdir 'claude_desktop_config.json')
Write-Host "[OK] Yedek: $bdir\claude_desktop_config.json" -ForegroundColor Green

$j = Get-Content -Raw -Encoding UTF8 $cfg | ConvertFrom-Json
if (-not ($j.PSObject.Properties.Name -contains 'mcpServers')) { $j | Add-Member -NotePropertyName mcpServers -NotePropertyValue ([pscustomobject]@{}) }
$origBefore = ''
if ($j.mcpServers.PSObject.Properties.Name -contains 'solidpilot') { $origBefore = $j.mcpServers.solidpilot | ConvertTo-Json -Depth 50 -Compress }

# Legacy entry from the project's former name (SolidPilot2): same server, would collide on port 5001.
if ($j.mcpServers.PSObject.Properties.Name -contains 'solidpilot2') {
    $j.mcpServers.PSObject.Properties.Remove('solidpilot2')
    Write-Host "[OK] Eski 'solidpilot2' kaydi kaldirildi (yedekte duruyor)." -ForegroundColor Green
}
if ($j.mcpServers.PSObject.Properties.Name -contains 'curvex') {
    $cur = $j.mcpServers.curvex
    if ($cur.command -ne $py -or (@($cur.args)[0]) -ne $server) {
        $j.mcpServers.curvex = [pscustomobject]@{ command = $py; args = @($server) }
        Write-Host "[OK] 'curvex' yolu guncellendi." -ForegroundColor Green
    } else { Write-Host "[OK] 'curvex' zaten kayitli." -ForegroundColor Green }
    $text = $j | ConvertTo-Json -Depth 100
    $null = $text | ConvertFrom-Json
    [IO.File]::WriteAllText($cfg, $text, (New-Object Text.UTF8Encoding($false)))
} else {
    $entry = [pscustomobject]@{ command = $py; args = @($server) }
    $j.mcpServers | Add-Member -NotePropertyName curvex -NotePropertyValue $entry
    $text = $j | ConvertTo-Json -Depth 100
    $null = $text | ConvertFrom-Json   # gecerli JSON mu?
    [IO.File]::WriteAllText($cfg, $text, (New-Object Text.UTF8Encoding($false)))
    Write-Host "[OK] 'curvex' eklendi." -ForegroundColor Green
}

$j2 = Get-Content -Raw -Encoding UTF8 $cfg | ConvertFrom-Json
$origAfter = ''
if ($j2.mcpServers.PSObject.Properties.Name -contains 'solidpilot') { $origAfter = $j2.mcpServers.solidpilot | ConvertTo-Json -Depth 50 -Compress }
if ($origBefore -eq $origAfter) { Write-Host "[OK] Orijinal 'solidpilot' girdisi DEGISMEDI." -ForegroundColor Green }
else { Write-Host "[HATA] Orijinal girdi degismis gorunuyor! Yedegi geri koyun: $bdir" -ForegroundColor Red; exit 1 }
Write-Host ""
Write-Host "MCP sunuculari:" ; $j2.mcpServers.PSObject.Properties.Name | ForEach-Object { Write-Host "   - $_" }
Write-Host ""
Write-Host "SIMDI: Claude uygulamasini TAMAMEN kapatin (saat yanindaki simgeye sag tik > Quit/Cikis) ve yeniden acin." -ForegroundColor Yellow
