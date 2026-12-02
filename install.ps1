<#
.SYNOPSIS
  Curvex kurulumu — orijinal SolidPilot'a dokunmadan, bağımsız ikinci bir MCP sunucusu olarak.
.DESCRIPTION
  Adımlar:
    1. Python (>= 3.10) bulunur, Curvex'e ÖZEL bir sanal ortam (.venv) kurulur ve bağımlılıklar yüklenir.
    2. .NET Framework 4.8 kontrol edilir.
    3. Kurulu SOLIDWORKS sürümü bulunur, API interop derlemeleri doğrulanır.
    4. Yürütme sunucusu derlenir (build.ps1) — -SkipBuild ile atlanabilir.
    5. Curvex yapılandırılır: adapters\claude\.env (port, exe yolu) ve exe.config (port).
    6. Orijinal SolidPilot korunur: Claude Code yapılandırması yedeklenir, orijinal MCP kaydı OKUNUR ama
       hiçbir zaman değiştirilmez/silinmez; orijinal klasör belirtilirse SHA-256 manifesti alınır.
    7. Curvex, Claude Code'a 'curvex' adıyla — SADECE ONAYINIZDAN SONRA — kaydedilir.
.EXAMPLE
  .\install.ps1
  .\install.ps1 -OriginalSolidPilotDir "C:\path\to\mcp-server-solidworks-main" -Scope user
#>
[CmdletBinding()]
param(
    [string]$Python = '',
    [string]$SwInteropDir = '',
    [ValidateRange(1024, 65535)][int]$Port = 5001,
    [ValidateSet('user', 'local', 'project')][string]$Scope = 'user',
    [string]$OriginalSolidPilotDir = '',
    [switch]$SkipBuild,
    [switch]$NoRegister,
    [switch]$Yes
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'tools\curvex-common.ps1')
$root = Get-CurvexRoot
$stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$backupDir = Join-Path $root "config\backup\$stamp"
$adapterDir = Join-Path $root 'adapters\claude'
$serverPy = Join-Path $adapterDir 'server.py'
$exe = Join-Path $root 'execution\solidworks\CurvexExecution\bin\Release\CurvexExecution.exe'

Write-Host "Curvex kurulumu  (kök: $root)" -ForegroundColor White
if (-not (Test-IsWindowsHost)) { Write-Fail "install.ps1 Windows gerektirir."; exit 1 }
if ($Port -eq 5000) { Write-Fail "5000 portu orijinal SolidPilot'a ait. Curvex için başka bir port seçin (varsayılan 5001)."; exit 1 }

# ------------------------------------------------------------------------------------------------
# 1. Python + venv + dependencies
# ------------------------------------------------------------------------------------------------
Write-Step "Python bağımlılıkları"
$py = Find-Python $Python
if (-not $py) { Write-Fail "Python 3.10+ bulunamadı. https://www.python.org adresinden kurun veya -Python ile yol verin."; exit 1 }
Write-Ok "Python $($py.Version): $($py.Exe)"
$venvPy = Join-Path $root '.venv\Scripts\python.exe'
if (-not (Test-Path $venvPy)) {
    Write-Info "Curvex'e özel sanal ortam oluşturuluyor: .venv"
    & $py.Exe -m venv (Join-Path $root '.venv')
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $venvPy)) { Write-Fail "venv oluşturulamadı."; exit 1 }
}
& $venvPy -m pip install --disable-pip-version-check -q --upgrade pip | Out-Null
& $venvPy -m pip install --disable-pip-version-check -q -r (Join-Path $adapterDir 'requirements.txt')
if ($LASTEXITCODE -ne 0) { Write-Fail "pip install başarısız (internet bağlantısı?)."; exit 1 }
$chk = & $venvPy -c "import mcp, httpx, dotenv, importlib.metadata as m; print(m.version('mcp'), m.version('httpx'))" 2>&1
if ($LASTEXITCODE -ne 0) { Write-Fail "Bağımlılık içe aktarma hatası: $chk"; exit 1 }
Write-Ok "mcp / httpx sürümleri: $chk  (.venv — orijinal SolidPilot ortamından bağımsız)"

# ------------------------------------------------------------------------------------------------
# 2. .NET Framework 4.8
# ------------------------------------------------------------------------------------------------
Write-Step ".NET Framework 4.8"
$net = Get-Net48Status
if ($net.RuntimeOk) { Write-Ok "Kurulu (Release=$($net.Release))" } else { Write-Fail ".NET Framework 4.8 çalışma zamanı yok. https://dotnet.microsoft.com/download/dotnet-framework/net48"; exit 1 }

# ------------------------------------------------------------------------------------------------
# 3. SOLIDWORKS version + interop
# ------------------------------------------------------------------------------------------------
Write-Step "SOLIDWORKS"
$sw = Find-SolidWorks $SwInteropDir
if (-not $sw) { Write-Fail "SOLIDWORKS kurulumu bulunamadı (-SwInteropDir ile api\redist yolunu verin)."; exit 1 }
Write-Ok "SOLIDWORKS $($sw.Year)  dosya sürümü $($sw.FileVersion)  ($($sw.Folder))"
$rev = Get-RunningSolidWorksRevision
if ($rev) { Write-Info "Çalışan SOLIDWORKS revizyonu: $rev" } else { Write-Info "SOLIDWORKS şu an açık değil (sorun değil; kurulum COM başlatmaz)." }
if ($sw.Major -ne 34) { Write-Warn2 "Curvex SOLIDWORKS 2026 (34.x) için doğrulandı; bulunan $($sw.Major).x." }
foreach ($i in (Get-InteropInfo $sw.Redist)) {
    if ($i.Exists) { Write-Ok "$($i.Name) $($i.AssemblyVersion)" } else { Write-Fail "$($i.Name) eksik: $($i.Path)"; exit 1 }
}

# ------------------------------------------------------------------------------------------------
# 4. Build
# ------------------------------------------------------------------------------------------------
if (-not $SkipBuild -or -not (Test-Path $exe)) {
    Write-Step "Yürütme sunucusu derleniyor (build.ps1)"
    & (Join-Path $root 'build.ps1') -Configuration Release -SwInteropDir $sw.Redist -OriginalSolidPilotDir $OriginalSolidPilotDir
    if ($LASTEXITCODE -ne 0) { Write-Fail "Derleme başarısız; kurulum durduruldu."; exit 1 }
} else { Write-Ok "Derleme atlandı (-SkipBuild): $exe" }

# ------------------------------------------------------------------------------------------------
# 5. Configure Curvex (own runtime + config only)
# ------------------------------------------------------------------------------------------------
Write-Step "Curvex yapılandırması"
$envFile = Join-Path $adapterDir '.env'
if (Test-Path $envFile) { New-Item -ItemType Directory -Force -Path $backupDir | Out-Null; Copy-Item $envFile (Join-Path $backupDir 'adapter.env') }
$template = Get-Content -Raw -Encoding UTF8 (Join-Path $root 'config\.env.example')
$envText = $template.Replace('http://localhost:5001', "http://localhost:$Port").Replace('__EXECUTION_EXE_PATH__', $exe)
[IO.File]::WriteAllText($envFile, $envText, (New-Object Text.UTF8Encoding($false)))
Write-Ok "adapters\claude\.env yazıldı (EXECUTION_BASE_URL=http://localhost:$Port)"
$cfg = "$exe.config"
if (Test-Path $cfg) {
    [xml]$x = Get-Content -Raw -Encoding UTF8 $cfg
    $node = $x.configuration.appSettings.add | Where-Object { $_.key -eq 'Port' }
    if ($node) { $node.value = "$Port"; $x.Save($cfg); Write-Ok "CurvexExecution.exe.config Port=$Port" }
}
if (Test-PortListening $Port) {
    try { $st = Invoke-LocalJson "http://localhost:$Port/api/tool/sync" -TimeoutSec 2; Write-Info "Port $Port üzerinde zaten bir Curvex sunucusu çalışıyor." }
    catch { Write-Warn2 "Port $Port başka bir uygulama tarafından kullanılıyor. -Port ile farklı bir port seçin." }
}

# ------------------------------------------------------------------------------------------------
# 6. Preserve the original SolidPilot
# ------------------------------------------------------------------------------------------------
Write-Step "Orijinal SolidPilot koruması"
New-Item -ItemType Directory -Force -Path $backupDir | Out-Null
$claudeCfg = Get-ClaudeUserConfigPath
if (Test-Path $claudeCfg) { Copy-Item $claudeCfg (Join-Path $backupDir '.claude.json'); Write-Ok "Claude Code yapılandırması yedeklendi: config\backup\$stamp\.claude.json" }
$origEntryBefore = Get-OriginalMcpEntryFingerprint
if ($origEntryBefore) { Write-Ok "Orijinal SolidPilot MCP kaydı bulundu (değiştirilmeyecek)." } else { Write-Info "~/.claude.json içinde orijinal SolidPilot kaydı bulunamadı (başka bir kapsamda/istemcide olabilir)." }
[IO.File]::WriteAllText((Join-Path $backupDir 'original-mcp-entry.txt'), $origEntryBefore, (New-Object Text.UTF8Encoding($false)))
if ($OriginalSolidPilotDir) {
    if (Test-Path $OriginalSolidPilotDir) {
        $manifest = Get-FolderManifest $OriginalSolidPilotDir
        $mf = Join-Path $root 'config\original-manifest.txt'
        $mfLines = [string[]](@("# root: $((Resolve-Path $OriginalSolidPilotDir).Path)") + $manifest)
        [IO.File]::WriteAllLines($mf, $mfLines, (New-Object Text.UTF8Encoding($false)))
        Write-Ok "Orijinal klasörün SHA-256 manifesti alındı ($($manifest.Count) dosya) -> config\original-manifest.txt (salt-okunur)"
    } else { Write-Warn2 "OriginalSolidPilotDir bulunamadı: $OriginalSolidPilotDir" }
}

# ------------------------------------------------------------------------------------------------
# 7. Claude Code registration — only after confirmation
# ------------------------------------------------------------------------------------------------
Write-Step "Claude Code kaydı (curvex)"
$regCmdLine = "claude mcp add --scope $Scope curvex -- `"$venvPy`" `"$serverPy`""
$regFile = Join-Path $root 'config\register-curvex.cmd'
$cmdText = "@echo off`r`nchcp 65001 >nul`r`nrem Curvex Claude Code registration (generated by install.ps1)`r`n$regCmdLine`r`n"
[IO.File]::WriteAllText($regFile, $cmdText, (New-Object Text.UTF8Encoding($false)))
Write-Info "Çalıştırılacak komut:"
Write-Host "    $regCmdLine" -ForegroundColor White
Write-Info "(aynı komut: config\register-curvex.cmd)"
if ($NoRegister) { Write-Info "-NoRegister: kayıt atlandı. Komutu daha sonra kendiniz çalıştırabilirsiniz."; exit 0 }
$claude = Find-ClaudeCli
if (-not $claude) { Write-Warn2 "Claude Code CLI ('claude') PATH'te bulunamadı. Claude Code kurulduktan sonra yukarıdaki komutu çalıştırın."; exit 0 }
$list = Get-ClaudeMcpList $claude
if ($list -match '(?m)^\s*curvex\b') {
    Write-Ok "'curvex' zaten kayıtlı — dokunulmadı. Yeniden kaydetmek için önce: claude mcp remove curvex --scope $Scope"
} else {
    $answer = 'e'
    if (-not $Yes) { $answer = Read-Host "Curvex Claude Code'a 'curvex' olarak kaydedilsin mi? Orijinal 'solidpilot' kaydı değişmeyecek. [e/H]" }
    if ($answer -notmatch '^(e|evet|y|yes)$') { Write-Info "Kayıt yapılmadı. Hazır olduğunuzda config\register-curvex.cmd dosyasını çalıştırın."; exit 0 }
    & cmd.exe /c "`"$regFile`""
    if ($LASTEXITCODE -ne 0) { Write-Fail "claude mcp add başarısız (çıkış kodu $LASTEXITCODE)."; exit 1 }
    Write-Ok "Kaydedildi."
}
$list = Get-ClaudeMcpList $claude
Write-Info "claude mcp list:"
($list -split "`n") | Where-Object { $_.Trim() } | ForEach-Object { Write-Host "    $_" }
if ($list -match '(?m)^\s*curvex\b') { Write-Ok "curvex listede" } else { Write-Warn2 "curvex listede görünmüyor" }
if ($list -match '(?m)^\s*solidpilot\b(?!2)') { Write-Ok "orijinal solidpilot listede" } else { Write-Info "orijinal 'solidpilot' bu kapsamda listede değil (başka istemcide/kapsamda kayıtlı olabilir)" }
$origEntryAfter = Get-OriginalMcpEntryFingerprint
if ($origEntryAfter -eq $origEntryBefore) { Write-Ok "Orijinal SolidPilot MCP kaydı DEĞİŞMEDİ (önce/sonra karşılaştırması)" }
else { Write-Fail "Orijinal MCP kaydı değişmiş görünüyor! Yedek: config\backup\$stamp\.claude.json"; exit 1 }

Write-Step "Bitti"
Write-Info "Doğrulama:  .\verify-installation.ps1          (SOLIDWORKS açıkken geometri testi: -RuntimeSmoke)"
Write-Info "Claude Code içinde '/mcp' komutu iki sunucuyu da göstermelidir: solidpilot ve curvex."
exit 0
