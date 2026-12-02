<#
.SYNOPSIS
  Curvex tanılama: kurulu SOLIDWORKS'ün GERÇEK swconst.dll enum'larını ve sldworks.dll
  içindeki yüzey API imzalarını config\test\ altına metin olarak döker. Model değiştirmez.
#>
param([string]$SwInteropDir = '')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'curvex-common.ps1')
$root = Get-CurvexRoot
$out = Join-Path $root 'config\test'
New-Item -ItemType Directory -Force -Path $out | Out-Null
$sw = Find-SolidWorks $SwInteropDir
if (-not $sw) { Write-Host "SOLIDWORKS bulunamadi" -ForegroundColor Red; exit 2 }

$c = [Reflection.Assembly]::LoadFrom((Join-Path $sw.Redist 'SolidWorks.Interop.swconst.dll'))
$sb = New-Object Text.StringBuilder
foreach ($t in ($c.GetTypes() | Where-Object { $_.IsEnum } | Sort-Object Name)) {
    [void]$sb.AppendLine("ENUM " + $t.Name)
    foreach ($n in [Enum]::GetNames($t)) {
        $v = [Convert]::ToInt64([Enum]::Parse($t, $n))
        [void]$sb.AppendLine("  $n = $v")
    }
}
[IO.File]::WriteAllText((Join-Path $out 'swconst_dump.txt'), $sb.ToString(), [Text.Encoding]::UTF8)

$s = [Reflection.Assembly]::LoadFrom((Join-Path $sw.Redist 'SolidWorks.Interop.sldworks.dll'))
$sb2 = New-Object Text.StringBuilder
foreach ($iname in 'IFeatureManager','IModelDoc2','IModelDocExtension','ISketchManager','IBody2','IFace2') {
    $t = $s.GetType('SolidWorks.Interop.sldworks.' + $iname)
    if ($t -eq $null) { continue }
    foreach ($m in ($t.GetMethods() | Sort-Object Name)) {
        $ps = ($m.GetParameters() | ForEach-Object { "$($_.ParameterType.Name) $($_.Name)" }) -join ', '
        [void]$sb2.AppendLine("$iname.$($m.Name)($ps) : $($m.ReturnType.Name)")
    }
}
[IO.File]::WriteAllText((Join-Path $out 'sldworks_signatures.txt'), $sb2.ToString(), [Text.Encoding]::UTF8)
Write-Host "Yazildi: $out\swconst_dump.txt ve sldworks_signatures.txt" -ForegroundColor Green
