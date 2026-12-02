<#
.SYNOPSIS
  Curvex — C# yürütme sunucusunu (CurvexExecution.exe) Windows'ta derler.
.DESCRIPTION
  1. MSBuild'i bulur (vswhere -> VS 2022 Build Tools / Community / ... -> PATH).
  2. .NET Framework 4.8 targeting pack'i kontrol eder.
  3. Kurulu SOLIDWORKS'ü bulur (kayıt defteri + "SOLIDWORKS Corp" altındaki klasörler, örn. "SOLIDWORKS (2)")
     ve api\redist içindeki interop DLL'lerini doğrular.
  4. Yüzey katmanının kullandığı enum değerlerini GERÇEK swconst.dll ile karşılaştırır (tools\check-swconst.ps1).
  5. NuGet paketlerini geri yükler (msbuild -t:restore, gerekirse nuget.exe, gerekirse orijinal SolidPilot'un
     bin\Debug klasöründen SALT-OKUNUR kopya).
  6. Çözümü derler: execution\solidworks\CurvexExecution\bin\<Configuration>\CurvexExecution.exe
  Orijinal SolidPilot'a hiçbir şey yazmaz.
.EXAMPLE
  .\build.ps1
  .\build.ps1 -SwInteropDir "C:\Program Files\SOLIDWORKS Corp\SOLIDWORKS (2)\api\redist"
#>
[CmdletBinding()]
param(
    [ValidateSet('Release', 'Debug')][string]$Configuration = 'Release',
    [string]$SwInteropDir = '',
    [string]$OriginalSolidPilotDir = '',
    [switch]$SkipConstCheck
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'tools\curvex-common.ps1')
$root = Get-CurvexRoot
$exeDir = Join-Path $root 'execution\solidworks'
$sln = Join-Path $exeDir 'CurvexExecution.sln'
$proj = Join-Path $exeDir 'CurvexExecution'

Write-Host "Curvex build ($Configuration)" -ForegroundColor White
if (-not (Test-IsWindowsHost)) { Write-Fail "build.ps1 Windows gerektirir (SOLIDWORKS + .NET Framework 4.8)."; exit 1 }

# 1. MSBuild
Write-Step "MSBuild"
$msbuild = Find-MSBuild
if (-not $msbuild) {
    Write-Fail "MSBuild bulunamadı. 'Visual Studio 2022 Build Tools' kurun (iş yükü: .NET masaüstü derleme araçları)."
    exit 1
}
Write-Ok $msbuild

# 2. .NET Framework 4.8
Write-Step ".NET Framework 4.8"
$net = Get-Net48Status
if ($net.RuntimeOk) { Write-Ok ".NET Framework 4.8 çalışma zamanı (Release=$($net.Release))" } else { Write-Fail ".NET Framework 4.8 çalışma zamanı yok (Release=$($net.Release))."; exit 1 }
if ($net.TargetingPackOk) { Write-Ok "4.8 targeting pack: $($net.TargetingPackPath)" } else { Write-Fail ".NET Framework 4.8 Developer/Targeting Pack yok. Build Tools kurulumunda '.NET Framework 4.8 targeting pack' bileşenini ekleyin."; exit 1 }

# 3. SOLIDWORKS + interop
Write-Step "SOLIDWORKS ve API interop derlemeleri"
$sw = Find-SolidWorks $SwInteropDir
if (-not $sw) {
    Write-Fail "SOLIDWORKS bulunamadı. -SwInteropDir ile api\redist klasörünü verin."
    exit 1
}
Write-Ok "Klasör: $($sw.Folder)"
Write-Info "Sürüm: SOLIDWORKS $($sw.Year) (dosya sürümü $($sw.FileVersion))"
if ($sw.Major -ne 34) { Write-Warn2 "Curvex SOLIDWORKS 2026 (34.x) için yazıldı; bulunan ana sürüm $($sw.Major). Derleme denenecek." }
$missing = $false
foreach ($i in (Get-InteropInfo $sw.Redist)) {
    if ($i.Exists) { Write-Ok "$($i.Name) $($i.AssemblyVersion)" } else { Write-Fail "$($i.Name) yok: $($i.Path)"; $missing = $true }
}
if ($missing) { exit 1 }

# 4. enum literals vs real swconst
if (-not $SkipConstCheck) {
    Write-Step "Enum değerleri (SwLit.cs) <-> gerçek swconst.dll"
    & (Join-Path $root 'tools\check-swconst.ps1') -SwconstDll (Join-Path $sw.Redist 'SolidWorks.Interop.swconst.dll')
    if ($LASTEXITCODE -ne 0) {
        Write-Fail "Enum uyuşmazlığı. SwLit.cs içindeki değeri düzeltin, 'python tools\gen_swconst_literals.py' çalıştırın ve tekrar derleyin (bilerek geçmek için -SkipConstCheck)."
        exit 1
    }
}

# 5. NuGet restore (packages.config -> execution\solidworks\packages)
Write-Step "NuGet paketleri"
$pkgDir = Join-Path $exeDir 'packages'
$needed = @(
    @('Microsoft.AspNet.WebApi.Client.5.2.9\lib\net45', 'System.Net.Http.Formatting.dll'),
    @('Microsoft.AspNet.WebApi.Core.5.2.9\lib\net45', 'System.Web.Http.dll'),
    @('Microsoft.Owin.4.2.2\lib\net45', 'Microsoft.Owin.dll'),
    @('Microsoft.Owin.Host.HttpListener.4.2.2\lib\net45', 'Microsoft.Owin.Host.HttpListener.dll'),
    @('Microsoft.Owin.Hosting.4.2.2\lib\net45', 'Microsoft.Owin.Hosting.dll'),
    @('Microsoft.AspNet.WebApi.Owin.5.2.9\lib\net45', 'System.Web.Http.Owin.dll'),
    @('Owin.1.0\lib\net40', 'Owin.dll'),
    @('Newtonsoft.Json.13.0.3\lib\net45', 'Newtonsoft.Json.dll')
)
function Test-Packages { foreach ($n in $needed) { if (-not (Test-Path (Join-Path $pkgDir (Join-Path $n[0] $n[1])))) { return $false } }; return $true }
if (-not (Test-Packages)) {
    Write-Info "msbuild -t:restore -p:RestorePackagesConfig=true ..."
    & $msbuild $sln /t:restore /p:RestorePackagesConfig=true /p:PackagesDirectory="$pkgDir" /nologo /v:minimal | Out-Host
}
if (-not (Test-Packages)) {
    $nuget = Join-Path $root 'tools\nuget.exe'
    if (-not (Test-Path $nuget)) {
        $cmd = Get-Command nuget.exe -ErrorAction SilentlyContinue
        if ($cmd) { $nuget = $cmd.Source }
        else {
            Write-Info "nuget.exe indiriliyor (https://dist.nuget.org) ..."
            try {
                [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
                Invoke-WebRequest -UseBasicParsing -Uri 'https://dist.nuget.org/win-x86-commandline/latest/nuget.exe' -OutFile $nuget
            } catch { Write-Warn2 "nuget.exe indirilemedi: $($_.Exception.Message)" }
        }
    }
    if (Test-Path $nuget) { & $nuget restore (Join-Path $proj 'packages.config') -PackagesDirectory $pkgDir -NonInteractive | Out-Host }
}
if (-not (Test-Packages)) {
    # Last resort: the original SolidPilot ships the same binaries in its bin\Debug. READ-ONLY copy.
    $orig = $OriginalSolidPilotDir
    if (-not $orig) { foreach ($c in @((Join-Path (Split-Path -Parent $root) 'mcp-server-solidworks-main'), (Join-Path (Split-Path -Parent $root) 'SolidPilot'))) { if (Test-Path $c) { $orig = $c; break } } }
    $bin = ''
    if ($orig) { $bin = Join-Path $orig 'execution\solidworks\SolidworksExecution\bin\Debug' }
    if ($bin -and (Test-Path $bin)) {
        Write-Info "Paketler orijinal SolidPilot bin\Debug klasöründen kopyalanıyor (salt-okunur): $bin"
        foreach ($n in $needed) {
            $src = Join-Path $bin $n[1]
            if (Test-Path $src) {
                $dst = Join-Path $pkgDir $n[0]
                New-Item -ItemType Directory -Force -Path $dst | Out-Null
                Copy-Item -Path $src -Destination $dst -Force
            }
        }
    }
}
if (-not (Test-Packages)) { Write-Fail "NuGet paketleri geri yüklenemedi (internet yok mu?). README_TR.md > 'Çevrimdışı derleme' bölümüne bakın."; exit 1 }
Write-Ok "Tüm paketler hazır: $pkgDir"

# 6. Build
Write-Step "Derleme"
& $msbuild $sln /t:Build /p:Configuration=$Configuration /p:Platform="Any CPU" /p:SwInteropDir="$($sw.Redist)" /m /nologo /v:minimal | Out-Host
if ($LASTEXITCODE -ne 0) { Write-Fail "MSBuild başarısız (çıkış kodu $LASTEXITCODE)."; exit 1 }
$exe = Join-Path $proj "bin\$Configuration\CurvexExecution.exe"
if (-not (Test-Path $exe)) { Write-Fail "Çıktı bulunamadı: $exe"; exit 1 }
Write-Ok "Derlendi: $exe"
Write-Info ("Boyut {0:N0} bayt, zaman {1}" -f (Get-Item $exe).Length, (Get-Item $exe).LastWriteTime)
exit 0
