<#
.SYNOPSIS
  Curvex kurulum doğrulaması. Her kontrolü PASS / FAIL / WARN olarak raporlar ve kanıt seviyesini söyler.
.DESCRIPTION
  Seviyeler:
    L1 Kaynak tam       — tüm dosyalar yerinde, sözleşme testleri geçiyor
    L2 Derlendi         — CurvexExecution.exe var ve gerçek swconst.dll ile enum kontrolü geçiyor
    L3 MCP bağlantısı   — server.py stdio el sıkışması, 37 araç, REST ile yürütme sunucusuna ulaşma
    L4 SOLIDWORKS çalışma zamanı — /health comAttached=true (SOLIDWORKS açık)
    L5 Geometri doğrulandı — -RuntimeSmoke: yeni bir parçada yüzey oluşturma/analiz adımları (kaydetmeden kapatır)
  Orijinal SolidPilot: install.ps1'in aldığı manifest ve MCP kaydı ile karşılaştırılır (salt-okunur).
.EXAMPLE
  .\verify-installation.ps1
  .\verify-installation.ps1 -RuntimeSmoke
#>
[CmdletBinding()]
param(
    [int]$Port = 0,
    [switch]$RuntimeSmoke,
    [switch]$NoServerStart
)
$ErrorActionPreference = 'Continue'
. (Join-Path $PSScriptRoot 'tools\curvex-common.ps1')
$root = Get-CurvexRoot
$fails = 0; $warns = 0
$levels = [ordered]@{ 'L1 Kaynak tam' = $false; 'L2 Derlendi' = $false; 'L3 MCP bağlantısı' = $false; 'L4 SOLIDWORKS çalışma zamanı' = $false; 'L5 Geometri doğrulandı' = $false }
function Pass([string]$t) { Write-Ok $t }
function Fail([string]$t) { Write-Fail $t; $script:fails++ }
function Warn([string]$t) { Write-Warn2 $t; $script:warns++ }

$adapterDir = Join-Path $root 'adapters\claude'
$exe = Join-Path $root 'execution\solidworks\CurvexExecution\bin\Release\CurvexExecution.exe'
if ($Port -eq 0) {
    $Port = 5001
    $envFile = Join-Path $adapterDir '.env'
    if (Test-Path $envFile) {
        $m = Select-String -Path $envFile -Pattern '^EXECUTION_BASE_URL=http://localhost:(\d+)' | Select-Object -First 1
        if ($m) { $Port = [int]$m.Matches[0].Groups[1].Value }
    }
}
$base = "http://localhost:$Port"
$h = $null

# ------------------------------------------------------------------ L1
Write-Step "L1 — kaynak ve sözleşmeler"
$required = @('adapters\claude\server.py', 'adapters\claude\execution_client.py', 'adapters\claude\ir_execution_port.py',
              'compiler\solidworks\curvex_compiler\compiler.py', 'cad-planner\contracts\feature-graph.schema.json', 'cad-planner\recipe-usage.md',
              'execution\solidworks\contracts\tool-schemas.json', 'execution\solidworks\CurvexExecution.sln', 'LICENSE', 'NOTICE.md', 'README_TR.md')
$missing = @($required | Where-Object { -not (Test-Path (Join-Path $root $_)) })
if ($missing.Count -eq 0) { Pass "Gerekli dosyalar yerinde ($($required.Count))" } else { Fail ("Eksik: " + ($missing -join ', ')) }
$py = Get-VenvPython
if (-not $py) { Fail "Curvex sanal ortamı (.venv) yok — install.ps1 çalıştırın."; $py = 'python' } else { Pass ".venv: $py" }
Push-Location $adapterDir
$out = & $py tests\test_schema_contract.py 2>&1 | Out-String
if ($LASTEXITCODE -eq 0) { Pass ("Adaptör sözleşmesi: " + $out.Trim()) } else { Fail ("Adaptör sözleşme testi: " + $out.Trim()) }
Pop-Location
Push-Location (Join-Path $root 'compiler\solidworks')
$out = & $py -m unittest discover -s curvex_compiler\tests -t . 2>&1 | Out-String
if ($LASTEXITCODE -eq 0) { Pass ("curvex_compiler testleri: " + (($out -split "`n") | Where-Object { $_ -match '^Ran ' } | Select-Object -First 1)) } else { Fail ("curvex_compiler testleri:`n" + $out) }
Pop-Location
$out = & $py (Join-Path $root 'tools\gen_swconst_literals.py') --check 2>&1 | Out-String
if ($LASTEXITCODE -eq 0) { Pass $out.Trim() } else { Fail $out.Trim() }
if ($fails -eq 0) { $levels['L1 Kaynak tam'] = $true }

# ------------------------------------------------------------------ L2
Write-Step "L2 — derleme ve SOLIDWORKS uyumu"
$net = Get-Net48Status
if ($net.RuntimeOk) { Pass ".NET Framework 4.8 (Release=$($net.Release))" } else { Fail ".NET Framework 4.8 yok" }
$sw = Find-SolidWorks ''
if ($sw) {
    Pass "SOLIDWORKS $($sw.Year) ($($sw.FileVersion)) — $($sw.Folder)"
    $f0 = $fails
    foreach ($i in (Get-InteropInfo $sw.Redist)) { if ($i.Exists) { Pass "$($i.Name) $($i.AssemblyVersion)" } else { Fail "$($i.Name) yok" } }
    & (Join-Path $root 'tools\check-swconst.ps1') -SwconstDll (Join-Path $sw.Redist 'SolidWorks.Interop.swconst.dll')
    if ($LASTEXITCODE -eq 0) { Pass "Enum değerleri gerçek swconst.dll ile uyumlu" } else { Fail "Enum uyuşmazlığı (yukarıya bakın)" }
} else { Fail "SOLIDWORKS kurulumu bulunamadı" }
if (Test-Path $exe) {
    Pass "CurvexExecution.exe: $exe ($('{0:N0}' -f (Get-Item $exe).Length) bayt, $((Get-Item $exe).LastWriteTime))"
    if ($sw -and $fails -eq 0) { $levels['L2 Derlendi'] = $true }
} else { Fail "Derlenmiş exe yok — build.ps1 çalıştırın." }

# ------------------------------------------------------------------ L3
Write-Step "L3 — yürütme sunucusu ve MCP bağlantısı"
$up = $false
try { $h = Invoke-LocalJson "$base/health" -TimeoutSec 5; $up = $true } catch { }
if (-not $up -and -not $NoServerStart -and (Test-Path $exe)) {
    Write-Info "Sunucu kapalı; başlatılıyor: $exe"
    Start-Process -FilePath $exe -WorkingDirectory (Split-Path $exe) -WindowStyle Hidden
    for ($i = 0; $i -lt 30 -and -not $up; $i++) { Start-Sleep -Milliseconds 700; try { $h = Invoke-LocalJson "$base/health" -TimeoutSec 3; $up = $true } catch { } }
}
if ($up) {
    Pass "$base/health -> status=$($h.status) comAttached=$($h.comAttached) stateVersion=$($h.stateVersion)"
    try { $s = Invoke-LocalJson "$base/api/tool/sync" -TimeoutSec 3; Pass "SyncGuard: mutex=$($s.mutex) verification_required=$($s.verification_required)" } catch { Warn "/api/tool/sync okunamadı" }
} else { Fail "Yürütme sunucusu $base üzerinde yanıt vermiyor" }
$smoke = & $py (Join-Path $root 'tests\smoke_mcp_stdio.py') --python $py 2>&1 | Out-String
$smoke -split "`n" | Where-Object { $_ -match '^(PASS|FAIL|SMOKE|    analyze)' } | ForEach-Object { Write-Info $_.TrimEnd() }
if ($LASTEXITCODE -eq 0) { Pass "MCP stdio el sıkışması + 37 araç + REST yolu"; if ($up) { $levels['L3 MCP bağlantısı'] = $true } } else { Fail "MCP stdio smoke testi başarısız" }
$claude = Find-ClaudeCli
if ($claude) {
    $list = Get-ClaudeMcpList $claude
    if ($list -match '(?m)^\s*curvex\b') { Pass "claude mcp list: curvex kayıtlı" } else { Warn "claude mcp list: curvex yok (install.ps1 veya config\register-curvex.cmd)" }
    if ($list -match '(?m)^\s*solidpilot\b(?!2)') { Pass "claude mcp list: orijinal solidpilot kayıtlı" } else { Warn "claude mcp list: orijinal 'solidpilot' bu kapsamda görünmüyor" }
} else { Warn "Claude Code CLI bulunamadı (claude)" }

# ------------------------------------------------------------------ original untouched
Write-Step "Orijinal SolidPilot dokunulmadı mı?"
$latest = Get-ChildItem (Join-Path $root 'config\backup') -Directory -ErrorAction SilentlyContinue | Sort-Object Name | Select-Object -Last 1
if ($latest -and (Test-Path (Join-Path $latest.FullName 'original-mcp-entry.txt'))) {
    $before = Get-Content -Raw -Encoding UTF8 (Join-Path $latest.FullName 'original-mcp-entry.txt')
    if ($before -eq $null) { $before = '' }
    $now = Get-OriginalMcpEntryFingerprint
    if ($now.Trim() -eq $before.Trim()) { Pass "Orijinal MCP kaydı kurulumdan beri aynı" } else { Fail "Orijinal MCP kaydı kurulumdan beri DEĞİŞMİŞ (yedek: $($latest.FullName))" }
} else { Warn "Kurulum yedeği yok — MCP kaydı karşılaştırılamadı" }
$mf = Join-Path $root 'config\original-manifest.txt'
if (Test-Path $mf) {
    $lines = Get-Content -Encoding UTF8 $mf
    $origRoot = $lines[0].Substring('# root: '.Length)
    if (Test-Path $origRoot) {
        $nowM = Get-FolderManifest $origRoot
        $diff = Compare-Object -ReferenceObject @($lines | Select-Object -Skip 1) -DifferenceObject $nowM
        if (-not $diff) { Pass "Orijinal klasör bit bit aynı ($($nowM.Count) dosya, SHA-256)" } else { Fail ("Orijinal klasörde $(@($diff).Count) fark (orijinal SolidPilot'un kendi derlemesi/çalışması da olabilir):`n" + (($diff | Select-Object -First 10 | ForEach-Object { '    ' + $_.SideIndicator + ' ' + $_.InputObject }) -join "`n")) }
    } else { Warn "Manifestteki orijinal klasör bulunamadı: $origRoot" }
} else { Write-Info "Orijinal klasör manifesti yok (install.ps1 -OriginalSolidPilotDir ile alınır)." }

# ------------------------------------------------------------------ L4 / L5
Write-Step "L4 — SOLIDWORKS çalışma zamanı"
if ($up) {
    try { $h = Invoke-LocalJson "$base/health" -TimeoutSec 15 } catch { }
    if ($h -and $h.comAttached) { Pass "COM bağlı — etkin belge: $($h.activeDocument)"; $levels['L4 SOLIDWORKS çalışma zamanı'] = $true }
    else { Warn "SOLIDWORKS COM'a bağlanılamadı (SOLIDWORKS açık değil mi?). L4/L5 için SOLIDWORKS'ü açıp -RuntimeSmoke ile tekrar çalıştırın." }
}
if ($RuntimeSmoke) {
    Write-Step "L5 — geometri doğrulama (yeni parça, kaydedilmeden kapatılır)"
    & $py (Join-Path $root 'tests\runtime_smoke.py') $base
    if ($LASTEXITCODE -eq 0) { Pass "Runtime smoke: tüm adımlar geçti"; $levels['L5 Geometri doğrulandı'] = $true } else { Fail "Runtime smoke: başarısız adımlar var (yukarıdaki FAIL satırları)" }
} else { Write-Info "Geometri testi için: .\verify-installation.ps1 -RuntimeSmoke  (SOLIDWORKS açıkken)" }

Write-Step "Özet"
foreach ($k in $levels.Keys) {
    if ($levels[$k]) { Write-Host ("  [X] " + $k) -ForegroundColor Green } else { Write-Host ("  [ ] " + $k) -ForegroundColor DarkGray }
}
Write-Host ("  {0} hata, {1} uyarı" -f $fails, $warns)
if ($fails -gt 0) { exit 1 }
exit 0
