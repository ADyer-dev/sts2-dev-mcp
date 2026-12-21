# tests for lib/depot-log.ps1: plain asserts, no pester, run with
#   powershell -NoProfile -ExecutionPolicy Bypass -File scripts/tests/test-depot-log.ps1
$ErrorActionPreference = 'Stop'
$script:failed = 0

# records one assertion result and prints it
function Assert-Equal($expected, $actual, [string]$name) {
    if ($expected -eq $actual) { Write-Host "PASS: $name" } else { Write-Host "FAIL: $name (expected '$expected', got '$actual')"; $script:failed++ }
}

. (Join-Path $PSScriptRoot '..\lib\depot-log.ps1')

$done = '[2026-12-21 11:07:51] Depot download complete : "C:\Steam\steamapps\content\app_1\depot_2" (manifest 42) '
Assert-Equal 'C:\Steam\steamapps\content\app_1\depot_2' (Find-DepotResult @('noise', $done) '42').Path 'complete line gives the folder'
Assert-Equal $null (Find-DepotResult @($done) '43') 'another manifest is ignored'
Assert-Equal $null (Find-DepotResult @('[x] Downloading depot 2 (222 files, 1316 MB) ... ') '42') 'still running gives nothing'
Assert-Equal $null (Find-DepotResult @() '42') 'empty log gives nothing'
$bad = Find-DepotResult @('[x] Depot download failed : Manifest not available') '42'
Assert-Equal 'Depot download failed : Manifest not available' $bad.Error 'failure line is reported'

if ($script:failed -gt 0) { Write-Host "$script:failed failed"; exit 1 }
Write-Host 'all passed'
exit 0
