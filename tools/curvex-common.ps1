# Curvex — shared helpers for build.ps1 / install.ps1 / verify-installation.ps1.
# Curvex — modified from SolidPilot (c) Çağatay Bakan, AGPL-3.0-only. See NOTICE.md.
# Windows PowerShell 5.1 compatible (no ??, ?., ternary, && / ||).

# (no Set-StrictMode: this file is dot-sourced into the entry scripts)

$script:CurvexRoot = Split-Path -Parent $PSScriptRoot
if (-not (Test-Path (Join-Path $script:CurvexRoot 'adapters'))) { $script:CurvexRoot = $PSScriptRoot }

function Get-CurvexRoot { return $script:CurvexRoot }

function Write-Step([string]$text) { Write-Host ""; Write-Host "==> $text" -ForegroundColor Cyan }
function Write-Ok([string]$text)   { Write-Host "  [OK]   $text" -ForegroundColor Green }
function Write-Warn2([string]$text){ Write-Host "  [UYARI] $text" -ForegroundColor Yellow }
function Write-Fail([string]$text) { Write-Host "  [HATA] $text" -ForegroundColor Red }
function Write-Info([string]$text) { Write-Host "         $text" }

function Test-IsWindowsHost {
    if ($PSVersionTable.PSVersion.Major -ge 6) { return [bool]$IsWindows }
    return $true
}

# ---------------------------------------------------------------------------------------------
# .NET Framework 4.8 (runtime: registry Release >= 528040; targeting pack: Reference Assemblies)
# ---------------------------------------------------------------------------------------------
function Get-Net48Status {
    $r = [ordered]@{ RuntimeOk = $false; Release = 0; TargetingPackOk = $false; TargetingPackPath = $null }
    try {
        $k = Get-ItemProperty -Path 'HKLM:\SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full' -ErrorAction Stop
        $r.Release = [int]$k.Release
        $r.RuntimeOk = ($r.Release -ge 528040)
    } catch { }
    $pf86 = [Environment]::GetFolderPath('ProgramFilesX86')
    if (-not $pf86) { $pf86 = $env:ProgramFiles }
    $tp = Join-Path $pf86 'Reference Assemblies\Microsoft\Framework\.NETFramework\v4.8'
    if (Test-Path (Join-Path $tp 'mscorlib.dll')) { $r.TargetingPackOk = $true; $r.TargetingPackPath = $tp }
    return New-Object psobject -Property $r
}

# ---------------------------------------------------------------------------------------------
# MSBuild (vswhere first — finds VS 2022 Build Tools too — then well-known paths, then PATH)
# ---------------------------------------------------------------------------------------------
function Find-MSBuild {
    $pf86 = [Environment]::GetFolderPath('ProgramFilesX86')
    $vswhere = Join-Path $pf86 'Microsoft Visual Studio\Installer\vswhere.exe'
    if (Test-Path $vswhere) {
        $found = & $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' 2>$null |
                 Select-Object -First 1
        if ($found -and (Test-Path $found)) { return $found }
    }
    $candidates = @()
    foreach ($ed in @('BuildTools', 'Community', 'Professional', 'Enterprise')) {
        $candidates += (Join-Path $env:ProgramFiles "Microsoft Visual Studio\2022\$ed\MSBuild\Current\Bin\MSBuild.exe")
        $candidates += (Join-Path $pf86 "Microsoft Visual Studio\2022\$ed\MSBuild\Current\Bin\MSBuild.exe")
        $candidates += (Join-Path $pf86 "Microsoft Visual Studio\2019\$ed\MSBuild\Current\Bin\MSBuild.exe")
    }
    foreach ($c in $candidates) { if (Test-Path $c) { return $c } }
    $cmd = Get-Command msbuild.exe -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    return $null
}

# ---------------------------------------------------------------------------------------------
# SOLIDWORKS detection: registry (HKLM\SOFTWARE\SolidWorks\SOLIDWORKS <year>\Setup) + folders
# under "SOLIDWORKS Corp" (covers non-default names such as "SOLIDWORKS (2)"). Picks the install
# whose api\redist holds the interop DLLs, highest sldworks.exe version first.
# ---------------------------------------------------------------------------------------------
function Get-SolidWorksInstalls {
    $folders = New-Object System.Collections.Generic.List[string]
    try {
        $keys = Get-ChildItem -Path 'HKLM:\SOFTWARE\SolidWorks' -ErrorAction Stop | Where-Object { $_.PSChildName -like 'SOLIDWORKS 20*' }
        foreach ($k in $keys) {
            try {
                $setup = Get-ItemProperty -Path (Join-Path $k.PSPath 'Setup') -ErrorAction Stop
                $f = $setup.'SolidWorks Folder'
                if ($f -and -not $folders.Contains($f.TrimEnd('\'))) { $folders.Add($f.TrimEnd('\')) }
            } catch { }
        }
    } catch { }
    foreach ($root in @((Join-Path $env:ProgramFiles 'SOLIDWORKS Corp'), (Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'SOLIDWORKS Corp'))) {
        if (Test-Path $root) {
            Get-ChildItem -Path $root -Directory -ErrorAction SilentlyContinue | Where-Object { $_.Name -like 'SOLIDWORKS*' } | ForEach-Object {
                $p = $_.FullName.TrimEnd('\')
                if (-not $folders.Contains($p)) { $folders.Add($p) }
            }
        }
    }
    $result = @()
    foreach ($f in $folders) {
        $redist = Join-Path $f 'api\redist'
        $exe = Join-Path $f 'SLDWORKS.exe'
        $sld = Join-Path $redist 'SolidWorks.Interop.sldworks.dll'
        if (-not (Test-Path $sld)) { continue }
        $ver = $null; $prod = $null
        if (Test-Path $exe) {
            $vi = (Get-Item $exe).VersionInfo
            $ver = $vi.FileVersion; $prod = $vi.ProductVersion
        }
        $major = 0
        if ($ver) { $major = [int]($ver.Split('.')[0]) }
        $result += New-Object psobject -Property ([ordered]@{
            Folder = $f; Redist = $redist; Exe = $exe; FileVersion = $ver; ProductVersion = $prod
            Major = $major; Year = (Get-SwYear $major)
        })
    }
    return @($result | Sort-Object -Property Major, FileVersion -Descending)
}

# SOLIDWORKS internal major version -> marketing year (32 = 2024, 33 = 2025, 34 = 2026).
function Get-SwYear([int]$major) {
    if ($major -ge 20) { return 1992 + $major }
    return $null
}

function Find-SolidWorks([string]$PreferredRedist) {
    if ($PreferredRedist) {
        if (Test-Path (Join-Path $PreferredRedist 'SolidWorks.Interop.sldworks.dll')) {
            $f = Split-Path -Parent (Split-Path -Parent $PreferredRedist)
            $exe = Join-Path $f 'SLDWORKS.exe'
            $ver = $null
            if (Test-Path $exe) { $ver = (Get-Item $exe).VersionInfo.FileVersion }
            $major = 0; if ($ver) { $major = [int]($ver.Split('.')[0]) }
            return New-Object psobject -Property ([ordered]@{ Folder = $f; Redist = $PreferredRedist; Exe = $exe; FileVersion = $ver; ProductVersion = $ver; Major = $major; Year = (Get-SwYear $major) })
        }
        throw "SwInteropDir '$PreferredRedist' does not contain SolidWorks.Interop.sldworks.dll"
    }
    $all = Get-SolidWorksInstalls
    if ($all.Count -eq 0) { return $null }
    return $all[0]
}

# Running SOLIDWORKS revision via COM (only when the user already has it open — never launches it).
function Get-RunningSolidWorksRevision {
    if (-not (Get-Process -Name SLDWORKS -ErrorAction SilentlyContinue)) { return $null }
    try {
        $sw = [System.Runtime.InteropServices.Marshal]::GetActiveObject('SldWorks.Application')
        return $sw.RevisionNumber()
    } catch { return $null }
}

function Get-InteropInfo([string]$Redist) {
    $out = @()
    foreach ($n in @('SolidWorks.Interop.sldworks.dll', 'SolidWorks.Interop.swconst.dll', 'SolidWorks.Interop.swpublished.dll')) {
        $p = Join-Path $Redist $n
        $o = [ordered]@{ Name = $n; Path = $p; Exists = (Test-Path $p); AssemblyVersion = $null }
        if ($o.Exists) {
            try { $o.AssemblyVersion = ([Reflection.AssemblyName]::GetAssemblyName($p)).Version.ToString() } catch { $o.AssemblyVersion = 'unreadable' }
        }
        $out += New-Object psobject -Property $o
    }
    return $out
}

# ---------------------------------------------------------------------------------------------
# Python
# ---------------------------------------------------------------------------------------------
function Find-Python([string]$Preferred) {
    $cands = @()
    if ($Preferred) { $cands += ,@($Preferred) }
    $cands += ,@('py', '-3')
    $cands += ,@('python')
    $cands += ,@('python3')
    foreach ($c in $cands) {
        $exe = $c[0]
        $rest = @()
        if ($c.Count -gt 1) { $rest = $c[1..($c.Count - 1)] }
        if (-not (Get-Command $exe -ErrorAction SilentlyContinue) -and -not (Test-Path $exe)) { continue }
        try {
            $v = & $exe @rest -c "import sys; print('%d.%d.%d|%s' % (sys.version_info[0], sys.version_info[1], sys.version_info[2], sys.executable))" 2>$null
            if ($LASTEXITCODE -eq 0 -and $v) {
                $parts = "$v".Trim().Split('|')
                $ver = [version]$parts[0]
                if ($ver -ge [version]'3.10.0') { return New-Object psobject -Property @{ Version = $ver; Exe = $parts[1] } }
            }
        } catch { }
    }
    return $null
}

function Get-VenvPython {
    $p = Join-Path (Get-CurvexRoot) '.venv\Scripts\python.exe'
    if (Test-Path $p) { return $p }
    return $null
}

# ---------------------------------------------------------------------------------------------
# Claude Code CLI. npm installs a claude.ps1 shim; PowerShell can swallow the "--" separator when
# calling a .ps1, so prefer claude.exe / claude.cmd (Application commands).
# ---------------------------------------------------------------------------------------------
function Find-ClaudeCli {
    $cmds = @(Get-Command claude -All -ErrorAction SilentlyContinue)
    foreach ($ext in @('.exe', '.cmd', '.bat')) {
        foreach ($c in $cmds) { if ($c.CommandType -eq 'Application' -and $c.Source -like "*$ext") { return $c.Source } }
    }
    foreach ($c in $cmds) { if ($c.CommandType -eq 'Application') { return $c.Source } }
    return $null
}

function Get-ClaudeMcpList([string]$Claude) {
    if (-not $Claude) { return $null }
    try { return (& $Claude mcp list 2>&1 | Out-String) } catch { return $null }
}

# The Claude Code user config that holds user/local-scope MCP servers.
function Get-ClaudeUserConfigPath { return (Join-Path $env:USERPROFILE '.claude.json') }

# JSON text of the "solidpilot" (original) server entries anywhere in ~/.claude.json, for the
# before/after "original untouched" comparison. Returns '' when there is none.
function Get-OriginalMcpEntryFingerprint {
    $p = Get-ClaudeUserConfigPath
    if (-not (Test-Path $p)) { return '' }
    try {
        $j = Get-Content -Raw -Encoding UTF8 $p | ConvertFrom-Json
    } catch { return 'UNREADABLE' }
    $found = @()
    if ($j.PSObject.Properties.Name -contains 'mcpServers' -and $j.mcpServers) {
        foreach ($prop in $j.mcpServers.PSObject.Properties) {
            if ($prop.Name -ne 'curvex' -and $prop.Name -like '*solid*') { $found += ($prop.Name + '=' + ($prop.Value | ConvertTo-Json -Compress -Depth 10)) }
        }
    }
    if ($j.PSObject.Properties.Name -contains 'projects' -and $j.projects) {
        foreach ($proj in $j.projects.PSObject.Properties) {
            $v = $proj.Value
            if ($v -and $v.PSObject.Properties.Name -contains 'mcpServers' -and $v.mcpServers) {
                foreach ($prop in $v.mcpServers.PSObject.Properties) {
                    if ($prop.Name -ne 'curvex' -and $prop.Name -like '*solid*') { $found += ($proj.Name + '::' + $prop.Name + '=' + ($prop.Value | ConvertTo-Json -Compress -Depth 10)) }
                }
            }
        }
    }
    return (($found | Sort-Object) -join "`n")
}

# ---------------------------------------------------------------------------------------------
# HTTP helper (no proxy: a system proxy must never see localhost traffic — same rule as the adapter)
# ---------------------------------------------------------------------------------------------
function Invoke-LocalJson([string]$Url, [string]$Method = 'GET', $Body = $null, [int]$TimeoutSec = 10) {
    $req = [System.Net.HttpWebRequest]::Create($Url)
    $req.Method = $Method
    $req.Proxy = $null
    $req.Timeout = $TimeoutSec * 1000
    if ($Body -ne $null) {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Depth 20 -Compress))
        $req.ContentType = 'application/json'
        $req.ContentLength = $bytes.Length
        $s = $req.GetRequestStream(); $s.Write($bytes, 0, $bytes.Length); $s.Close()
    }
    $resp = $req.GetResponse()
    try {
        $sr = New-Object System.IO.StreamReader($resp.GetResponseStream())
        return ($sr.ReadToEnd() | ConvertFrom-Json)
    } finally { $resp.Close() }
}

function Test-PortListening([int]$Port) {
    try {
        $c = New-Object System.Net.Sockets.TcpClient
        $iar = $c.BeginConnect('127.0.0.1', $Port, $null, $null)
        $ok = $iar.AsyncWaitHandle.WaitOne(500)
        if ($ok) { $c.EndConnect($iar) }
        $c.Close()
        return $ok
    } catch { return $false }
}

# SHA-256 manifest of a folder (read-only), used to prove the original SolidPilot was not modified.
function Get-FolderManifest([string]$Folder) {
    $base = (Resolve-Path $Folder).Path.TrimEnd('\')
    $lines = @()
    Get-ChildItem -Path $base -Recurse -File -Force -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -notmatch '\\(\.git|__pycache__|\.pytest_cache)\\' -and $_.Extension -notin @('.log', '.pyc') } |
        Sort-Object FullName | ForEach-Object {
            $h = (Get-FileHash -Algorithm SHA256 -Path $_.FullName).Hash
            $lines += ($h + '  ' + $_.FullName.Substring($base.Length + 1))
        }
    return $lines
}
