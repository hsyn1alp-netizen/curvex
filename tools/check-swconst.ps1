<#
.SYNOPSIS
  Curvex: compares every SolidWorks enum literal used by the C# surface layer
  (tools/swconst-literals.json, generated from SwLit.cs) against the REAL SolidWorks.Interop.swconst.dll.
.DESCRIPTION
  The surface code passes enum values as literals (the sandbox that wrote it had no SolidWorks). This
  script loads the installed swconst.dll by reflection and checks each value. Exit code 1 on any
  MISMATCH. Entries whose enum/member does not exist are reported UNVERIFIED (exit code stays 0 unless
  -Strict); entries tagged enum=? cannot be checked and are always UNVERIFIED.
#>
param(
    [Parameter(Mandatory = $true)][string]$SwconstDll,
    [string]$Literals = (Join-Path $PSScriptRoot 'swconst-literals.json'),
    [switch]$Strict
)
$ErrorActionPreference = 'Stop'
if (-not (Test-Path $SwconstDll)) { Write-Host "swconst.dll not found: $SwconstDll" -ForegroundColor Red; exit 2 }
$asm = [Reflection.Assembly]::LoadFrom((Resolve-Path $SwconstDll).Path)
$doc = Get-Content -Raw -Encoding UTF8 $Literals | ConvertFrom-Json
$ok = 0; $bad = 0; $unv = 0
foreach ($l in $doc.literals) {
    $status = ''; $actual = ''
    if ($l.enum -eq '?') { $status = 'UNVERIFIED'; $actual = '(no enum name)' }
    else {
        $t = $asm.GetType('SolidWorks.Interop.swconst.' + $l.enum, $false)
        if ($t -eq $null) { $status = 'UNVERIFIED'; $actual = '(enum not found)' }
        elseif (-not ([Enum]::GetNames($t) -contains $l.member)) { $status = 'UNVERIFIED'; $actual = '(member not found)' }
        else {
            $v = [int][Enum]::Parse($t, $l.member)
            $actual = "$v"
            if ($v -eq [int]$l.value) { $status = 'OK' } else { $status = 'MISMATCH' }
        }
    }
    switch ($status) { 'OK' { $ok++ } 'MISMATCH' { $bad++ } default { $unv++ } }
    if ($status -ne 'OK') {
        $color = 'Yellow'; if ($status -eq 'MISMATCH') { $color = 'Red' }
        Write-Host ("  {0,-10} {1,-28} = {2,-4} {3}.{4} -> {5}" -f $status, $l.name, $l.value, $l.enum, $l.member, $actual) -ForegroundColor $color
    }
}
Write-Host ("swconst check: {0} OK, {1} MISMATCH, {2} UNVERIFIED (swconst {3})" -f $ok, $bad, $unv, $asm.GetName().Version)
if ($bad -gt 0) { exit 1 }
if ($Strict -and $unv -gt 0) { exit 3 }
exit 0
